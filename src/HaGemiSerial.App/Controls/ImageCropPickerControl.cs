using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HaGemiSerial.App.Controls;

/// <summary>
/// Compact interactive visual crop rectangle picker for custom background wallpapers.
/// Supports dragging inside to move, dragging corners to resize, dragging outside to draw a new region,
/// and double-clicking to reset to full image (0, 0, 1, 1).
/// </summary>
public sealed class ImageCropPickerControl : Control
{
    public static readonly StyledProperty<Bitmap?> SourceImageProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, Bitmap?>(nameof(SourceImage));

    public static readonly StyledProperty<double> CropXProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, double>(nameof(CropX), 0.0, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> CropYProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, double>(nameof(CropY), 0.0, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> CropWProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, double>(nameof(CropW), 1.0, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> CropHProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, double>(nameof(CropH), 1.0, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private static readonly IBrush ScrimBrush = new SolidColorBrush(Color.FromArgb(148, 0, 0, 0));
    private static readonly IBrush HandleFillBrush = Brushes.White;
    private static readonly Pen CropBorderPen = new(new SolidColorBrush(Color.Parse("#4FC1FF")), 1.6);
    private static readonly Pen GridLinePen = new(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 0.75);
    private static readonly Pen HandleStrokePen = new(new SolidColorBrush(Color.Parse("#007ACC")), 1.2);
    private static readonly Cursor CursorMove = new(StandardCursorType.SizeAll);
    private static readonly Cursor CursorCross = new(StandardCursorType.Cross);
    private static readonly Cursor CursorNwSe = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor CursorNeSw = new(StandardCursorType.TopRightCorner);

    private const double MinNormSize = 0.08;
    private const double HandleHitRadius = 9.0;

    private enum DragMode { None, Move, ResizeNW, ResizeNE, ResizeSW, ResizeSE, DrawNew }

    private DragMode _dragMode;
    private Point _dragStartNorm;
    private double _origX, _origY, _origW, _origH;

    static ImageCropPickerControl()
    {
        AffectsRender<ImageCropPickerControl>(
            SourceImageProperty, CropXProperty, CropYProperty, CropWProperty, CropHProperty);
    }

    public ImageCropPickerControl()
    {
        ClipToBounds = true;
    }

    public Bitmap? SourceImage
    {
        get => GetValue(SourceImageProperty);
        set => SetValue(SourceImageProperty, value);
    }

    public double CropX
    {
        get => GetValue(CropXProperty);
        set => SetValue(CropXProperty, value);
    }

    public double CropY
    {
        get => GetValue(CropYProperty);
        set => SetValue(CropYProperty, value);
    }

    public double CropW
    {
        get => GetValue(CropWProperty);
        set => SetValue(CropWProperty, value);
    }

    public double CropH
    {
        get => GetValue(CropHProperty);
        set => SetValue(CropHProperty, value);
    }

    private Rect ComputeImageRect()
    {
        var bmp = SourceImage;
        if (bmp is null || bmp.PixelSize.Width <= 0 || bmp.PixelSize.Height <= 0 || Bounds.Width <= 2 || Bounds.Height <= 2)
        {
            return default;
        }

        var pad = 4.0;
        var availW = Math.Max(1.0, Bounds.Width - pad * 2);
        var availH = Math.Max(1.0, Bounds.Height - pad * 2);
        var scale = Math.Min(availW / bmp.PixelSize.Width, availH / bmp.PixelSize.Height);
        var drawW = bmp.PixelSize.Width * scale;
        var drawH = bmp.PixelSize.Height * scale;
        var left = (Bounds.Width - drawW) * 0.5;
        var top = (Bounds.Height - drawH) * 0.5;
        return new Rect(left, top, drawW, drawH);
    }

    private Rect ComputeCropRectInControl(Rect imgRect)
    {
        var cx = Math.Clamp(CropX, 0.0, 0.95);
        var cy = Math.Clamp(CropY, 0.0, 0.95);
        var cw = Math.Clamp(CropW <= 0 ? 1.0 : CropW, MinNormSize, 1.0 - cx);
        var ch = Math.Clamp(CropH <= 0 ? 1.0 : CropH, MinNormSize, 1.0 - cy);
        return new Rect(
            imgRect.X + cx * imgRect.Width,
            imgRect.Y + cy * imgRect.Height,
            cw * imgRect.Width,
            ch * imgRect.Height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bmp = SourceImage;
        var imgRect = ComputeImageRect();
        if (bmp is null || imgRect.Width <= 1 || imgRect.Height <= 1)
        {
            return;
        }

        context.DrawImage(bmp, new Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height), imgRect);

        var crop = ComputeCropRectInControl(imgRect);

        // Darken the 4 strips outside the crop region
        if (crop.Top > imgRect.Top)
            context.FillRectangle(ScrimBrush, new Rect(imgRect.Left, imgRect.Top, imgRect.Width, crop.Top - imgRect.Top));
        if (crop.Bottom < imgRect.Bottom)
            context.FillRectangle(ScrimBrush, new Rect(imgRect.Left, crop.Bottom, imgRect.Width, imgRect.Bottom - crop.Bottom));
        if (crop.Left > imgRect.Left)
            context.FillRectangle(ScrimBrush, new Rect(imgRect.Left, crop.Top, crop.Left - imgRect.Left, crop.Height));
        if (crop.Right < imgRect.Right)
            context.FillRectangle(ScrimBrush, new Rect(crop.Right, crop.Top, imgRect.Right - crop.Right, crop.Height));

        // Subtle rule-of-thirds guides inside crop box
        var x1 = crop.Left + crop.Width / 3.0;
        var x2 = crop.Left + crop.Width * 2.0 / 3.0;
        var y1 = crop.Top + crop.Height / 3.0;
        var y2 = crop.Top + crop.Height * 2.0 / 3.0;
        context.DrawLine(GridLinePen, new Point(x1, crop.Top), new Point(x1, crop.Bottom));
        context.DrawLine(GridLinePen, new Point(x2, crop.Top), new Point(x2, crop.Bottom));
        context.DrawLine(GridLinePen, new Point(crop.Left, y1), new Point(crop.Right, y1));
        context.DrawLine(GridLinePen, new Point(crop.Left, y2), new Point(crop.Right, y2));

        // Crisp crop border + 4 corner handles
        context.DrawRectangle(null, CropBorderPen, crop);
        const double r = 3.5;
        DrawHandle(context, crop.TopLeft, r);
        DrawHandle(context, crop.TopRight, r);
        DrawHandle(context, crop.BottomLeft, r);
        DrawHandle(context, crop.BottomRight, r);
    }

    private static void DrawHandle(DrawingContext context, Point pt, double radius)
    {
        context.DrawRectangle(HandleFillBrush, HandleStrokePen,
            new Rect(pt.X - radius, pt.Y - radius, radius * 2, radius * 2), 1.5f);
    }

    private DragMode HitTestDragMode(Point pos, Rect imgRect)
    {
        var crop = ComputeCropRectInControl(imgRect);
        static bool Near(Point a, Point b) => Math.Abs(a.X - b.X) <= HandleHitRadius && Math.Abs(a.Y - b.Y) <= HandleHitRadius;
        if (Near(pos, crop.TopLeft)) return DragMode.ResizeNW;
        if (Near(pos, crop.TopRight)) return DragMode.ResizeNE;
        if (Near(pos, crop.BottomLeft)) return DragMode.ResizeSW;
        if (Near(pos, crop.BottomRight)) return DragMode.ResizeSE;
        if (crop.Contains(pos)) return DragMode.Move;
        return DragMode.DrawNew;
    }

    private static Point ToNorm(Point pos, Rect imgRect) => new(
        Math.Clamp((pos.X - imgRect.X) / Math.Max(1.0, imgRect.Width), 0.0, 1.0),
        Math.Clamp((pos.Y - imgRect.Y) / Math.Max(1.0, imgRect.Height), 0.0, 1.0));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount >= 2)
        {
            SetCrop(0.0, 0.0, 1.0, 1.0);
            e.Handled = true;
            return;
        }

        var imgRect = ComputeImageRect();
        if (imgRect.Width <= 1 || imgRect.Height <= 1) return;

        var pos = e.GetPosition(this);
        _dragMode = HitTestDragMode(pos, imgRect);
        _dragStartNorm = ToNorm(pos, imgRect);
        _origX = Math.Clamp(CropX, 0.0, 0.95);
        _origY = Math.Clamp(CropY, 0.0, 0.95);
        _origW = Math.Clamp(CropW <= 0 ? 1.0 : CropW, MinNormSize, 1.0 - _origX);
        _origH = Math.Clamp(CropH <= 0 ? 1.0 : CropH, MinNormSize, 1.0 - _origY);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var imgRect = ComputeImageRect();
        if (imgRect.Width <= 1 || imgRect.Height <= 1) return;

        var pos = e.GetPosition(this);
        if (_dragMode == DragMode.None)
        {
            Cursor = HitTestDragMode(pos, imgRect) switch
            {
                DragMode.ResizeNW or DragMode.ResizeSE => CursorNwSe,
                DragMode.ResizeNE or DragMode.ResizeSW => CursorNeSw,
                DragMode.Move => CursorMove,
                _ => CursorCross,
            };
            return;
        }

        var cur = ToNorm(pos, imgRect);
        var dx = cur.X - _dragStartNorm.X;
        var dy = cur.Y - _dragStartNorm.Y;
        var origRight = _origX + _origW;
        var origBottom = _origY + _origH;

        switch (_dragMode)
        {
            case DragMode.Move:
            {
                var nx = Math.Clamp(_origX + dx, 0.0, 1.0 - _origW);
                var ny = Math.Clamp(_origY + dy, 0.0, 1.0 - _origH);
                SetCrop(nx, ny, _origW, _origH);
                break;
            }
            case DragMode.ResizeNW:
            {
                var nx = Math.Clamp(_origX + dx, 0.0, origRight - MinNormSize);
                var ny = Math.Clamp(_origY + dy, 0.0, origBottom - MinNormSize);
                SetCrop(nx, ny, origRight - nx, origBottom - ny);
                break;
            }
            case DragMode.ResizeNE:
            {
                var right = Math.Clamp(origRight + dx, _origX + MinNormSize, 1.0);
                var ny = Math.Clamp(_origY + dy, 0.0, origBottom - MinNormSize);
                SetCrop(_origX, ny, right - _origX, origBottom - ny);
                break;
            }
            case DragMode.ResizeSW:
            {
                var nx = Math.Clamp(_origX + dx, 0.0, origRight - MinNormSize);
                var bottom = Math.Clamp(origBottom + dy, _origY + MinNormSize, 1.0);
                SetCrop(nx, _origY, origRight - nx, bottom - _origY);
                break;
            }
            case DragMode.ResizeSE:
            {
                var right = Math.Clamp(origRight + dx, _origX + MinNormSize, 1.0);
                var bottom = Math.Clamp(origBottom + dy, _origY + MinNormSize, 1.0);
                SetCrop(_origX, _origY, right - _origX, bottom - _origY);
                break;
            }
            case DragMode.DrawNew:
            {
                var left = Math.Min(_dragStartNorm.X, cur.X);
                var top = Math.Min(_dragStartNorm.Y, cur.Y);
                var w = Math.Max(MinNormSize, Math.Abs(cur.X - _dragStartNorm.X));
                var h = Math.Max(MinNormSize, Math.Abs(cur.Y - _dragStartNorm.Y));
                if (left + w > 1.0) left = 1.0 - w;
                if (top + h > 1.0) top = 1.0 - h;
                SetCrop(Math.Max(0.0, left), Math.Max(0.0, top), w, h);
                break;
            }
        }

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            if (Equals(e.Pointer.Captured, this)) e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragMode = DragMode.None;
    }

    private void SetCrop(double x, double y, double w, double h)
    {
        CropX = Math.Round(Math.Clamp(x, 0.0, 0.95), 4);
        CropY = Math.Round(Math.Clamp(y, 0.0, 0.95), 4);
        CropW = Math.Round(Math.Clamp(w, MinNormSize, 1.0 - CropX), 4);
        CropH = Math.Round(Math.Clamp(h, MinNormSize, 1.0 - CropY), 4);
    }
}
