using System.Globalization;
using System.Text;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Parsing;

namespace HaGemiSerial.App.Services;

/// <summary>
/// Built-in RX processor that runs structured protocol frame parsing and forwards numeric fields
/// to the real-time waveform plotter when open.
/// </summary>
public sealed class ProtocolParserFrameProcessor(
    ProtocolParserEngine parser,
    Action<ParsedFrameResult> onParsedFrame) : ISessionFrameProcessor
{
    public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
    {
        if (!parser.TryParse(frame, out var parsed) || parsed is null)
        {
            return;
        }

        onParsedFrame(parsed);

        if (context.IsPlotterOpen)
        {
            foreach (var f in parsed.Fields)
            {
                if (double.TryParse(f.DisplayValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    context.PlotData.FeedNamedValue(f.Name, num);
                }
            }
        }
    }
}

/// <summary>
/// Built-in RX processor that extracts CSV / key=value telemetry numbers from short text frames
/// when the waveform plotter is active.
/// </summary>
public sealed class PlotterTextFrameProcessor : ISessionFrameProcessor
{
    public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
    {
        if (!context.IsPlotterOpen || frame.Length > 256)
        {
            return;
        }

        var textLine = Encoding.UTF8.GetString(frame);
        context.PlotData.FeedTextLine(textLine);
    }
}

/// <summary>
/// Built-in RX processor that evaluates auto-reply rules (static & sandboxed JS) and schedules replies.
/// </summary>
public sealed class AutoResponderFrameProcessor(AutoResponderService autoResponder) : ISessionFrameProcessor
{
    public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
    {
        var actions = autoResponder.EvaluateRxFrame(frame);
        for (var i = 0; i < actions.Count; i++)
        {
            var act = actions[i];
            context.EnqueueAutoReply(act.RuleName, act.DelayMs, act.Payload);
        }
    }
}
