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

    public static readonly StyledProperty<Rect> CropProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, Rect>(nameof(Crop), new Rect(0, 0, 1, 1), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<string> AspectRatioProperty =
        AvaloniaProperty.Register<ImageCropPickerControl, string>(nameof(AspectRatio), "Free");

    private static readonly IBrush ScrimBrush = new SolidColorBrush(Color.FromArgb(148, 0, 0, 0));
    private static readonly IBrush HandleFillBrush = Brushes.White;
    private static readonly Pen CropBorderPen = new(new SolidColorBrush(Color.Parse("#4FC1FF")), 1.6);
    private static readonly Pen GridLinePen = new(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 0.75);
    private static readonly Pen HandleStrokePen = new(new SolidColorBrush(Color.Parse("#007ACC")), 1.2);
    private static readonly Cursor CursorMove = new(StandardCursorType.SizeAll);
    private static readonly Cursor CursorCross = new(StandardCursorType.Cross);
    private static readonly Cursor CursorNwSe = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor CursorNeSw = new(StandardCursorType.TopRightCorner);

    private const double HandleHitRadius = 9.0;

    private enum DragMode { None, Move, ResizeNW, ResizeNE, ResizeSW, ResizeSE, DrawNew }

    private DragMode _dragMode;
    private Point _dragStartNorm;
    private Rect _original;
    private Rect _preview;

    static ImageCropPickerControl()
    {
        AffectsRender<ImageCropPickerControl>(
            SourceImageProperty, CropProperty, AspectRatioProperty);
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

    public Rect Crop
    {
        get => GetValue(CropProperty);
        set => SetValue(CropProperty, value);
    }

    public string AspectRatio
    {
        get => GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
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
        var region = _dragMode == DragMode.None ? Crop : _preview;
        return new Rect(imgRect.X + region.X * imgRect.Width, imgRect.Y + region.Y * imgRect.Height,
            region.Width * imgRect.Width, region.Height * imgRect.Height);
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
            SetCurrentValue(CropProperty, CropGeometry.Centered(AspectRatio, SourceImage?.PixelSize ?? default));
            e.Handled = true;
            return;
        }

        var imgRect = ComputeImageRect();
        if (imgRect.Width <= 1 || imgRect.Height <= 1) return;

        var pos = e.GetPosition(this);
        var mode = HitTestDragMode(pos, imgRect);
        if (mode == DragMode.DrawNew && !imgRect.Contains(pos)) return;
        _dragMode = mode;
        _dragStartNorm = ToNorm(pos, imgRect);
        _preview = _original = Crop;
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
        if (_dragMode == DragMode.Move)
        {
            _preview = new Rect(Math.Clamp(_original.X + dx, 0, 1 - _original.Width),
                Math.Clamp(_original.Y + dy, 0, 1 - _original.Height), _original.Width, _original.Height);
        }
        else
        {
            var drawing = _dragMode == DragMode.DrawNew;
            var left = drawing ? dx < 0 : _dragMode is DragMode.ResizeNW or DragMode.ResizeSW;
            var top = drawing ? dy < 0 : _dragMode is DragMode.ResizeNW or DragMode.ResizeNE;
            var anchor = drawing ? _dragStartNorm : new Point(left ? _original.Right : _original.Left, top ? _original.Bottom : _original.Top);
            var width = (drawing ? 0 : _original.Width) + (left ? -dx : dx);
            var height = (drawing ? 0 : _original.Height) + (top ? -dy : dy);
            _preview = CropGeometry.Resize(anchor, left, top, width, height, AspectRatio, SourceImage?.PixelSize ?? default);
        }
        InvalidateVisual();

        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            SetCurrentValue(CropProperty, _preview);
            InvalidateVisual();
            if (Equals(e.Pointer.Captured, this)) e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragMode = DragMode.None;
        InvalidateVisual();
    }

}

internal static class CropGeometry
{
    private static double Slope(string aspect, PixelSize size)
    {
        var ratio = aspect switch { "1:1" => 1.0, "4:3" => 4.0 / 3, "16:9" => 16.0 / 9, _ => 0 };
        return ratio > 0 && size.Width > 0 && size.Height > 0 ? size.Width / (size.Height * ratio) : 0;
    }

    internal static Rect Centered(string aspect, PixelSize size, Rect? within = null)
    {
        var region = within ?? new Rect(0, 0, 1, 1);
        var slope = Slope(aspect, size);
        if (slope == 0) return region;
        var width = Math.Min(region.Width, region.Height / slope);
        var height = Math.Min(region.Height, width * slope);
        return new Rect(region.X + (region.Width - width) / 2, region.Y + (region.Height - height) / 2, width, height);
    }

    internal static Rect Resize(Point anchor, bool left, bool top, double width, double height, string aspect, PixelSize size)
    {
        var slope = Slope(aspect, size);
        var availableWidth = left ? anchor.X : 1 - anchor.X;
        var availableHeight = top ? anchor.Y : 1 - anchor.Y;
        if (slope > 0)
        {
            var limit = Math.Min(availableWidth, availableHeight / slope);
            var minTarget = Math.Min(0.05, 0.05 / slope);
            if (limit < minTarget)
            {
                // Keep a non-degenerate crop region even when starting a drag right on an image edge
                var clampedW = Math.Clamp(minTarget, 0.05, 1.0);
                var clampedH = Math.Min(1.0, clampedW * slope);
                if (clampedH > 1.0)
                {
                    clampedH = 1.0;
                    clampedW = clampedH / slope;
                }

                return new Rect(
                    Math.Clamp(left ? anchor.X - clampedW : anchor.X, 0, Math.Max(0, 1 - clampedW)),
                    Math.Clamp(top ? anchor.Y - clampedH : anchor.Y, 0, Math.Max(0, 1 - clampedH)),
                    clampedW,
                    clampedH);
            }

            var weight = slope * size.Height / size.Width;
            var projected = (width + height / slope * weight * weight) / (1 + weight * weight);
            width = Math.Clamp(projected, minTarget, limit);
            height = width * slope;
        }
        else
        {
            width = Math.Clamp(width, 0.05, Math.Max(0.05, availableWidth));
            height = Math.Clamp(height, 0.05, Math.Max(0.05, availableHeight));
        }
        return new Rect(Math.Clamp(left ? anchor.X - width : anchor.X, 0, Math.Max(0, 1 - width)),
            Math.Clamp(top ? anchor.Y - height : anchor.Y, 0, Math.Max(0, 1 - height)), width, Math.Min(1, height));
    }
}
