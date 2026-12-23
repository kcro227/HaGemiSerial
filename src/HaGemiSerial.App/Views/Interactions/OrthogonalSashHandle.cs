using Avalonia;
using Avalonia.Controls;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Unified handle representing any draggable resize sash in the window (sidebar vertical sash,
/// shared bottom TX sash, or any nested horizontal/vertical split divider inside <see cref="WorkspaceSplitHost"/>).
/// Enables VS Code-style 4-way (<c>SizeAll</c>) simultaneous dual-axis resizing at every T-junction
/// and 4-pane <c>+</c> intersection across the entire layout.
/// </summary>
public sealed class OrthogonalSashHandle
{
    public const double DefaultJunctionHitRadius = 14.0;

    /// <summary>
    /// <c>true</c> for a horizontal divider bar that resizes along the Y axis (top/bottom panes, TX height);
    /// <c>false</c> for a vertical divider bar that resizes along the X axis (sidebar width, left/right panes).
    /// </summary>
    public required bool IsVerticalDrag { get; init; }

    public required Func<Visual, Rect?> GetBoundsInWindow { get; init; }
    public required Func<object> BeginDrag { get; init; }
    public required Action<object, double> ApplyDelta { get; init; }
    public Action? EndDrag { get; init; }

    /// <summary>
    /// Tests whether a window-space pointer position falls within the orthogonal T/+ junction zone
    /// of a sash bar whose window-space rectangle is <paramref name="barRect"/>.
    /// </summary>
    public static bool Intersects(
        Rect barRect,
        Point windowPos,
        bool barIsVerticalDrag,
        double radius = DefaultJunctionHitRadius)
    {
        if (barRect.Width <= 0 || barRect.Height <= 0)
        {
            return false;
        }

        if (barIsVerticalDrag)
        {
            // Horizontal bar dragging Y: pointer must be near bar's Y center and within X span (extended by radius at both ends).
            var centerY = barRect.Y + barRect.Height / 2.0;
            return Math.Abs(windowPos.Y - centerY) <= radius
                && windowPos.X >= barRect.Left - radius
                && windowPos.X <= barRect.Right + radius;
        }

        // Vertical bar dragging X: pointer must be near bar's X center and within Y span (extended by radius at both ends).
        var centerX = barRect.X + barRect.Width / 2.0;
        return Math.Abs(windowPos.X - centerX) <= radius
            && windowPos.Y >= barRect.Top - radius
            && windowPos.Y <= barRect.Bottom + radius;
    }

    public bool IntersectsWindowPoint(Visual window, Point windowPos, double radius = DefaultJunctionHitRadius)
    {
        var rect = GetBoundsInWindow(window);
        return rect.HasValue && Intersects(rect.Value, windowPos, IsVerticalDrag, radius);
    }

    public static Rect? TryGetControlRectInWindow(Control control, Visual window)
    {
        if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
        {
            return null;
        }

        var origin = control.TranslatePoint(default, window);
        return origin.HasValue ? new Rect(origin.Value, control.Bounds.Size) : null;
    }
}

internal readonly record struct ActiveOrthogonalDrag(OrthogonalSashHandle Handle, object State);

// One instance per gesture. An uncancellable callback from an ended drag can only see
// its own already-flushed point, even if the same splitter is pressed again immediately.
internal sealed class SashDragFrame
{
    private readonly TopLevel _host;
    private readonly Action<Point> _apply;
    private readonly Action<TimeSpan> _onFrame;
    private Point _pending;
    private bool _queued;

    public SashDragFrame(TopLevel host, Action<Point> apply)
    {
        _host = host;
        _apply = apply;
        _onFrame = _ => Flush();
    }

    public void Move(Point position)
    {
        _pending = position;
        if (_queued) return;
        _queued = true;
        _host.RequestAnimationFrame(_onFrame);
    }

    public void Flush()
    {
        if (!_queued) return;
        _queued = false;
        _apply(_pending);
    }
}
