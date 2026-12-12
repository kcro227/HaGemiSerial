using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Encapsulates proportional horizontal/vertical split grid layout, ease-out spring animation,
/// and sash pointer dragging for <see cref="MainWindow"/>.
/// </summary>
internal sealed class WorkspaceSplitController
{
    private static readonly Cursor CursorHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor CursorVerticalSplit = new(StandardCursorType.SizeNorthSouth);

    private readonly Grid _splitGrid;
    private readonly Control _primaryGroupView;
    private readonly Border _splitDragSplitter;
    private readonly Border _splitSashLine;
    private readonly Panel _secondaryGroupHost;
    private readonly Func<MainWindowViewModel?> _getVm;

    private bool _draggingSplit;
    private double _splitDragStartPos;
    private double _splitStartPrimarySize;
    private double _splitRatio = 0.5;
    private DispatcherTimer? _splitAnimTimer;
    private double _splitAnimStartRatio;
    private double _splitAnimTargetRatio;
    private DateTime _splitAnimStartUtc;
    private double _splitAnimDurationMs = 220.0;
    private bool _wasSplitActive;

    public WorkspaceSplitController(
        Grid splitGrid,
        Control primaryGroupView,
        Border splitDragSplitter,
        Border splitSashLine,
        Panel secondaryGroupHost,
        Func<MainWindowViewModel?> getVm)
    {
        _splitGrid = splitGrid;
        _primaryGroupView = primaryGroupView;
        _splitDragSplitter = splitDragSplitter;
        _splitSashLine = splitSashLine;
        _secondaryGroupHost = secondaryGroupHost;
        _getVm = getVm;
    }

    public void OnSplitStateChanged()
    {
        var vm = _getVm();
        var isSplit = vm?.IsSplitActive == true;
        var justOpened = isSplit && !_wasSplitActive;
        _wasSplitActive = isSplit;

        if (justOpened && App.VisualVerification is null)
        {
            _secondaryGroupHost.Opacity = 0.0;
            _secondaryGroupHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.96)");
            UpdateLayout(overrideRatio: 0.92);
            StartAnimation(0.92, _splitRatio, durationMs: 240.0);
            Dispatcher.UIThread.Post(() =>
            {
                if (_getVm()?.IsSplitActive == true)
                {
                    _secondaryGroupHost.Opacity = 1.0;
                    _secondaryGroupHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
                }
            }, DispatcherPriority.Render);
        }
        else
        {
            StopAnimation();
            _secondaryGroupHost.Opacity = 1.0;
            _secondaryGroupHost.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
            UpdateLayout();
        }
    }

    public void SetSplitRatio(double ratio, bool animate = false)
    {
        var clamped = Math.Clamp(ratio, 0.2, 0.8);
        if (animate && App.VisualVerification is null && _getVm()?.IsSplitActive == true)
        {
            var from = _splitRatio;
            _splitRatio = clamped;
            StartAnimation(from, clamped, durationMs: 200.0);
        }
        else
        {
            StopAnimation();
            _splitRatio = clamped;
            UpdateLayout();
        }
    }

    public void UpdateLayout(double? overrideRatio = null)
    {
        var vm = _getVm();
        var isSplit = vm?.IsSplitActive == true;
        var isVertical = vm?.IsVerticalSplit == true;
        if (isSplit)
        {
            var ratio = Math.Clamp(overrideRatio ?? _splitRatio, 0.08, 0.94);
            if (isVertical)
            {
                _splitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                _splitGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);
                _splitGrid.ColumnDefinitions[2].Width = new GridLength(0, GridUnitType.Pixel);
                _splitGrid.RowDefinitions[0].Height = new GridLength(ratio, GridUnitType.Star);
                _splitGrid.RowDefinitions[1].Height = new GridLength(6, GridUnitType.Pixel);
                _splitGrid.RowDefinitions[2].Height = new GridLength(1.0 - ratio, GridUnitType.Star);

                Grid.SetColumn(_splitDragSplitter, 0);
                Grid.SetRow(_splitDragSplitter, 1);
                _splitDragSplitter.Width = double.NaN;
                _splitDragSplitter.Height = 6;
                _splitDragSplitter.Margin = new Thickness(4, 0);
                _splitDragSplitter.Cursor = CursorVerticalSplit;

                _splitSashLine.Width = double.NaN;
                _splitSashLine.Height = 2;
                _splitSashLine.HorizontalAlignment = HorizontalAlignment.Stretch;
                _splitSashLine.VerticalAlignment = VerticalAlignment.Center;

                Grid.SetColumn(_secondaryGroupHost, 0);
                Grid.SetRow(_secondaryGroupHost, 2);
            }
            else
            {
                _splitGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
                _splitGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
                _splitGrid.RowDefinitions[2].Height = new GridLength(0, GridUnitType.Pixel);
                _splitGrid.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
                _splitGrid.ColumnDefinitions[1].Width = new GridLength(6, GridUnitType.Pixel);
                _splitGrid.ColumnDefinitions[2].Width = new GridLength(1.0 - ratio, GridUnitType.Star);

                Grid.SetColumn(_splitDragSplitter, 1);
                Grid.SetRow(_splitDragSplitter, 0);
                _splitDragSplitter.Width = 6;
                _splitDragSplitter.Height = double.NaN;
                _splitDragSplitter.Margin = new Thickness(0, 4);
                _splitDragSplitter.Cursor = CursorHorizontal;

                _splitSashLine.Width = 2;
                _splitSashLine.Height = double.NaN;
                _splitSashLine.HorizontalAlignment = HorizontalAlignment.Center;
                _splitSashLine.VerticalAlignment = VerticalAlignment.Stretch;

                Grid.SetColumn(_secondaryGroupHost, 2);
                Grid.SetRow(_secondaryGroupHost, 0);
            }

            _splitDragSplitter.IsVisible = true;
            _secondaryGroupHost.IsVisible = true;
        }
        else
        {
            _draggingSplit = false;
            _splitSashLine.Background = Brushes.Transparent;
            _splitDragSplitter.IsVisible = false;
            _secondaryGroupHost.IsVisible = false;
            _splitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            _splitGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);
            _splitGrid.ColumnDefinitions[2].Width = new GridLength(0, GridUnitType.Pixel);
            _splitGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            _splitGrid.RowDefinitions[1].Height = new GridLength(0, GridUnitType.Pixel);
            _splitGrid.RowDefinitions[2].Height = new GridLength(0, GridUnitType.Pixel);
        }

        _splitGrid.InvalidateMeasure();
    }

    public void StopAnimation()
    {
        if (_splitAnimTimer is not null)
        {
            _splitAnimTimer.Stop();
            _splitAnimTimer = null;
        }
    }

    public void SetHighlighted(bool highlighted)
    {
        if (highlighted && Application.Current?.TryFindResource("Brush.Focus", out var res) == true && res is IBrush b)
        {
            _splitSashLine.Background = b;
        }
        else if (!_draggingSplit)
        {
            _splitSashLine.Background = Brushes.Transparent;
        }
    }

    public void OnPointerPressed(Visual referenceVisual, PointerPressedEventArgs e)
    {
        var vm = _getVm();
        if (vm?.IsSplitActive != true || !e.GetCurrentPoint(referenceVisual).Properties.IsLeftButtonPressed)
        {
            return;
        }

        StopAnimation();
        _draggingSplit = true;
        var pos = e.GetPosition(_splitGrid);
        var isVertical = vm.IsVerticalSplit;
        _splitDragStartPos = isVertical ? pos.Y : pos.X;
        _splitStartPrimarySize = isVertical ? _primaryGroupView.Bounds.Height : _primaryGroupView.Bounds.Width;
        SetHighlighted(true);
        e.Pointer.Capture(_splitDragSplitter);
        e.Handled = true;
    }

    public void OnPointerMoved(PointerEventArgs e)
    {
        var vm = _getVm();
        if (!_draggingSplit || vm is null)
        {
            return;
        }

        var isVertical = vm.IsVerticalSplit;
        var pos = e.GetPosition(_splitGrid);
        var totalSize = Math.Max(1.0, (isVertical ? _splitGrid.Bounds.Height : _splitGrid.Bounds.Width) - 6.0);
        var minPane = Math.Min(isVertical ? 160.0 : 220.0, totalSize * 0.35);
        var delta = (isVertical ? pos.Y : pos.X) - _splitDragStartPos;
        var wantPrimary = Math.Clamp(_splitStartPrimarySize + delta, minPane, Math.Max(minPane, totalSize - minPane));
        _splitRatio = Math.Clamp(wantPrimary / totalSize, 0.2, 0.8);
        UpdateLayout();
    }

    public void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_draggingSplit)
        {
            _draggingSplit = false;
            e.Pointer.Capture(null);
            SetHighlighted(false);
            e.Handled = true;
        }
    }

    public void OnPointerCaptureLost()
    {
        _draggingSplit = false;
        SetHighlighted(false);
    }

    public void OnDoubleTapped(TappedEventArgs e)
    {
        if (_getVm()?.IsSplitActive == true)
        {
            SetSplitRatio(0.5, animate: true);
            e.Handled = true;
        }
    }

    private void StartAnimation(double fromRatio, double toRatio, double durationMs)
    {
        StopAnimation();
        _splitAnimStartRatio = fromRatio;
        _splitAnimTargetRatio = toRatio;
        _splitAnimDurationMs = Math.Max(16.0, durationMs);
        _splitAnimStartUtc = DateTime.UtcNow;

        _splitAnimTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            if (_getVm()?.IsSplitActive != true)
            {
                StopAnimation();
                return;
            }

            var elapsed = (DateTime.UtcNow - _splitAnimStartUtc).TotalMilliseconds;
            var t = Math.Clamp(elapsed / _splitAnimDurationMs, 0.0, 1.0);
            var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            var current = _splitAnimStartRatio + (_splitAnimTargetRatio - _splitAnimStartRatio) * eased;
            UpdateLayout(overrideRatio: current);
            if (t >= 1.0)
            {
                StopAnimation();
                UpdateLayout();
            }
        });
        _splitAnimTimer.Start();
    }
}
