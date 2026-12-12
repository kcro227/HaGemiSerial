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
        public Lock RateLimitLock { get; } = new();
        public Queue<long> TriggerTimestamps { get; } = new();
        public long TriggerCount;
    }

    private volatile CompiledAutoRule[] _rules = [];
    private long _totalTriggered;

    public long TotalTriggered => Volatile.Read(ref _totalTriggered);

    public void UpdateRules(IEnumerable<AutoReplyRuleConfig> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var list = new List<CompiledAutoRule>();

        foreach (var cfg in rules.Where(r => r is not null && r.IsEnabled && !string.IsNullOrEmpty(r.MatchPattern)))
        {
            Regex? rx = null;
            byte[]? hexPat = null;
            byte[]? staticReply = null;
            var mode = cfg.MatchMode ?? "PlainText";

            if (mode.Equals("Regex", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    rx = new Regex(cfg.MatchPattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
                }
                catch (NotSupportedException)
                {
                    try { rx = new Regex(cfg.MatchPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20)); }
                    catch (ArgumentException) { continue; }
                }
                catch (ArgumentException)
                {
                    continue;
                }
            }
            else if (mode.Equals("Hex", StringComparison.OrdinalIgnoreCase))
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
                Interlocked.Increment(ref _totalTriggered);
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

        using (entry.RateLimitLock.EnterScope())
        {
            while (entry.TriggerTimestamps.Count > 0 && entry.TriggerTimestamps.Peek() < windowCutoff)
            {
                entry.TriggerTimestamps.Dequeue();
            }

            if (entry.TriggerTimestamps.Count >= maxPerSec)
            {
                return false;
            }

            entry.TriggerTimestamps.Enqueue(nowTicks);
            return true;
        }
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
                opts.RegexTimeoutInterval(TimeSpan.FromMilliseconds(20));
                opts.LimitRecursion(32);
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

            var wrapped = $"(function(){{\n{scriptCode}\n}})()";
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
