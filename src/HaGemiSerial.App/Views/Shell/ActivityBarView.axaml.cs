using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Shell;

public partial class ActivityBarView : UserControl
{
    private MainWindowViewModel? _vm;
    private double _lastIndicatorY = double.NaN;
    private bool? _lastSidebarOpen;

    public ActivityBarView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LayoutUpdated += OnActivityBarLayoutUpdated;
        if (_vm is null && DataContext is MainWindowViewModel vm)
        {
            _vm = vm;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }

        Dispatcher.UIThread.Post(UpdateIndicatorPosition, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated -= OnActivityBarLayoutUpdated;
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
            Dispatcher.UIThread.Post(UpdateIndicatorPosition, DispatcherPriority.Loaded);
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
            or nameof(MainWindowViewModel.IsPluginsTab)
            or nameof(MainWindowViewModel.IsQuickCommandsTab)
            or nameof(MainWindowViewModel.IsSettingsTab)
            or nameof(MainWindowViewModel.IsAboutTab))
        {
            Dispatcher.UIThread.Post(UpdateIndicatorPosition, DispatcherPriority.Render);
        }
    }

    private void OnActivityBarLayoutUpdated(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            UpdateIndicatorPosition();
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

    private void UpdateIndicatorPosition()
    {
        var activeBtn = ResolveActiveButton();
        if (activeBtn is null || activeBtn.Bounds.Height <= 0)
        {
            ActiveIndicatorPill.Opacity = 0;
            return;
        }

        var center = activeBtn.TranslatePoint(new Point(0, activeBtn.Bounds.Height / 2.0), ActivityBarRoot);
        if (center is null)
        {
            return;
        }

        var targetY = Math.Max(4.0, center.Value.Y - ActiveIndicatorPill.Height / 2.0);
        var open = _vm?.ShowSidebar == true;
        if (!double.IsNaN(_lastIndicatorY) && Math.Abs(_lastIndicatorY - targetY) < 0.25 && _lastSidebarOpen == open)
        {
            return;
        }

        _lastIndicatorY = targetY;
        _lastSidebarOpen = open;
        var scaleY = open ? 1.0 : 0.45;
        ActiveIndicatorPill.RenderTransform = TransformOperations.Parse(
            string.Create(CultureInfo.InvariantCulture, $"scaleY({scaleY:0.##}) translateY({targetY:0.##}px)"));
        ActiveIndicatorPill.Opacity = open ? 1.0 : 0.4;
    }
}
