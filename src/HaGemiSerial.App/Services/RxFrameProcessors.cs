using System.Globalization;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Parsing;

namespace HaGemiSerial.App.Services;

public delegate void WaveformFrameRouter(string sessionId, ReadOnlySpan<byte> frame);

/// <summary>
/// Built-in RX processor that runs structured protocol frame parsing and forwards numeric fields
/// to the real-time waveform plotters when active.
/// </summary>
public sealed class ProtocolParserFrameProcessor(
    ProtocolParserEngine parser,
    Action<ParsedFrameResult> onParsedFrame,
    Func<bool>? shouldFeedPlotter = null,
    Action<string, string, double>? routeProtocolField = null) : ISessionFrameProcessor
{
    public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
    {
        if (!parser.TryParse(frame, out var parsed) || parsed is null)
        {
            return;
        }

        onParsedFrame(parsed);

        var feedLegacy = context.IsPlotterOpen && (shouldFeedPlotter?.Invoke() ?? true);
        if (feedLegacy || routeProtocolField is not null)
        {
            foreach (var f in parsed.Fields)
            {
                if (double.TryParse(f.DisplayValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    if (feedLegacy)
                    {
                        context.PlotData.FeedNamedValue(f.Name, num);
                    }

                    routeProtocolField?.Invoke(context.SessionId, f.Name, num);
                }
            }
        }
    }
}

/// <summary>
/// Built-in RX processor that runs the user-configurable <see cref="PlotExtractorEngine"/>
/// (Auto key=val/CSV, Regex, Delimiter columns, Binary/HEX byte offsets, scanf, or JSON)
/// for both legacy session plotters and independent workspace waveform views.
/// </summary>
public sealed class PlotterTextFrameProcessor(
    PlotExtractorEngine extractor,
    WaveformFrameRouter? routeWaveformFrame = null) : ISessionFrameProcessor
{
    public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
    {
        if (frame.IsEmpty)
        {
            return;
        }

        if (context.IsPlotterOpen)
        {
            extractor.Extract(frame, context.PlotData);
        }

        routeWaveformFrame?.Invoke(context.SessionId, frame);
    }
}

/// <summary>
/// Built-in RX processor that evaluates auto-reply rules (static & sandboxed JS) and schedules replies.
/// </summary>
public sealed class AutoResponderFrameProcessor(AutoResponderService autoResponder) : ISessionFrameProcessor
{
    public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
    {
        var deferScripts = context.EnqueueDeferredAutoReply is not null;
        var actions = autoResponder.EvaluateRxFrame(frame, deferScriptExecution: deferScripts);
        for (var i = 0; i < actions.Count; i++)
        {
            var act = actions[i];
            if (act.DeferredPayloadFactory is not null && context.EnqueueDeferredAutoReply is not null)
            {
                context.EnqueueDeferredAutoReply(act.RuleName, act.DelayMs, act.DeferredPayloadFactory);
            }
            else if (act.Payload.Length > 0)
            {
                context.EnqueueAutoReply(act.RuleName, act.DelayMs, act.Payload);
            }
        }
    }
}
