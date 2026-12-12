using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class CommandPaletteEntry(string title, string shortcut, Action execute) : ObservableObject
{
    public string Title { get; } = title;
    public string Shortcut { get; } = shortcut;
    public Action Execute { get; } = execute;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Extensible registry allowing any shell module or future feature plugin to contribute
/// commands to the Ctrl+Shift+P Command Palette.
/// </summary>
public interface ICommandRegistry
{
    void Register(string title, string shortcut, Action execute);
    void RegisterRange(IEnumerable<CommandPaletteEntry> entries);
    void Clear();
}

public sealed partial class CommandPaletteViewModel : ViewModelBase, ICommandRegistry
{
    private readonly List<CommandPaletteEntry> _allCommands = [];
    private int _selectedIndex;

    public ObservableCollection<CommandPaletteEntry> FilteredCommands { get; } = [];

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _query = string.Empty;

    partial void OnQueryChanged(string value) => RefreshFiltered();

    public void Register(string title, string shortcut, Action execute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(execute);
        _allCommands.Add(new CommandPaletteEntry(title, shortcut ?? string.Empty, execute));
        RefreshFiltered();
    }

    public void RegisterRange(IEnumerable<CommandPaletteEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _allCommands.AddRange(entries);
        RefreshFiltered();
    }

    public void Clear()
    {
        _allCommands.Clear();
        FilteredCommands.Clear();
        _selectedIndex = 0;
    }

    [RelayCommand]
    public void Open()
    {
        Query = string.Empty;
        RefreshFiltered();
        IsOpen = true;
    }

    [RelayCommand]
    public void Close() => IsOpen = false;

    [RelayCommand]
    public void ExecuteEntry(CommandPaletteEntry? entry)
    {
        IsOpen = false;
        entry?.Execute();
    }

    [RelayCommand]
    public void ExecuteSelected()
    {
        if (FilteredCommands.Count > 0)
        {
            var idx = Math.Clamp(_selectedIndex, 0, FilteredCommands.Count - 1);
            ExecuteEntry(FilteredCommands[idx]);
        }
    }

    public void MoveSelection(int delta)
    {
        if (FilteredCommands.Count == 0)
        {
            return;
        }

        _selectedIndex = (_selectedIndex + delta + FilteredCommands.Count) % FilteredCommands.Count;
        UpdateSelectionHighlight();
    }

    private void RefreshFiltered()
    {
        FilteredCommands.Clear();
        var q = Query?.Trim() ?? string.Empty;
        foreach (var cmd in _allCommands)
        {
            if (string.IsNullOrEmpty(q) || cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(cmd);
            }
        }

        _selectedIndex = 0;
        UpdateSelectionHighlight();
    }

    private void UpdateSelectionHighlight()
    {
        for (var i = 0; i < FilteredCommands.Count; i++)
        {
            FilteredCommands[i].IsSelected = i == _selectedIndex;
        }
    }
}
