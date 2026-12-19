using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace HaGemiSerial.App.Controls;

/// <summary>
/// Decoration only. Sample the window artwork at different magnifications along
/// the rounded edge and let a soft specular reflection follow the pointer.
/// </summary>
public sealed class LiquidGlassLens : Control
{
    public static readonly StyledProperty<IBrush?> BackdropProperty =
        AvaloniaProperty.Register<LiquidGlassLens, IBrush?>(nameof(Backdrop));
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        Border.CornerRadiusProperty.AddOwner<LiquidGlassLens>();
    public static readonly StyledProperty<IBrush?> TintProperty =
        AvaloniaProperty.Register<LiquidGlassLens, IBrush?>(nameof(Tint));

    private readonly ImageBrush _sample = new() { Stretch = Stretch.Fill, Opacity = .60 };
    private readonly ImageBrush _frost = new() { Stretch = Stretch.Fill, Opacity = .94 };
    private readonly RadialGradientBrush _shine = Highlight(32, 155);
    private readonly RadialGradientBrush _reflect = Highlight(194, 132);
    private readonly Pen _reflection;
    private readonly Pen _bevel;
    private readonly Pen _light = new(new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = RelativePoint.BottomRight,
        GradientStops =
        {
            new GradientStop(Color.FromArgb(160, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(16, 175, 228, 255), .24),
            new GradientStop(Color.FromArgb(102, 243, 255, 255), .38),
            new GradientStop(Color.FromArgb(8, 255, 255, 255), .48),
            new GradientStop(Color.FromArgb(48, 216, 236, 255), .79),
            new GradientStop(Color.FromArgb(168, 255, 255, 255), 1),
        },
    }, 1.3);
    private readonly Pen _shade = new(new SolidColorBrush(Color.FromArgb(28, 1, 16, 56)), 1);
    private Control? _host;
    private TopLevel? _window;
    private Point? _pointer;

    static LiquidGlassLens() => AffectsRender<LiquidGlassLens>(BackdropProperty, CornerRadiusProperty, TintProperty);

    public LiquidGlassLens()
    {
        IsHitTestVisible = false;
        _bevel = new Pen(_sample, 3);
        _reflection = new Pen(_reflect, 1.8);
    }

    public IBrush? Backdrop
    {
        get => GetValue(BackdropProperty);
        set => SetValue(BackdropProperty, value);
    }

    public IBrush? Tint
    {
        get => GetValue(TintProperty);
        set => SetValue(TintProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public bool EdgeOnly { get; set; }

    private static RadialGradientBrush Highlight(byte alpha, double radius) => new()
    {
        RadiusX = new RelativeScalar(radius, RelativeUnit.Absolute),
        RadiusY = new RelativeScalar(radius, RelativeUnit.Absolute),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(alpha, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(0, 234, 248, 255), 1),
        },
    };

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateHost();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachHost();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && VisualRoot is not null) UpdateHost();
        if (change.Property == BackdropProperty)
        {
            _sample.Source = (Backdrop as ImageBrush)?.Source;
            _frost.Source = (Application.Current as App)?.GlassArtwork.GetDiffuse(_sample.Source);
        }
    }

    private void UpdateHost()
    {
        DetachHost();
        if (!IsVisible || Parent is not Control panel) return;
        // Include empty space between form fields. Transparent panel gaps are hit
        // on the painted border, not its child panel.
        var host = panel.Parent as Border ?? panel;
        _host = host;
        _window = TopLevel.GetTopLevel(host);
        if (_window is not null) _window.SizeChanged += OnWindowSizeChanged;
        host.AddHandler(PointerMovedEvent, TrackPointer, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.PointerExited += EndHighlight;
    }

    private void DetachHost()
    {
        if (_host is null) return;
        if (_window is not null) _window.SizeChanged -= OnWindowSizeChanged;
        _window = null;
        _host.RemoveHandler(PointerMovedEvent, TrackPointer);
        _host.PointerExited -= EndHighlight;
        _host = null;
        _pointer = null;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => InvalidateVisual();

    private void TrackPointer(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (EdgeOnly && new Rect(Bounds.Size).Deflate(135).Contains(p))
        {
            EndHighlight(sender, e);
            return;
        }
        if (_pointer is { } prev && Math.Abs(p.X - prev.X) < 2 && Math.Abs(p.Y - prev.Y) < 2) return;
        _pointer = p;
        InvalidateVisual();
    }

    private void EndHighlight(object? sender, PointerEventArgs e)
    {
        if (_pointer is null) return;
        _pointer = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 12 || Bounds.Height < 12) return;
        var rect = new Rect(Bounds.Size);
        var radius = CornerRadius.TopLeft;
        if (_sample.Source is not null && _window is { } window &&
            this.TranslatePoint(default, window) is { } origin && window.Bounds.Width > 0 && window.Bounds.Height > 0)
        {
            // Sample around the same center as the actual pane. The tighter field
            // of view bends the light bands inward instead of repeating a border texture.
            RelativeRect Sample(double inset)
            {
                var src = new Rect(origin, Bounds.Size).Deflate(new Thickness(rect.Width * inset, rect.Height * inset));
                return new RelativeRect(src.X / window.Bounds.Width, src.Y / window.Bounds.Height,
                    src.Width / window.Bounds.Width, src.Height / window.Bounds.Height, RelativeUnit.Relative);
            }
            if (Tint is not null && _frost.Source is not null)
            {
                _frost.SourceRect = Sample(.018);
                context.DrawRectangle(_frost, null, rect, radius, radius);
                context.DrawRectangle(Tint, null, rect, radius, radius);
            }
            _sample.SourceRect = Sample(.09);
            context.DrawRectangle(null, _bevel, rect.Deflate(1.5), radius - 1.5, radius - 1.5);
        }
        context.DrawRectangle(null, _light, rect.Deflate(.5), radius - .5, radius - .5);
        context.DrawRectangle(null, _shade, rect.Deflate(3.5), radius - 3.5, radius - 3.5);
        if (_pointer is not { } p) return;
        var center = new RelativePoint(p, RelativeUnit.Absolute);
        _shine.Center = _shine.GradientOrigin = center;
        _reflect.Center = _reflect.GradientOrigin = center;
        context.DrawRectangle(EdgeOnly ? null : _shine, _reflection, rect.Deflate(1), radius - 1, radius - 1);
    }
}
