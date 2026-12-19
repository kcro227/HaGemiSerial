using Avalonia.Input;
using HaGemiSerial.App.ViewModels;

namespace HaGemiSerial.App.Views.Interactions;

/// <summary>
/// Centralizes global VS Code / FeiyuSerial keyboard shortcut routing for <see cref="MainWindow"/>.
/// </summary>
internal static class GlobalShortcutRouter
{
    public static bool HandleWindowKeyDown(
        MainWindowViewModel vm,
        KeyEventArgs e,
        Action focusPaletteInput,
        Action saveActiveRx)
    {
        if (e.Key == Key.F11)
        {
            vm.ToggleFocusModeCommand.Execute(null);
            return true;
        }

        if (e.Key == Key.Escape)
        {
            if (vm.IsCommandPaletteOpen)
            {
                vm.CloseCommandPaletteCommand.Execute(null);
                return true;
            }

            if (vm.ActiveSession is { IsHistoryPopoverOpen: true } histSession)
            {
                histSession.IsHistoryPopoverOpen = false;
                return true;
            }

            if (vm.ActiveSession is { IsFindBarOpen: true } findSession)
            {
                findSession.CloseFindBarCommand.Execute(null);
                return true;
            }

            if (vm.IsFocusMode)
            {
                vm.ToggleFocusModeCommand.Execute(null);
                return true;
            }
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key == Key.P)
            {
                if (vm.IsCommandPaletteOpen)
                {
                    vm.CloseCommandPaletteCommand.Execute(null);
                }
                else
                {
                    vm.OpenCommandPaletteCommand.Execute(null);
                    focusPaletteInput();
                }

                return true;
            }

            if (vm.IsCommandPaletteOpen)
            {
                return false;
            }

            var noExtraMods = (e.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) == 0;

            if (noExtraMods && e.Key is Key.D0 or Key.NumPad0)
            {
                vm.ResetTerminalFontSize();
                return true;
            }

            if (noExtraMods && e.Key >= Key.D1 && e.Key <= Key.D9)
            {
                return vm.SelectTabByIndex(e.Key - Key.D1);
            }

            if (e.Key == Key.Tab)
            {
                vm.CycleActiveTab(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : +1);
                return true;
            }

            if (noExtraMods && e.Key == Key.PageUp)
            {
                vm.CycleActiveTab(-1);
                return true;
            }

            if (noExtraMods && e.Key == Key.PageDown)
            {
                vm.CycleActiveTab(+1);
                return true;
            }

            if (noExtraMods)
            {
                switch (e.Key)
                {
                    case Key.B:
                        vm.ToggleSidebarCommand.Execute(null);
                        return true;
                    case Key.F:
                        vm.ActiveSession?.OpenFindBarCommand.Execute(null);
                        return true;
                    case Key.J:
                        if (!vm.IsFocusMode && vm.ActiveSession is { IsDraft: false, IsTerminalMode: false } activeTxSession)
                        {
                            activeTxSession.ToggleTxHiddenCommand.Execute(null);
                            return true;
                        }
                        break;
                    case Key.M:
                        vm.ActiveSession?.InsertBookmarkCommand.Execute(null);
                        return true;
                    case Key.N:
                        vm.AddNewSessionCommand.Execute(null);
                        return true;
                    case Key.S:
                        saveActiveRx();
                        return true;
                    case Key.W:
                        var focusedGroup = vm.EditorGroups.FirstOrDefault(g => g.IsFocusedGroup);
                        if (focusedGroup?.ActiveTab is { } activeTab)
                        {
                            focusedGroup.CloseTabCommand.Execute(activeTab);
                        }
                        else
                        {
                            vm.ActiveSession?.CloseSessionCommand.Execute(null);
                        }
                        return true;
                }
            }
        }

        if (!vm.IsCommandPaletteOpen && e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.O)
        {
            vm.SidebarToggleConnectionCommand.Execute(null);
            return true;
        }

        return false;
    }

    public static bool HandlePaletteInputKeyDown(MainWindowViewModel vm, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                vm.CommandPalette.CloseCommand.Execute(null);
                return true;
            case Key.Down:
                vm.CommandPalette.MoveSelection(+1);
                return true;
            case Key.Up:
                vm.CommandPalette.MoveSelection(-1);
                return true;
            case Key.Enter:
                vm.CommandPalette.ExecuteSelectedCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }
}
