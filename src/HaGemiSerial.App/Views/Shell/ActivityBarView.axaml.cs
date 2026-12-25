using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;

namespace HaGemiSerial.App.Views.Shell;

public partial class ActivityBarView : UserControl
{
    private MainWindowViewModel? _vm;
    private double _lastIndicatorY = double.NaN;
    private bool? _lastSidebarOpen;
    private readonly ScaleTransform _indicatorScale = new(1.0, 1.0);
    private readonly TranslateTransform _indicatorTranslate = new(0.0, 12.0);
    private readonly TransformGroup _indicatorTransform = new();
    private readonly SpringMotion1D _indicatorSpring;

    public ActivityBarView()
    {
        InitializeComponent();
        _indicatorTransform.Children.Add(_indicatorScale);
        _indicatorTransform.Children.Add(_indicatorTranslate);
        ActiveIndicatorPill.RenderTransform = _indicatorTransform;
        _indicatorSpring = new SpringMotion1D(
            ActiveIndicatorPill,
            ApplyIndicatorPhysics,
            omega: 24.0,
            zeta: 0.80);
        DataContextChanged += OnDataContextChanged;
    }

    private void ApplyIndicatorPhysics(double y, double velocity)
    {
        var baseScaleY = _vm?.ShowSidebar == true ? 1.0 : 0.45;
        // Apple Dynamic Island / Argus fluid stretch proportional to instantaneous glide velocity
        var velocityStretch = 1.0 + Math.Clamp(Math.Abs(velocity) / 1450.0, 0.0, 0.42);
        _indicatorScale.ScaleY = baseScaleY * velocityStretch;
        _indicatorTranslate.Y = y;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActivityBarRoot.SizeChanged += OnActivityBarSizeChanged;
        if (_vm is null && DataContext is MainWindowViewModel vm)
        {
            _vm = vm;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }

        Dispatcher.UIThread.Post(() => UpdateIndicatorPosition(instant: true), DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _indicatorSpring.Stop();
        ActivityBarRoot.SizeChanged -= OnActivityBarSizeChanged;
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            Dispatcher.UIThread.Post(() => UpdateIndicatorPosition(instant: true), DispatcherPriority.Loaded);
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.ActiveActivity)
            or nameof(MainWindowViewModel.ActiveActivityIndex)
            or nameof(MainWindowViewModel.ShowSidebar)
            or nameof(MainWindowViewModel.IsConnectionsTab)
            or nameof(MainWindowViewModel.IsFilesTab)
            or nameof(MainWindowViewModel.IsHighlightsTab)
            or nameof(MainWindowViewModel.IsWaveformTab)
            or nameof(MainWindowViewModel.IsProtocolsTab)
            or nameof(MainWindowViewModel.IsPluginsTab)
            or nameof(MainWindowViewModel.IsPluginSection)
            or nameof(MainWindowViewModel.IsQuickCommandsTab)
            or nameof(MainWindowViewModel.IsSettingsTab)
            or nameof(MainWindowViewModel.IsAboutTab))
        {
            Dispatcher.UIThread.Post(() => UpdateIndicatorPosition(instant: false), DispatcherPriority.Render);
        }
    }

    private void OnActivityBarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null)
        {
            UpdateIndicatorPosition(instant: true);
        }
    }

    private Button? ResolveActiveButton()
    {
        if (_vm is null)
        {
            return null;
        }

        if (_vm.IsConnectionsTab) return BtnConnections;
        if (_vm.IsFilesTab) return BtnFiles;
        if (_vm.IsHighlightsTab) return BtnHighlights;
        if (_vm.IsWaveformTab) return BtnWaveform;
        if (_vm.IsProtocolsTab) return BtnProtocols;
        if (_vm.IsPluginSection) return BtnPlugins;
        if (_vm.IsQuickCommandsTab) return BtnCommands;
        if (_vm.IsAboutTab) return BtnAbout;
        if (_vm.IsSettingsTab) return BtnSettings;
        return null;
    }

    private void UpdateIndicatorPosition(bool instant = false)
    {
        var activeBtn = ResolveActiveButton();
        if (activeBtn is null || activeBtn.Bounds.Height <= 0)
        {
            ActiveIndicatorPill.Opacity = 0;
            return;
        }

        var host = ActiveIndicatorPill.Parent as Visual ?? ActivityBarRoot;
        var center = activeBtn.TranslatePoint(new Point(0, activeBtn.Bounds.Height / 2.0), host);
        if (center is null)
        {
            return;
        }

        var targetY = Math.Max(4.0, Math.Round(center.Value.Y - ActiveIndicatorPill.Height / 2.0));
        var open = _vm?.ShowSidebar == true;
        if (!double.IsNaN(_lastIndicatorY) && Math.Abs(_lastIndicatorY - targetY) < 0.25 && _lastSidebarOpen == open)
        {
            return;
        }

        var firstPosition = double.IsNaN(_lastIndicatorY);
        _lastIndicatorY = targetY;
        _lastSidebarOpen = open;
        ActiveIndicatorPill.Opacity = open ? 1.0 : 0.4;
        _indicatorSpring.AnimateTo(targetY, instant: instant || firstPosition);
    }
}
