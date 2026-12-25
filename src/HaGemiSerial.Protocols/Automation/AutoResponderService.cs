using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Protocols.Escaping;
using Jint;

namespace HaGemiSerial.Protocols.Automation;

public sealed record AutoReplyAction(
    string RuleName,
    int DelayMs,
    byte[] Payload,
    Func<byte[]?>? DeferredPayloadFactory = null)
{
    public byte[]? ResolvePayload() =>
        DeferredPayloadFactory is not null ? DeferredPayloadFactory() : Payload;
}

/// <summary>
/// Conditional auto-responder supporting PlainText, HEX, and precompiled Regex triggers,
/// static payloads or sandboxed Jint ECMAScript evaluation (pre-parsed via <see cref="Engine.PrepareScript"/>
/// and offloaded off the RX consumer hot path), with per-rule rate limiting and regex timeout circuit breakers.
/// </summary>
public sealed class AutoResponderService
{
    private const int MaxConsecutiveRegexTimeouts = 3;

    private sealed class CompiledAutoRule
    {
        public required AutoReplyRuleConfig Config { get; init; }
        public Regex? Regex { get; init; }
        public byte[]? HexPattern { get; init; }
        public byte[]? StaticReply { get; init; }
        // Kept opaque so non-script startup paths never force CLR loading of Jint.dll / Acornima.dll.
        public object? PreparedScript { get; init; }
        public Lock RateLimitLock { get; } = new();
        public Queue<long> TriggerTimestamps { get; } = new();
        public long TriggerCount;
        public int RegexTimeouts;
    }

    private volatile CompiledAutoRule[] _rules = [];
    private long _totalTriggered;

    public int ActiveRuleCount => _rules.Length;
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
            object? preparedScript = null;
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

            if (cfg.UseScript)
            {
                if (!string.IsNullOrWhiteSpace(cfg.ScriptCode))
                {
                    try
                    {
                        preparedScript = JintScriptSupport.Prepare(cfg.ScriptCode);
                    }
                    catch
                    {
                        // Invalid script syntax: skip rule safely
                        continue;
                    }
                }
            }
            else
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

            if (cfg.UseScript ? preparedScript is null : staticReply is not { Length: > 0 }) continue;
            list.Add(new CompiledAutoRule
            {
                Config = cfg,
                Regex = rx,
                HexPattern = hexPat,
                StaticReply = staticReply,
                PreparedScript = preparedScript,
            });
        }

        _rules = [.. list];
    }

    public IReadOnlyList<AutoReplyAction> EvaluateRxFrame(ReadOnlySpan<byte> rxFrame, bool deferScriptExecution = false)
    {
        var rules = _rules;
        if (rules.Length == 0 || rxFrame.IsEmpty)
        {
            return Array.Empty<AutoReplyAction>();
        }

        List<AutoReplyAction>? actions = null;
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
                if (entry.Regex is not null && Volatile.Read(ref entry.RegexTimeouts) >= MaxConsecutiveRegexTimeouts)
                {
                    continue;
                }

                decodedText ??= Encoding.UTF8.GetString(rxFrame);
                if (entry.Regex is not null)
                {
                    try
                    {
                        matched = entry.Regex.IsMatch(decodedText);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        Interlocked.Increment(ref entry.RegexTimeouts);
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

            if (entry.Config.UseScript)
            {
                if (entry.PreparedScript is not { } script)
                {
                    continue;
                }

                if (deferScriptExecution)
                {
                    // Copy bounded frame bytes once and execute Jint off the RX consumer thread.
                    var copyLen = Math.Min(rxFrame.Length, 4096);
                    var frameCopy = rxFrame[..copyLen].ToArray();
                    var textCopy = decodedText;
                    Interlocked.Increment(ref entry.TriggerCount);
                    Interlocked.Increment(ref _totalTriggered);
                    actions ??= new List<AutoReplyAction>(2);
                    actions.Add(new AutoReplyAction(
                        entry.Config.Name,
                        Math.Clamp(entry.Config.DelayMs, 0, 30_000),
                        [],
                        () => ReferenceEquals(rules, _rules)
                            ? JintScriptSupport.Execute(script, textCopy ?? Encoding.UTF8.GetString(frameCopy), frameCopy)
                            : null));
                }
                else
                {
                    decodedText ??= Encoding.UTF8.GetString(rxFrame);
                    var replyPayload = JintScriptSupport.Execute(script, decodedText, rxFrame);
                    if (replyPayload is { Length: > 0 })
                    {
                        Interlocked.Increment(ref entry.TriggerCount);
                        Interlocked.Increment(ref _totalTriggered);
                        actions ??= new List<AutoReplyAction>(2);
                        actions.Add(new AutoReplyAction(
                            entry.Config.Name,
                            Math.Clamp(entry.Config.DelayMs, 0, 30_000),
                            replyPayload));
                    }
                }
            }
            else if (entry.StaticReply is { Length: > 0 } replyPayload)
            {
                Interlocked.Increment(ref entry.TriggerCount);
                Interlocked.Increment(ref _totalTriggered);
                actions ??= new List<AutoReplyAction>(2);
                actions.Add(new AutoReplyAction(
                    entry.Config.Name,
                    Math.Clamp(entry.Config.DelayMs, 0, 30_000),
                    replyPayload,
                    deferScriptExecution ? () => ReferenceEquals(rules, _rules) ? replyPayload : null : null));
            }
        }

        return actions is null ? Array.Empty<AutoReplyAction>() : actions;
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

    /// <summary>
    /// Isolates all Jint / Acornima type references so the JIT never loads Jint.dll (2.6 MB)
    /// unless an enabled auto-reply rule actually uses scripting.
    /// </summary>
    private static class JintScriptSupport
    {
#pragma warning disable CA1859 // Returning object intentionally keeps Jint/Acornima types out of UpdateRules metadata so Jint.dll stays unloaded when unused.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Prepare(string scriptCode)
#pragma warning restore CA1859
        {
            var wrapped = $"(function(){{\n{scriptCode}\n}})()";
            return Engine.PrepareScript(wrapped, strict: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static byte[]? Execute(object preparedObj, string text, ReadOnlySpan<byte> rawBytes)
        {
            var preparedScript = (Prepared<Acornima.Ast.Script>)preparedObj;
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

                var val = engine.Evaluate(preparedScript);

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
}
