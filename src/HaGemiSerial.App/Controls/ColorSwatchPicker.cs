using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HaGemiSerial.App.Services;

namespace HaGemiSerial.App.Controls;

/// <summary>
/// Interactive color swatch button that opens a sleek HSV 2D spectrum + rainbow hue bar + curated swatches Flyout.
/// Supports TwoWay binding to HEX color strings (e.g. "#0E639C") with optional empty-value fallback.
/// </summary>
public sealed class ColorSwatchPicker : UserControl
{
    public static readonly StyledProperty<string> HexColorProperty =
        AvaloniaProperty.Register<ColorSwatchPicker, string>(
            nameof(HexColor),
            defaultValue: string.Empty,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> FallbackHexProperty =
        AvaloniaProperty.Register<ColorSwatchPicker, string>(
            nameof(FallbackHex),
            defaultValue: "#0E639C");

    public static readonly StyledProperty<bool> AllowEmptyProperty =
        AvaloniaProperty.Register<ColorSwatchPicker, bool>(
            nameof(AllowEmpty),
            defaultValue: false);

    private static readonly string[] QuickSwatches =
    [
        // Vivid accents & terminal ink colors
        "#0E639C", "#0A84FF", "#38D1C0", "#56D364", "#CCA700", "#FF8C42", "#F14C4C", "#A78BFA",
        // Dark & light UI surfaces
        "#14161A", "#181818", "#1E1E1E", "#252526", "#323233", "#E7E7E7", "#F3F3F3", "#FFFFFF",
    ];

    private readonly Button _swatchButton;
    private readonly Border _swatchFill;
    private Flyout? _flyout;
    private SpectrumPad? _spectrumPad;
    private HueBar? _hueBar;
    private Border? _previewChip;
    private TextBox? _hexInput;
    private Button? _clearBtn;
    private bool _updatingFromPicker;

    private double _hue = 204.0;
    private double _sat = 0.91;
    private double _val = 0.61;

    public ColorSwatchPicker()
    {
        VerticalAlignment = VerticalAlignment.Center;

        _swatchFill = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.Parse("#0E639C")),
            BorderThickness = new Thickness(0.75),
            IsHitTestVisible = false,
        };
        _swatchFill.Bind(Border.BorderBrushProperty, _swatchFill.GetResourceObservable("Brush.BorderStrong"));

        _swatchButton = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _swatchFill,
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = false,
        };
        Width = 26;
        Height = 26;
        _swatchButton.Classes.Add("icon-btn");
        _swatchButton.Bind(ToolTip.TipProperty, _swatchButton.GetResourceObservable("Loc.Settings.ColorPicker"));
        _swatchButton.Click += (_, _) => OpenFlyout();

        Content = _swatchButton;
        SyncVisualFromHex();
    }

    public string HexColor
    {
        get => GetValue(HexColorProperty);
        set => SetValue(HexColorProperty, value);
    }

    public string FallbackHex
    {
        get => GetValue(FallbackHexProperty);
        set => SetValue(FallbackHexProperty, value);
    }

    public bool AllowEmpty
    {
        get => GetValue(AllowEmptyProperty);
        set => SetValue(AllowEmptyProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HexColorProperty || change.Property == FallbackHexProperty)
        {
            SyncVisualFromHex();
        }
        else if (change.Property == AllowEmptyProperty && _clearBtn is not null)
        {
            _clearBtn.IsVisible = AllowEmpty;
        }
    }

    private Color ResolveDisplayColor()
    {
        var fallback = ThemeService.TryParseColor(FallbackHex, Color.Parse("#0E639C"));
        return ThemeService.TryParseColor(HexColor, fallback);
    }

    private void SyncVisualFromHex()
    {
        var c = ResolveDisplayColor();
        _swatchFill.Background = new SolidColorBrush(c);

        if (!_updatingFromPicker)
        {
            RgbToHsv(c, out _hue, out _sat, out _val);
            SyncFlyoutControls(c);
        }
    }

    private void SyncFlyoutControls(Color c)
    {
        if (_spectrumPad is not null)
        {
            _spectrumPad.SetHsv(_hue, _sat, _val);
        }

        if (_hueBar is not null)
        {
            _hueBar.SetHue(_hue);
        }

        if (_previewChip is not null)
        {
            _previewChip.Background = new SolidColorBrush(c);
        }

        if (_hexInput is not null)
        {
            var formatted = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (!string.Equals(_hexInput.Text, formatted, StringComparison.OrdinalIgnoreCase))
            {
                _hexInput.Text = formatted;
            }
        }
    }

    private void CommitHsv()
    {
        var c = HsvToRgb(_hue, _sat, _val);
        var hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _updatingFromPicker = true;
        try
        {
            HexColor = hex;
            _swatchFill.Background = new SolidColorBrush(c);
            SyncFlyoutControls(c);
        }
        finally
        {
            _updatingFromPicker = false;
        }
    }

    private void OpenFlyout()
    {
        if (_flyout is null)
        {
            _spectrumPad = new SpectrumPad();
            _spectrumPad.SatValChanged += (s, v) =>
            {
                _sat = s;
                _val = v;
                CommitHsv();
            };

            _hueBar = new HueBar();
            _hueBar.HueChanged += h =>
            {
                _hue = h;
                CommitHsv();
            };

            var swatchGrid = new UniformGrid { Columns = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var hex in QuickSwatches)
            {
                var col = Color.Parse(hex);
                var btn = new Button
                {
                    Width = 22,
                    Height = 20,
                    Margin = new Thickness(2),
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(col),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Focusable = false,
                };
                btn.Classes.Add("swatch-chip");
                btn.Bind(BorderBrushProperty, btn.GetResourceObservable("Brush.BorderStrong"));
                ToolTip.SetTip(btn, hex);
                var captured = hex;
                btn.Click += (_, _) =>
                {
                    HexColor = captured;
                    SyncVisualFromHex();
                };
                swatchGrid.Children.Add(btn);
            }

            _previewChip = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
            };
            _previewChip.Bind(Border.BorderBrushProperty, _previewChip.GetResourceObservable("Brush.BorderStrong"));
            _hexInput = new TextBox
            {
                FontSize = 11.5,
                Height = 24,
                MinHeight = 24,
                Padding = new Thickness(6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontFamily = ThemeService.ResolveTerminalFontFamily("JetBrains Mono"),
            };
            _hexInput.Classes.Add("compact");
            _hexInput.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    CommitManualHexInput();
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    _flyout?.Hide();
                    e.Handled = true;
                }
            };
            _hexInput.LostFocus += (_, _) => CommitManualHexInput();

            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,6,*,Auto") };
            Grid.SetColumn(_previewChip, 0);
            Grid.SetColumn(_hexInput, 2);
            footer.Children.Add(_previewChip);
            footer.Children.Add(_hexInput);

            _clearBtn = new Button
            {
                Padding = new Thickness(7, 0),
                Height = 24,
                FontSize = 11,
                IsVisible = AllowEmpty,
            };
            _clearBtn.Bind(ContentControl.ContentProperty, _clearBtn.GetResourceObservable("Loc.Settings.ColorDefault"));
            _clearBtn.Classes.Add("compact");
            _clearBtn.Click += (_, _) =>
            {
                HexColor = string.Empty;
                SyncVisualFromHex();
                _flyout?.Hide();
            };
            Grid.SetColumn(_clearBtn, 3);
            _clearBtn.Margin = new Thickness(5, 0, 0, 0);
            footer.Children.Add(_clearBtn);

            var root = new StackPanel
            {
                Width = 216,
                Spacing = 8,
                Children =
                {
                    _spectrumPad,
                    _hueBar,
                    swatchGrid,
                    footer,
                },
            };

            _flyout = new Flyout
            {
                Content = root,
                Placement = PlacementMode.BottomEdgeAlignedLeft,
            };
        }

        if (_clearBtn is not null)
        {
            _clearBtn.IsVisible = AllowEmpty;
        }

        var current = ResolveDisplayColor();
        RgbToHsv(current, out _hue, out _sat, out _val);
        SyncFlyoutControls(current);
        _flyout.ShowAt(_swatchButton);
    }

    private void CommitManualHexInput()
    {
        if (_hexInput is null || _updatingFromPicker)
        {
            return;
        }

        var raw = _hexInput.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            if (AllowEmpty)
            {
                HexColor = string.Empty;
                SyncVisualFromHex();
            }
            else
            {
                SyncFlyoutControls(ResolveDisplayColor());
            }

            return;
        }

        if (!raw.StartsWith('#'))
        {
            raw = "#" + raw;
        }

        if (Color.TryParse(raw, out var parsed))
        {
            var normalized = $"#{parsed.R:X2}{parsed.G:X2}{parsed.B:X2}";
            HexColor = normalized;
            SyncVisualFromHex();
        }
        else
        {
            SyncFlyoutControls(ResolveDisplayColor());
        }
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        v = Math.Clamp(v, 0.0, 1.0);

        var c = v * s;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var m = v - c;

        var (r1, g1, b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255));
    }

    private static void RgbToHsv(Color c, out double h, out double s, out double v)
    {
        var r = c.R / 255.0;
        var g = c.G / 255.0;
        var b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        v = max;
        s = max <= 1e-6 ? 0.0 : delta / max;

        if (delta <= 1e-6)
        {
            h = 0.0;
            return;
        }

        if (Math.Abs(max - r) < 1e-6)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (Math.Abs(max - g) < 1e-6)
        {
            h = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / delta) + 4.0);
        }

        if (h < 0)
        {
            h += 360.0;
        }
    }

    /// <summary>2D Saturation (X) x Value (Y) interactive color pad.</summary>
    private sealed class SpectrumPad : Control
    {
        private static readonly Pen OuterRing = new(Brushes.Black, 1.5);
        private static readonly Pen InnerRing = new(Brushes.White, 1.5);
        private static readonly IBrush DarkOverlay = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
                new GradientStop(Color.FromArgb(255, 0, 0, 0), 1),
            ],
        };

        private double _hue;
        private double _cachedHue = double.NaN;
        private IBrush? _cachedHorizBrush;
        private double _sat = 1;
        private double _val = 1;
        private bool _dragging;

        public SpectrumPad()
        {
            Height = 116;
            ClipToBounds = true;
            Cursor = new Cursor(StandardCursorType.Cross);
        }

        public event Action<double, double>? SatValChanged;

        public void SetHsv(double h, double s, double v)
        {
            _hue = h;
            _sat = Math.Clamp(s, 0.0, 1.0);
            _val = Math.Clamp(v, 0.0, 1.0);
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var rect = new Rect(0, 0, Bounds.Width, Bounds.Height);
            if (rect.Width <= 1 || rect.Height <= 1) return;

            if (_cachedHorizBrush is null || Math.Abs(_cachedHue - _hue) > 1e-4)
            {
                _cachedHue = _hue;
                var pureHue = HsvToRgb(_hue, 1.0, 1.0);
                _cachedHorizBrush = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(Colors.White, 0),
                        new GradientStop(pureHue, 1),
                    ],
                }.ToImmutable();
            }

            context.DrawRectangle(_cachedHorizBrush, null, rect, 6, 6);
            context.DrawRectangle(DarkOverlay, null, rect, 6, 6);

            var cx = _sat * rect.Width;
            var cy = (1.0 - _val) * rect.Height;
            context.DrawEllipse(null, OuterRing, new Point(cx, cy), 6.5, 6.5);
            context.DrawEllipse(null, InnerRing, new Point(cx, cy), 5.0, 5.0);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragging = true;
                e.Pointer.Capture(this);
                UpdateFromPoint(e.GetPosition(this));
                e.Handled = true;
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_dragging)
            {
                UpdateFromPoint(e.GetPosition(this));
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_dragging)
            {
                _dragging = false;
                e.Pointer.Capture(null);
            }
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            _dragging = false;
        }

        private void UpdateFromPoint(Point p)
        {
            var w = Math.Max(1.0, Bounds.Width);
            var h = Math.Max(1.0, Bounds.Height);
            _sat = Math.Clamp(p.X / w, 0.0, 1.0);
            _val = Math.Clamp(1.0 - p.Y / h, 0.0, 1.0);
            InvalidateVisual();
            SatValChanged?.Invoke(_sat, _val);
        }
    }

    /// <summary>Horizontal 0°–360° rainbow hue slider bar.</summary>
    private sealed class HueBar : Control
    {
        private static readonly Pen ThumbBorder = new(Brushes.Black, 1.2);
        private static readonly IBrush RainbowBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.Parse("#FF0000"), 0.000),
                new GradientStop(Color.Parse("#FFFF00"), 0.167),
                new GradientStop(Color.Parse("#00FF00"), 0.333),
                new GradientStop(Color.Parse("#00FFFF"), 0.500),
                new GradientStop(Color.Parse("#0000FF"), 0.667),
                new GradientStop(Color.Parse("#FF00FF"), 0.833),
                new GradientStop(Color.Parse("#FF0000"), 1.000),
            ],
        };

        private double _hue;
        private bool _dragging;

        public HueBar()
        {
            Height = 14;
            Cursor = new Cursor(StandardCursorType.Hand);
        }

        public event Action<double>? HueChanged;

        public void SetHue(double h)
        {
            _hue = ((h % 360.0) + 360.0) % 360.0;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            var rect = new Rect(0, 2, Bounds.Width, Math.Max(2, Bounds.Height - 4));
            if (rect.Width <= 1) return;

            context.DrawRectangle(RainbowBrush, null, rect, 5, 5);
            var x = Math.Clamp((_hue / 360.0) * rect.Width, 5, Math.Max(5, rect.Width - 5));
            context.DrawEllipse(Brushes.White, ThumbBorder, new Point(x, Bounds.Height * 0.5), 6, 6);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragging = true;
                e.Pointer.Capture(this);
                UpdateFromPoint(e.GetPosition(this));
                e.Handled = true;
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_dragging)
            {
                UpdateFromPoint(e.GetPosition(this));
            }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_dragging)
            {
                _dragging = false;
                e.Pointer.Capture(null);
            }
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            _dragging = false;
        }

        private void UpdateFromPoint(Point p)
        {
            var w = Math.Max(1.0, Bounds.Width);
            _hue = Math.Clamp(p.X / w, 0.0, 1.0) * 359.9;
            InvalidateVisual();
            HueChanged?.Invoke(_hue);
        }
    }
}
