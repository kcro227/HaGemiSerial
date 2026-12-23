using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Routing;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class ChannelRuleItemViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public ChannelRuleItemViewModel(ChannelRouteRule rule, Action onChanged)
    {
        _onChanged = onChanged;
        Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id;
        _pattern = rule.Pattern ?? string.Empty;
        _isRegex = rule.MatchMode == ChannelRuleMatchMode.Regex;
        _caseSensitive = rule.CaseSensitive;
        _isEnabled = rule.IsEnabled;
        Validate();
    }

    public string Id { get; }

    [ObservableProperty] private string _pattern;
    [ObservableProperty] private bool _isRegex;
    [ObservableProperty] private bool _caseSensitive;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = string.Empty;

    partial void OnPatternChanged(string value) { Validate(); _onChanged(); }
    partial void OnIsRegexChanged(bool value) { Validate(); _onChanged(); }
    partial void OnCaseSensitiveChanged(bool value) { Validate(); _onChanged(); }
    partial void OnIsEnabledChanged(bool value) => _onChanged();

    private void Validate()
    {
        var ok = ChannelRuleRouter.ValidatePattern(
            Pattern,
            IsRegex ? ChannelRuleMatchMode.Regex : ChannelRuleMatchMode.PlainText,
            CaseSensitive,
            out var err);
        HasError = !ok;
        ErrorText = err ?? string.Empty;
    }

    public ChannelRouteRule ToModel() => new()
    {
        Id = Id,
        Pattern = Pattern ?? string.Empty,
        MatchMode = IsRegex ? ChannelRuleMatchMode.Regex : ChannelRuleMatchMode.PlainText,
        CaseSensitive = CaseSensitive,
        IsEnabled = IsEnabled,
    };
}

public sealed partial class ChannelPaneViewModel : ObservableObject
{
    private static readonly string[] Palette = ["#4DA3FF", "#F2CC60", "#56D364", "#A78BFA", "#FF7AB6"];
    private readonly Action _onConfigChanged;
    private readonly Action _onSettingsOnlyChanged;
    private readonly Action<ChannelPaneViewModel> _onRemovePane;
    private bool _syncingPrimary;

    public ChannelPaneViewModel(
        ChannelPaneConfig config,
        int zeroBasedRuleIndex,
        Action onConfigChanged,
        Action<ChannelPaneViewModel> onRemovePane,
        Action? onSettingsOnlyChanged = null)
    {
        _onConfigChanged = onConfigChanged;
        _onSettingsOnlyChanged = onSettingsOnlyChanged ?? onConfigChanged;
        _onRemovePane = onRemovePane;
        Id = string.IsNullOrWhiteSpace(config.Id) ? Guid.NewGuid().ToString("N") : config.Id;
        _title = config.Title ?? string.Empty;
        _fontSizeOverride = config.FontSize is >= 8.0 and <= 32.0 ? config.FontSize : null;
        UpdateIndex(zeroBasedRuleIndex);

        if (config.Rules is { Count: > 0 })
        {
            foreach (var r in config.Rules)
            {
                if (r is not null) Rules.Add(new ChannelRuleItemViewModel(r, HandleRuleChanged));
            }
        }

        if (Rules.Count == 0)
        {
            Rules.Add(new ChannelRuleItemViewModel(new ChannelRouteRule(), HandleRuleChanged));
        }

        SyncPrimaryFromFirstRule();
    }

    public string Id { get; }
    public ObservableCollection<ChannelRuleItemViewModel> Rules { get; } = [];

    [ObservableProperty] private int _paneNumber = 2;
    [ObservableProperty] private string _badgeText = "#2";
    [ObservableProperty] private string _accentHex = "#4DA3FF";
    [ObservableProperty] private IBrush _accentBrush = new SolidColorBrush(Color.Parse("#4DA3FF")).ToImmutable();
    [ObservableProperty] private string _title;
    [ObservableProperty] private string _primaryPattern = string.Empty;
    [ObservableProperty] private bool _primaryIsRegex;
    [ObservableProperty] private bool _primaryCaseSensitive;
    [ObservableProperty] private bool _hasPrimaryError;
    [ObservableProperty] private string _primaryErrorText = string.Empty;
    [ObservableProperty] private string _matchCountText = "0";
    [ObservableProperty] private bool _isAtBottom = true;
    [ObservableProperty] private int _enabledRuleCount;
    [ObservableProperty] private bool _hasMultipleRules;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFontSizeOverride))]
    private double? _fontSizeOverride;
    [ObservableProperty] private string _fontSizeText = "13";

    public bool HasFontSizeOverride => FontSizeOverride.HasValue;

    public event EventHandler? RequestJumpToBottom;
    public event EventHandler? FontSizeChanged;

    public double ResolveFontSize(double globalDefault) =>
        Math.Clamp(FontSizeOverride ?? globalDefault, 8.0, 32.0);

    public void UpdateFontSizeBadge(double globalDefault) =>
        FontSizeText = $"{ResolveFontSize(globalDefault):F0}";

    partial void OnFontSizeOverrideChanged(double? value)
    {
        if (value.HasValue)
        {
            FontSizeText = $"{Math.Clamp(value.Value, 8.0, 32.0):F0}";
        }

        FontSizeChanged?.Invoke(this, EventArgs.Empty);
        _onSettingsOnlyChanged();
    }

    public double AdjustFontSize(double step, double globalDefault)
    {
        var current = ResolveFontSize(globalDefault);
        var next = Math.Clamp(Math.Round(current + step), 8.0, 32.0);
        if (Math.Abs(next - current) > 0.1)
        {
            FontSizeOverride = next;
        }

        return next;
    }

    public void ResetFontSize(double globalDefault)
    {
        FontSizeOverride = null;
        UpdateFontSizeBadge(globalDefault);
    }

    public void UpdateIndex(int zeroBasedRuleIndex)
    {
        PaneNumber = zeroBasedRuleIndex + 2;
        BadgeText = $"#{PaneNumber}";
        AccentHex = Palette[zeroBasedRuleIndex % Palette.Length];
        AccentBrush = new SolidColorBrush(Color.Parse(AccentHex)).ToImmutable();
    }

    private void HandleRuleChanged()
    {
        SyncPrimaryFromFirstRule();
        _onConfigChanged();
    }

    private void SyncPrimaryFromFirstRule()
    {
        EnabledRuleCount = Rules.Count(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern));
        HasMultipleRules = Rules.Count > 1;
        if (Rules.Count == 0) return;

        var first = Rules[0];
        _syncingPrimary = true;
        try
        {
            PrimaryPattern = first.Pattern;
            PrimaryIsRegex = first.IsRegex;
            PrimaryCaseSensitive = first.CaseSensitive;
            HasPrimaryError = first.HasError;
            PrimaryErrorText = first.ErrorText;
        }
        finally
        {
            _syncingPrimary = false;
        }
    }

    partial void OnTitleChanged(string value) => _onConfigChanged();

    partial void OnPrimaryPatternChanged(string value)
    {
        if (_syncingPrimary || Rules.Count == 0) return;
        Rules[0].Pattern = value ?? string.Empty;
        if (!string.IsNullOrEmpty(value) && !Rules[0].IsEnabled) Rules[0].IsEnabled = true;
    }

    partial void OnPrimaryIsRegexChanged(bool value)
    {
        if (_syncingPrimary || Rules.Count == 0) return;
        Rules[0].IsRegex = value;
    }

    partial void OnPrimaryCaseSensitiveChanged(bool value)
    {
        if (_syncingPrimary || Rules.Count == 0) return;
        Rules[0].CaseSensitive = value;
    }

    [RelayCommand]
    public void TogglePrimaryRegex() => PrimaryIsRegex = !PrimaryIsRegex;

    [RelayCommand]
    public void TogglePrimaryCaseSensitive() => PrimaryCaseSensitive = !PrimaryCaseSensitive;

    [RelayCommand]
    public void AddRule()
    {
        Rules.Add(new ChannelRuleItemViewModel(new ChannelRouteRule(), HandleRuleChanged));
        SyncPrimaryFromFirstRule();
        _onConfigChanged();
    }

    [RelayCommand]
    public void RemoveRule(ChannelRuleItemViewModel? rule)
    {
        if (rule is null) return;
        if (Rules.Count <= 1)
        {
            rule.Pattern = string.Empty;
            return;
        }

        Rules.Remove(rule);
        SyncPrimaryFromFirstRule();
        _onConfigChanged();
    }

    [RelayCommand]
    public void JumpToBottom() => RequestJumpToBottom?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void RemovePane() => _onRemovePane(this);

    public ChannelPaneConfig ToModel() => new()
    {
        Id = Id,
        Title = Title ?? string.Empty,
        FontSize = FontSizeOverride,
        Rules = Rules.Select(r => r.ToModel()).ToList(),
    };
}

public sealed partial class SessionDocumentViewModel
{
    public const int MaxChannelRulePanes = 5; // #2..#6 (plus #1 catch-all => up to 6 panes total)

    private bool _suppressChannelSync;

    public ChannelRuleRouter ChannelRouter { get; } = new();
    public ObservableCollection<ChannelPaneViewModel> ChannelPanes { get; } = [];

    public event EventHandler? ChannelLayoutChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSplitChannels))]
    private bool _isSplitChannelsEnabled;

    [ObservableProperty]
    private bool _isSplitChannelsVertical;

    [ObservableProperty]
    private string _primaryChannelMatchCountText = "0";

    [ObservableProperty]
    private string _primaryChannelFontSizeText = "13";

    public ChannelPaneViewModel? FocusedChannelPane { get; set; }

    public void UpdatePrimaryChannelFontSizeBadge(double globalDefault) =>
        PrimaryChannelFontSizeText = $"{ResolveTerminalFontSize(globalDefault):F0}";

    public bool ShowSplitChannels => IsSplitChannelsEnabled && !IsTerminalMode && HasTerminal;
    public bool CanAddChannelPane => ChannelPanes.Count < MaxChannelRulePanes;

    partial void OnIsSplitChannelsEnabledChanged(bool value)
    {
        if (_suppressChannelSync) return;
        if (value && ChannelPanes.Count == 0)
        {
            ChannelPanes.Add(CreateChannelPaneViewModel(new ChannelPaneConfig(), 0));
            OnPropertyChanged(nameof(CanAddChannelPane));
        }

        if (!value)
        {
            FocusedChannelPane = null;
        }

        SyncChannelRouter(layoutChanged: true);
    }

    partial void OnIsSplitChannelsVerticalChanged(bool value)
    {
        if (_suppressChannelSync) return;
        ChannelLayoutChanged?.Invoke(this, EventArgs.Empty);
        SettingsModified?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ToggleSplitChannels()
    {
        if (IsDraft || IsTerminalMode) return;
        IsSplitChannelsEnabled = !IsSplitChannelsEnabled;
    }

    [RelayCommand]
    public void DisableSplitChannels() => IsSplitChannelsEnabled = false;

    [RelayCommand]
    public void ToggleSplitChannelsOrientation() => IsSplitChannelsVertical = !IsSplitChannelsVertical;

    [RelayCommand]
    public void AddChannelPane()
    {
        if (ChannelPanes.Count >= MaxChannelRulePanes) return;
        var pane = CreateChannelPaneViewModel(new ChannelPaneConfig(), ChannelPanes.Count);
        ChannelPanes.Add(pane);
        OnPropertyChanged(nameof(CanAddChannelPane));
        if (!IsSplitChannelsEnabled)
        {
            _suppressChannelSync = true;
            try { IsSplitChannelsEnabled = true; }
            finally { _suppressChannelSync = false; }
            OnPropertyChanged(nameof(ShowSplitChannels));
        }

        SyncChannelRouter(layoutChanged: true);
    }

    [RelayCommand]
    public void RemoveChannelPane(ChannelPaneViewModel? pane)
    {
        if (pane is null) return;
        if (ReferenceEquals(FocusedChannelPane, pane))
        {
            FocusedChannelPane = null;
        }
        ChannelPanes.Remove(pane);
        for (var i = 0; i < ChannelPanes.Count; i++)
        {
            ChannelPanes[i].UpdateIndex(i);
        }

        OnPropertyChanged(nameof(CanAddChannelPane));
        if (ChannelPanes.Count == 0)
        {
            _suppressChannelSync = true;
            try { IsSplitChannelsEnabled = false; }
            finally { _suppressChannelSync = false; }
            OnPropertyChanged(nameof(ShowSplitChannels));
        }

        SyncChannelRouter(layoutChanged: true);
    }

    public SessionSplitChannelsConfig BuildSplitChannelsConfig() => new()
    {
        IsEnabled = IsSplitChannelsEnabled,
        IsVertical = IsSplitChannelsVertical,
        Panes = ChannelPanes.Select(p => p.ToModel()).ToList(),
    };

    public void ApplySplitChannelsConfig(SessionSplitChannelsConfig? config)
    {
        _suppressChannelSync = true;
        try
        {
            FocusedChannelPane = null;
            ChannelPanes.Clear();
            if (config is null)
            {
                IsSplitChannelsEnabled = false;
                IsSplitChannelsVertical = false;
                ChannelRouter.UpdatePanes([]);
                return;
            }

            IsSplitChannelsVertical = config.IsVertical;
            if (config.Panes is { Count: > 0 })
            {
                var limit = Math.Min(config.Panes.Count, MaxChannelRulePanes);
                for (var i = 0; i < limit; i++)
                {
                    if (config.Panes[i] is { } p)
                    {
                        ChannelPanes.Add(CreateChannelPaneViewModel(p, ChannelPanes.Count));
                    }
                }
            }

            if (config.IsEnabled && ChannelPanes.Count == 0)
            {
                ChannelPanes.Add(CreateChannelPaneViewModel(new ChannelPaneConfig(), 0));
            }

            IsSplitChannelsEnabled = config.IsEnabled;
            OnPropertyChanged(nameof(CanAddChannelPane));
            OnPropertyChanged(nameof(ShowSplitChannels));
            ChannelRouter.UpdatePanes(ChannelPanes.Select(p => p.ToModel()).ToList());
        }
        finally
        {
            _suppressChannelSync = false;
        }

        ChannelLayoutChanged?.Invoke(this, EventArgs.Empty);
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    private ChannelPaneViewModel CreateChannelPaneViewModel(ChannelPaneConfig config, int zeroBasedRuleIndex) =>
        new(config, zeroBasedRuleIndex,
            () => SyncChannelRouter(layoutChanged: false),
            pane => RemoveChannelPane(pane),
            () => SettingsModified?.Invoke(this, EventArgs.Empty));

    private void SyncChannelRouter(bool layoutChanged)
    {
        ChannelRouter.UpdatePanes(ChannelPanes.Select(p => p.ToModel()).ToList());
        if (layoutChanged)
        {
            ChannelLayoutChanged?.Invoke(this, EventArgs.Empty);
        }

        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
        SettingsModified?.Invoke(this, EventArgs.Empty);
    }
}
