using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views;

public partial class EditorGroupView
{
    private readonly List<ChannelRulePaneView> _channelPaneViews = [];
    private readonly List<GridSplitter> _channelSplitters = [];

    private void OnVmChannelLayoutChanged(object? sender, EventArgs e) => RebuildChannelSplitLayout();

    private void RebuildChannelSplitLayout()
    {
        ClearExtraChannelPanes();
        SplitChannelsHost.RowDefinitions.Clear();
        SplitChannelsHost.ColumnDefinitions.Clear();

        if (_activeSession is not { ShowSplitChannels: true } session || session.ChannelPanes.Count == 0)
        {
            // Single-pane normal mode: #1 terminal fills 100%, no channel router attached.
            TerminalControl.SetChannelRouteFilter(null, -1);
            Grid.SetRow(PrimaryChannelPane, 0);
            Grid.SetColumn(PrimaryChannelPane, 0);
            UpdateFloatingTabBarLayout();
            return;
        }

        var vertical = session.IsSplitChannelsVertical;
        var totalPanes = 1 + session.ChannelPanes.Count;
        for (var i = 0; i < totalPanes; i++)
        {
            if (i > 0)
            {
                if (vertical)
                    SplitChannelsHost.RowDefinitions.Add(new RowDefinition(4, GridUnitType.Pixel));
                else
                    SplitChannelsHost.ColumnDefinitions.Add(new ColumnDefinition(4, GridUnitType.Pixel));
            }

            if (vertical)
                SplitChannelsHost.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star) { MinHeight = 60 });
            else
                SplitChannelsHost.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 100 });
        }

        // Pane #1 (catch-all / unmatched rows)
        Grid.SetRow(PrimaryChannelPane, 0);
        Grid.SetColumn(PrimaryChannelPane, 0);
        TerminalControl.SetChannelRouteFilter(session.ChannelRouter, 0);

        for (var i = 0; i < session.ChannelPanes.Count; i++)
        {
            var gridIndex = (i + 1) * 2;
            var splitterIndex = gridIndex - 1;

            var splitter = new GridSplitter
            {
                Background = Application.Current?.TryFindResource("Brush.BorderSubtle", out var br) == true && br is IBrush b
                    ? b
                    : Brushes.Transparent,
                ResizeDirection = vertical ? GridResizeDirection.Rows : GridResizeDirection.Columns,
                Cursor = new Cursor(vertical ? StandardCursorType.SizeNorthSouth : StandardCursorType.SizeWestEast),
                HorizontalAlignment = vertical ? Avalonia.Layout.HorizontalAlignment.Stretch : Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = vertical ? Avalonia.Layout.VerticalAlignment.Center : Avalonia.Layout.VerticalAlignment.Stretch,
                Width = vertical ? double.NaN : 4,
                Height = vertical ? 4 : double.NaN,
            };
            Grid.SetRow(splitter, vertical ? splitterIndex : 0);
            Grid.SetColumn(splitter, vertical ? 0 : splitterIndex);
            SplitChannelsHost.Children.Add(splitter);
            _channelSplitters.Add(splitter);

            var paneView = new ChannelRulePaneView();
            var channelVm = session.ChannelPanes[i];
            paneView.Bind(session, channelVm, i + 1);
            paneView.PaneTerminal.SelectionDraggingChanged += OnTerminalSelectionDraggingChanged;
            channelVm.PropertyChanged += OnChannelPanePropertyChanged;
            Grid.SetRow(paneView, vertical ? gridIndex : 0);
            Grid.SetColumn(paneView, vertical ? 0 : gridIndex);
            SplitChannelsHost.Children.Add(paneView);
            _channelPaneViews.Add(paneView);
        }

        SyncExtraChannelFlags();
        ApplyExtraChannelTheme();
        RefreshExtraChannelPanes();
        UpdateFloatingTabBarLayout();
    }

    private void OnChannelPanePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChannelPaneViewModel.IsAtBottom))
        {
            UpdateFloatingTabBarLayout();
        }
    }

    private void ClearExtraChannelPanes()
    {
        for (var i = 0; i < _channelPaneViews.Count; i++)
        {
            var view = _channelPaneViews[i];
            if (view.DataContext is ChannelPaneViewModel channelVm)
            {
                channelVm.PropertyChanged -= OnChannelPanePropertyChanged;
            }
            view.PaneTerminal.SelectionDraggingChanged -= OnTerminalSelectionDraggingChanged;
            view.Unbind();
            SplitChannelsHost.Children.Remove(view);
        }
        _channelPaneViews.Clear();

        for (var i = 0; i < _channelSplitters.Count; i++)
        {
            SplitChannelsHost.Children.Remove(_channelSplitters[i]);
        }
        _channelSplitters.Clear();
    }

    private void ApplyExtraChannelTheme()
    {
        if (_channelSplitters.Count > 0
            && Application.Current?.TryFindResource("Brush.BorderSubtle", out var br) == true
            && br is IBrush splitterBrush)
        {
            for (var i = 0; i < _channelSplitters.Count; i++)
            {
                _channelSplitters[i].Background = splitterBrush;
            }
        }

        if (_channelPaneViews.Count == 0) return;
        var mainVm = MainVm;
        for (var i = 0; i < _channelPaneViews.Count; i++)
        {
            _channelPaneViews[i].ApplyCurrentStyle(mainVm);
        }
    }

    private void SyncExtraChannelFlags()
    {
        if (_activeSession is null || _channelPaneViews.Count == 0) return;
        for (var i = 0; i < _channelPaneViews.Count; i++)
        {
            var term = _channelPaneViews[i].PaneTerminal;
            term.IsHexMode = _activeSession.IsHexDisplay;
            term.ShowTimestamp = _activeSession.ShowTimestamp;
            term.IsLineMode = _activeSession.IsLineMode;
            term.IsInteractiveTerminalMode = false;
            term.IsPaused = _activeSession.IsPaused;
        }
    }

    private void RefreshExtraChannelPanes()
    {
        for (var i = 0; i < _channelPaneViews.Count; i++)
        {
            _channelPaneViews[i].PaneTerminal.RefreshFromBuffer();
        }
    }
}
