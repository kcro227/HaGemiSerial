using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Protocols.Escaping;
using Jint;

namespace HaGemiSerial.Protocols.Automation;

public sealed record AutoReplyAction(string RuleName, int DelayMs, byte[] Payload);

/// <summary>
/// Conditional auto-responder supporting PlainText, HEX, and precompiled Regex triggers,
/// static payloads or sandboxed Jint ECMAScript evaluation, with per-rule rate limiting
/// to prevent serial feedback loops.
/// </summary>
public sealed class AutoResponderService
{
    private sealed class CompiledAutoRule
    {
        public required AutoReplyRuleConfig Config { get; init; }
        public Regex? Regex { get; init; }
        public byte[]? HexPattern { get; init; }
        public byte[]? StaticReply { get; init; }
        public ConcurrentQueue<long> TriggerTimestamps { get; } = new();
        public long TriggerCount;
    }

    private volatile CompiledAutoRule[] _rules = [];

    public long TotalTriggered { get; private set; }

    public void UpdateRules(IEnumerable<AutoReplyRuleConfig> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var list = new List<CompiledAutoRule>();

        foreach (var cfg in rules.Where(r => r.IsEnabled && !string.IsNullOrEmpty(r.MatchPattern)))
        {
            Regex? rx = null;
            byte[]? hexPat = null;
            byte[]? staticReply = null;

            if (cfg.MatchMode.Equals("Regex", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    rx = new Regex(cfg.MatchPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
                }
                catch (ArgumentException)
                {
                    continue;
                }
            }
            else if (cfg.MatchMode.Equals("Hex", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    hexPat = PayloadCodec.ParseHex(cfg.MatchPattern);
                    if (hexPat.Length == 0)
                    {
                        continue;
                    }
                }
                catch (FormatException)
                {
                    continue;
                }
            }

            if (!cfg.UseScript)
            {
                try
                {
                    staticReply = cfg.ReplyIsHex
                        ? PayloadCodec.ParseHex(cfg.ReplyPayload)
                        : PayloadCodec.UnescapeToBytes(cfg.ReplyPayload);
                }
                catch (FormatException)
                {
                    continue;
                }
            }

            list.Add(new CompiledAutoRule
            {
                Config = cfg,
                Regex = rx,
                HexPattern = hexPat,
                StaticReply = staticReply,
            });
        }

        _rules = [.. list];
    }

    public List<AutoReplyAction> EvaluateRxFrame(ReadOnlySpan<byte> rxFrame)
    {
        var actions = new List<AutoReplyAction>();
        var rules = _rules;
        if (rules.Length == 0 || rxFrame.IsEmpty)
        {
            return actions;
        }

        string? decodedText = null;
        var nowTicks = Stopwatch.GetTimestamp();

        for (var i = 0; i < rules.Length; i++)
        {
            var entry = rules[i];
            var matched = false;

            if (entry.HexPattern is not null)
            {
                matched = rxFrame.IndexOf(entry.HexPattern) >= 0;
            }
            else
            {
                decodedText ??= Encoding.UTF8.GetString(rxFrame);
                if (entry.Regex is not null)
                {
                    try
                    {
                        matched = entry.Regex.IsMatch(decodedText);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        matched = false;
                    }
                }
                else
                {
                    matched = decodedText.Contains(entry.Config.MatchPattern, StringComparison.OrdinalIgnoreCase);
                }
            }

            if (!matched || !TryConsumeRateLimit(entry, nowTicks))
            {
                continue;
            }

            byte[]? replyPayload;
            if (entry.Config.UseScript)
            {
                decodedText ??= Encoding.UTF8.GetString(rxFrame);
                replyPayload = ExecuteSandboxedScript(entry.Config.ScriptCode, decodedText, rxFrame);
            }
            else
            {
                replyPayload = entry.StaticReply;
            }

            if (replyPayload is { Length: > 0 })
            {
                Interlocked.Increment(ref entry.TriggerCount);
                TotalTriggered++;
                actions.Add(new AutoReplyAction(
                    entry.Config.Name,
                    Math.Clamp(entry.Config.DelayMs, 0, 30_000),
                    replyPayload));
            }
        }

        return actions;
    }

    private static bool TryConsumeRateLimit(CompiledAutoRule entry, long nowTicks)
    {
        var maxPerSec = Math.Max(1, entry.Config.MaxTriggersPerSecond);
        var windowCutoff = nowTicks - Stopwatch.Frequency;

        while (entry.TriggerTimestamps.TryPeek(out var oldest) && oldest < windowCutoff)
        {
            entry.TriggerTimestamps.TryDequeue(out _);
        }

        if (entry.TriggerTimestamps.Count >= maxPerSec)
        {
            return false;
        }

        entry.TriggerTimestamps.Enqueue(nowTicks);
        return true;
    }

    private static byte[]? ExecuteSandboxedScript(string scriptCode, string text, ReadOnlySpan<byte> rawBytes)
    {
        if (string.IsNullOrWhiteSpace(scriptCode))
        {
            return null;
        }

        try
        {
            using var engine = new Engine(opts =>
            {
                opts.TimeoutInterval(TimeSpan.FromMilliseconds(100));
                opts.MaxStatements(500);
                opts.LimitMemory(4 * 1024 * 1024);
                opts.Strict();
            });

            var byteArray = new int[Math.Min(rawBytes.Length, 4096)];
            for (var i = 0; i < byteArray.Length; i++)
            {
                byteArray[i] = rawBytes[i];
            }

            engine.SetValue("text", text);
            engine.SetValue("hex", PayloadCodec.ToSpacedHex(rawBytes, 1024));
            engine.SetValue("bytes", byteArray);

            var wrapped = $"(function(){{ {scriptCode} }})()";
            var val = engine.Evaluate(wrapped);

            if (val.IsNull() || val.IsUndefined())
            {
                return null;
            }

            if (val.IsString())
            {
                return Encoding.UTF8.GetBytes(val.AsString());
            }

            if (val.IsArray())
            {
                var arr = val.AsArray();
                var len = (int)Math.Min(arr.Length, 4096);
                var outBytes = new byte[len];
                for (var i = 0; i < len; i++)
                {
                    outBytes[i] = (byte)((int)arr[i].AsNumber() & 0xFF);
                }

                return outBytes;
            }

            return Encoding.UTF8.GetBytes(val.ToString());
        }
        catch
        {
            return null;
        }
    }
}
