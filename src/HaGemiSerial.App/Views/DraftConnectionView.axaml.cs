using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Models;

namespace HaGemiSerial.App.Views;

public partial class DraftConnectionView : UserControl
{
    private TopLevel? _window;

    public DraftConnectionView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => UpdateViewportInset(e.NewSize.Height);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        var h = Bounds.Height > 0 ? Bounds.Height : (_window?.ClientSize.Height ?? 600);
        UpdateViewportInset(h);
        if (_window is not null)
        {
            _window.SizeChanged += OnWindowSizeChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_window is not null) _window.SizeChanged -= OnWindowSizeChanged;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateViewportInset(Bounds.Height > 0 ? Bounds.Height : e.NewSize.Height);

    private void UpdateViewportInset(double paneHeight)
    {
        var top = paneHeight < 440 ? 12.0 : Math.Clamp(paneHeight * 0.08, 16.0, 64.0);
        var side = paneHeight < 440 ? 16.0 : 24.0;
        ViewportInset.Padding = new Thickness(side, top, side, 16);
    }

    private void OnDraftInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is SessionDocumentViewModel vm)
        {
            vm.ToggleConnectionCommand.Execute(null);
            e.Handled = true;
        }
    }
}

// Render the same enum values used by the connection settings, with the reference's display labels.
public sealed class DraftChoiceTemplate : IDataTemplate
{
    public bool Match(object? data) => data is not null;

    public Control Build(object? data)
    {
        while (data is ContentControl contentControl)
        {
            data = contentControl.Content;
        }

        var label = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var resource = data switch
        {
            SerialParity.None or SerialFlowControl.None => "Loc.Draft.None",
            SerialParity.Odd => "Loc.Draft.Odd",
            SerialParity.Even => "Loc.Draft.Even",
            SerialFlowControl.XOnXOff => "Loc.Draft.Software",
            SerialFlowControl.RtsCts => "Loc.Draft.Hardware",
            FramingMode.NewLine => "Loc.Framing.NewLine",
            FramingMode.Timeout => "Loc.Framing.Timeout",
            FramingMode.FixedLength => "Loc.Framing.FixedLength",
            FramingMode.Delimiter => "Loc.Framing.Delimiter",
            FramingMode.None => "Loc.Framing.None",
            "自定义…" => "Loc.Draft.CustomOption",
            _ => null
        };
        if (resource is not null) label.Bind(TextBlock.TextProperty, label.GetResourceObservable(resource));
        else label.Text = data switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            SerialPortInfo port => port.FriendlyName.Contains(port.PortName, StringComparison.OrdinalIgnoreCase)
                ? port.FriendlyName : string.IsNullOrEmpty(port.FriendlyName) ? port.PortName : $"{port.PortName} · {port.FriendlyName}",
            _ => data?.ToString()
        };
        return label;
    }
}
