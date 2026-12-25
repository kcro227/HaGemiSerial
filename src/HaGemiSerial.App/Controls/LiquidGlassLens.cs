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

    private ImageBrush? _sample;
    private ImageBrush? _frost;
    private RadialGradientBrush? _shine;
    private RadialGradientBrush? _reflect;
    private Pen? _reflection;
    private Pen? _bevel;
    private Pen? _light;
    private Pen? _shade;
    private Control? _host;
    private TopLevel? _window;
    private Point? _pointer;
    private readonly Action<TimeSpan> _pointerFrame;
    private bool _pointerFramePending;

    static LiquidGlassLens() => AffectsRender<LiquidGlassLens>(BackdropProperty, CornerRadiusProperty, TintProperty);

    public LiquidGlassLens()
    {
        IsHitTestVisible = false;
        _pointerFrame = _ =>
        {
            if (!_pointerFramePending) return;
            _pointerFramePending = false;
            if (IsVisible) InvalidateVisual();
        };
    }

    private void EnsureResources()
    {
        if (_sample is not null)
        {
            return;
        }

        _sample = new ImageBrush { Stretch = Stretch.Fill, Opacity = .60 };
        _frost = new ImageBrush { Stretch = Stretch.Fill, Opacity = .94 };
        _shine = Highlight(32, 155);
        _reflect = Highlight(194, 132);
        _bevel = new Pen(_sample, 3);
        _reflection = new Pen(_reflect, 1.8);
        _light = new Pen(new LinearGradientBrush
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
        _shade = new Pen(new SolidColorBrush(Color.FromArgb(28, 1, 16, 56)), 1);
        SyncBackdropSources();
    }

    private void SyncBackdropSources()
    {
        if (_sample is null || _frost is null)
        {
            return;
        }

        _sample.Source = (Backdrop as ImageBrush)?.Source;
        _frost.Source = (Application.Current as App)?.GlassArtwork.GetDiffuse(_sample.Source);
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
        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                EnsureResources();
                SyncBackdropSources();
            }
            else if (_sample is not null && _frost is not null)
            {
                // Release backdrop bitmap references when switching away from LiquidGlass
                _sample.Source = null;
                _frost.Source = null;
            }
            if (VisualRoot is not null) UpdateHost();
        }
        else if (change.Property == BackdropProperty && IsVisible)
        {
            EnsureResources();
            SyncBackdropSources();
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
        _pointerFramePending = false;
        if (_host is null) return;
        if (_window is not null) _window.SizeChanged -= OnWindowSizeChanged;
        _window = null;
        _host.RemoveHandler(PointerMovedEvent, TrackPointer);
        _host.PointerExited -= EndHighlight;
        _host = null;
        _pointer = null;
        if (!IsVisible && _sample is not null && _frost is not null)
        {
            _sample.Source = null;
            _frost.Source = null;
        }
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => InvalidateVisual();

    private void SchedulePointerRender()
    {
        if (_window is { } window)
        {
            if (_pointerFramePending) return;
            _pointerFramePending = true;
            window.RequestAnimationFrame(_pointerFrame);
            return;
        }

        InvalidateVisual();
    }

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
        SchedulePointerRender();
    }

    private void EndHighlight(object? sender, PointerEventArgs e)
    {
        if (_pointer is null) return;
        _pointer = null;
        SchedulePointerRender();
    }

    public override void Render(DrawingContext context)
    {
        if (!IsVisible || Bounds.Width < 12 || Bounds.Height < 12) return;
        EnsureResources();
        var rect = new Rect(Bounds.Size);
        // Each lens sits one DIP inside its host rim. Keep all strokes concentric
        // with the host by insetting the bounds and corner radii together.
        var surface = new RoundedRect(rect.Inflate(1), CornerRadius).Deflate(1, 1);
        if (_sample!.Source is not null && _window is { } window &&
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
            if (Tint is not null && _frost!.Source is not null)
            {
                _frost.SourceRect = Sample(.018);
                context.DrawRectangle(_frost, null, surface);
                context.DrawRectangle(Tint, null, surface);
            }
            _sample.SourceRect = Sample(.09);
            context.DrawRectangle(null, _bevel, surface.Deflate(1.5, 1.5));
        }
        context.DrawRectangle(null, _light, surface.Deflate(.5, .5));
        context.DrawRectangle(null, _shade, surface.Deflate(3.5, 3.5));
        if (_pointer is not { } p) return;
        var center = new RelativePoint(p, RelativeUnit.Absolute);
        _shine!.Center = _shine.GradientOrigin = center;
        _reflect!.Center = _reflect.GradientOrigin = center;
        context.DrawRectangle(EdgeOnly ? null : _shine, _reflection, surface.Deflate(1, 1));
    }
}
