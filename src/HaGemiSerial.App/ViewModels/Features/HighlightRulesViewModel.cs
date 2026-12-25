using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Highlighting;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns keyword highlight & filter rule groups, inline rule editor state, JSON import/export,
/// and synchronization with <see cref="HighlightEngine"/>.
/// </summary>
public sealed partial class HighlightRulesViewModel : ViewModelBase
{
    private readonly HighlightEngine _highlightEngine;
    private readonly IToastService _toastService;
    private readonly Action _notifyVisualRefresh;
    private readonly Action _saveSettings;
    private bool _suppressSync;
    private HighlightRuleItemViewModel? _editingRuleItem;

    public static string[] PresetColors { get; } =
        ["#F14C4C", "#FF8C42", "#FFD166", "#7AD17A", "#38D1C0", "#4DA3FF", "#A78BFA", "#FF7AB6", "#C9D1D9"];
    public static string[] RuleKindOptions { get; } = ["高亮", "过滤（只看匹配行）"];
    public static string[] WholeLineOptions { get; } = ["不整行", "整行底色", "整行字体"];

    public HighlightRulesViewModel(
        HighlightEngine highlightEngine,
        IToastService toastService,
        Action notifyVisualRefresh,
        Action saveSettings)
    {
        _highlightEngine = highlightEngine;
        _toastService = toastService;
        _notifyVisualRefresh = notifyVisualRefresh;
        _saveSettings = saveSettings;
        _editingRuleColorBrush = new SolidColorBrush(Color.Parse("#F14C4C"));
    }

    public ObservableCollection<HighlightRuleGroupViewModel> RuleGroups { get; } = [];
    public ObservableCollection<HighlightRuleItemViewModel> FlatRules { get; } = [];

    [ObservableProperty] private bool _rulesEnabled = true;
    [ObservableProperty] private bool _isRuleEditorOpen;
    [ObservableProperty] private HighlightRuleGroupViewModel? _editingRuleTargetGroup;
    [ObservableProperty] private string _editingRulePattern = string.Empty;
    [ObservableProperty] private int _editingRuleKindIndex;
    [ObservableProperty] private string _editingRuleColorHex = "#F14C4C";
    [ObservableProperty] private int _editingRuleWholeLineIndex;
    [ObservableProperty] private bool _editingRuleIsRegex;
    [ObservableProperty] private bool _editingRuleCaseSensitive;
    [ObservableProperty] private string _jsonBuffer = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private IBrush _editingRuleColorBrush;

    public bool IsEditingRuleHighlight => EditingRuleKindIndex == 0;
    public bool HasRuleGroups => RuleGroups.Count > 0;
    public bool HasNoRuleGroups => RuleGroups.Count == 0;

    partial void OnRulesEnabledChanged(bool value)
    {
        if (_suppressSync) return;
        ApplyToEngine();
        _saveSettings();
    }

    partial void OnEditingRuleKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsEditingRuleHighlight));
        if (value != 0)
        {
            EditingRuleWholeLineIndex = 0;
        }
    }

    partial void OnEditingRuleColorHexChanged(string value)
    {
        EditingRuleColorBrush = new SolidColorBrush(ThemeService.TryParseColor(value, Color.Parse("#F14C4C")));
    }

    public void LoadFrom(AppSettings settings)
    {
        _suppressSync = true;
        try
        {
            foreach (var existing in RuleGroups)
            {
                existing.PropertyChanged -= OnRuleGroupPropertyChanged;
            }
            RuleGroups.Clear();
            EditingRuleTargetGroup = null;
            _editingRuleItem = null;
            IsRuleEditorOpen = false;
            RulesEnabled = settings.HighlightRulesEnabled;

            if (settings.HighlightRuleGroups is { Count: > 0 })
            {
                foreach (var grp in settings.HighlightRuleGroups)
                {
                    AddGroupWithHook(new HighlightRuleGroupViewModel(grp));
                }
            }
            else if (settings.HighlightRules is { Count: > 0 })
            {
                // Migrate legacy flat rules into groups seamlessly
                foreach (var grp in settings.HighlightRules.GroupBy(r => string.IsNullOrWhiteSpace(r.GroupName) ? "默认" : r.GroupName))
                {
                    AddGroupWithHook(new HighlightRuleGroupViewModel(new HighlightRuleGroup
                    {
                        Name = grp.Key,
                        IsEnabled = true,
                        IsCollapsed = false,
                        Rules = [.. grp],
                    }));
                }
            }

            OnPropertyChanged(nameof(HasRuleGroups));
            OnPropertyChanged(nameof(HasNoRuleGroups));
            SyncFlatRules();
        }
        finally
        {
            _suppressSync = false;
        }

        _highlightEngine.UpdateGroups(RuleGroups.Select(g => g.ToModel()), RulesEnabled);
    }

    public List<HighlightRuleGroup> ExportGroupModels() => [.. RuleGroups.Select(g => g.ToModel())];
    public List<HighlightRule> ExportFlatModels() => [.. FlatRules.Select(r => r.ToModel())];

    public void ApplyToEngine()
    {
        _highlightEngine.UpdateGroups(RuleGroups.Select(g => g.ToModel()), RulesEnabled);
        _notifyVisualRefresh();
    }

    private void AddGroupWithHook(HighlightRuleGroupViewModel groupVm)
    {
        groupVm.PropertyChanged += OnRuleGroupPropertyChanged;
        RuleGroups.Add(groupVm);
        OnPropertyChanged(nameof(HasRuleGroups));
        OnPropertyChanged(nameof(HasNoRuleGroups));
    }

    private void OnRuleGroupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_suppressSync && e.PropertyName is nameof(HighlightRuleGroupViewModel.IsEnabled)
            or nameof(HighlightRuleGroupViewModel.IsCollapsed)
            or nameof(HighlightRuleGroupViewModel.Name))
        {
            ApplyToEngine();
            _saveSettings();
        }
    }

    private void SyncFlatRules()
    {
        FlatRules.Clear();
        var priority = 10_000;
        foreach (var grp in RuleGroups)
        {
            foreach (var r in grp.Rules)
            {
                r.GroupName = grp.Name;
                r.Priority = priority--;
                FlatRules.Add(r);
            }
        }
    }

    private void RecomputePriorities()
    {
        var p = FlatRules.Count * 10;
        foreach (var r in FlatRules)
        {
            r.Priority = p;
            p -= 10;
        }
    }

    [RelayCommand]
    public void AddHighlightGroup()
    {
        var n = RuleGroups.Count + 1;
        var grp = new HighlightRuleGroupViewModel(new HighlightRuleGroup
        {
            Name = $"分组 {n}",
            IsEnabled = true,
            IsCollapsed = false,
        });
        AddGroupWithHook(grp);
        _saveSettings();
    }

    [RelayCommand]
    public static void ToggleHighlightGroupCollapsed(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        group.IsCollapsed = !group.IsCollapsed;
    }

    [RelayCommand]
    public void BeginRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        foreach (var g in RuleGroups) g.IsRenaming = false;
        group.RenameDraft = group.Name;
        group.IsRenaming = true;
    }

    [RelayCommand]
    public void CommitRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        var next = group.RenameDraft.Trim();
        _suppressSync = true;
        try
        {
            if (!string.IsNullOrEmpty(next))
            {
                group.Name = next;
            }
            group.IsRenaming = false;
            SyncFlatRules();
        }
        finally
        {
            _suppressSync = false;
        }
        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public static void CancelRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        group.IsRenaming = false;
    }

    [RelayCommand]
    public void DeleteHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null || !RuleGroups.Remove(group)) return;
        group.PropertyChanged -= OnRuleGroupPropertyChanged;
        if (EditingRuleTargetGroup == group)
        {
            IsRuleEditorOpen = false;
            _editingRuleItem = null;
        }
        OnPropertyChanged(nameof(HasRuleGroups));
        OnPropertyChanged(nameof(HasNoRuleGroups));
        SyncFlatRules();
        ApplyToEngine();
        _saveSettings();
        _toastService.Show($"已删除分组「{group.Name}」");
    }

    [RelayCommand]
    public void OpenNewRuleEditor(HighlightRuleGroupViewModel? group)
    {
        if (RuleGroups.Count == 0)
        {
            AddHighlightGroup();
        }
        var target = group ?? RuleGroups.First();
        target.IsCollapsed = false;
        _editingRuleItem = null;
        EditingRuleTargetGroup = target;
        EditingRulePattern = string.Empty;
        EditingRuleKindIndex = 0;
        EditingRuleColorHex = "#F14C4C";
        EditingRuleWholeLineIndex = 0;
        EditingRuleIsRegex = false;
        EditingRuleCaseSensitive = false;
        IsRuleEditorOpen = true;
    }

    [RelayCommand]
    public void OpenEditRuleEditor(HighlightRuleItemViewModel? rule)
    {
        if (rule is null) return;
        var owner = RuleGroups.FirstOrDefault(g => g.Rules.Contains(rule)) ?? RuleGroups.FirstOrDefault();
        _editingRuleItem = rule;
        EditingRuleTargetGroup = owner;
        EditingRulePattern = rule.Pattern;
        EditingRuleKindIndex = rule.Kind == HighlightRuleKind.Filter ? 1 : 0;
        EditingRuleColorHex = string.IsNullOrWhiteSpace(rule.ForegroundHex) ? "#F14C4C" : rule.ForegroundHex;
        EditingRuleWholeLineIndex = rule.Scope switch
        {
            HighlightScope.WholeLine => 1,
            HighlightScope.WholeLineText => 2,
            _ => 0,
        };
        EditingRuleIsRegex = rule.MatchMode == HighlightMatchMode.Regex;
        EditingRuleCaseSensitive = rule.CaseSensitive;
        IsRuleEditorOpen = true;
    }

    [RelayCommand]
    public void SelectPresetRuleColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            EditingRuleColorHex = hex;
        }
    }

    [RelayCommand]
    public void SaveRuleEditor()
    {
        if (string.IsNullOrEmpty(EditingRulePattern))
        {
            _toastService.Show("请输入关键词或正则表达式");
            return;
        }

        var targetGroup = EditingRuleTargetGroup ?? RuleGroups.FirstOrDefault();
        if (targetGroup is null)
        {
            AddHighlightGroup();
            targetGroup = RuleGroups[0];
        }

        var kind = EditingRuleKindIndex == 1 ? HighlightRuleKind.Filter : HighlightRuleKind.Highlight;
        var scope = kind == HighlightRuleKind.Filter
            ? HighlightScope.MatchedText
            : EditingRuleWholeLineIndex switch
            {
                1 => HighlightScope.WholeLine,
                2 => HighlightScope.WholeLineText,
                _ => HighlightScope.MatchedText,
            };
        var color = string.IsNullOrWhiteSpace(EditingRuleColorHex) ? "#F14C4C" : EditingRuleColorHex.Trim();
        var model = new HighlightRule
        {
            Id = _editingRuleItem?.Id ?? Guid.NewGuid().ToString("N"),
            Name = EditingRulePattern,
            GroupName = targetGroup.Name,
            Pattern = EditingRulePattern,
            Kind = kind,
            MatchMode = EditingRuleIsRegex ? HighlightMatchMode.Regex : HighlightMatchMode.PlainText,
            CaseSensitive = EditingRuleCaseSensitive,
            Scope = scope,
            ForegroundHex = color,
            BackgroundHex = string.Empty,
            IsBold = false,
            IsEnabled = _editingRuleItem?.IsEnabled ?? true,
        };

        if (_editingRuleItem is not null)
        {
            foreach (var g in RuleGroups)
            {
                var idx = g.Rules.IndexOf(_editingRuleItem);
                if (idx >= 0)
                {
                    if (g == targetGroup)
                    {
                        g.Rules[idx] = new HighlightRuleItemViewModel(model);
                    }
                    else
                    {
                        g.Rules.RemoveAt(idx);
                        targetGroup.Rules.Add(new HighlightRuleItemViewModel(model));
                    }
                    break;
                }
            }
        }
        else
        {
            targetGroup.Rules.Add(new HighlightRuleItemViewModel(model));
        }

        _editingRuleItem = null;
        IsRuleEditorOpen = false;
        SyncFlatRules();
        ApplyToEngine();
        _saveSettings();
        _toastService.Show("规则已保存");
    }

    [RelayCommand]
    public void CancelRuleEditor()
    {
        _editingRuleItem = null;
        IsRuleEditorOpen = false;
    }

    [RelayCommand]
    public void ToggleSingleRuleEnabled(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        item.IsEnabled = !item.IsEnabled;
        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public void AddHighlightRule()
    {
        if (RuleGroups.Count == 0)
        {
            AddHighlightGroup();
        }
        var target = RuleGroups[0];
        var ruleVm = new HighlightRuleItemViewModel(new HighlightRule
        {
            Name = "TEMP=",
            GroupName = target.Name,
            Pattern = "TEMP=",
            Kind = HighlightRuleKind.Highlight,
            MatchMode = HighlightMatchMode.PlainText,
            Scope = HighlightScope.MatchedText,
            ForegroundHex = "#4DA3FF",
            BackgroundHex = string.Empty,
            IsBold = false,
            IsEnabled = true,
        });
        target.Rules.Insert(0, ruleVm);
        SyncFlatRules();
        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public void DeleteHighlightRule(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        foreach (var g in RuleGroups)
        {
            if (g.Rules.Remove(item))
            {
                break;
            }
        }
        SyncFlatRules();
        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public void MoveHighlightRuleUp(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        foreach (var g in RuleGroups)
        {
            var gIdx = g.Rules.IndexOf(item);
            if (gIdx > 0)
            {
                g.Rules.Move(gIdx, gIdx - 1);
                SyncFlatRules();
                RecomputePriorities();
                ApplyToEngine();
                _saveSettings();
                return;
            }
        }
    }

    [RelayCommand]
    public void MoveHighlightRuleDown(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        foreach (var g in RuleGroups)
        {
            var gIdx = g.Rules.IndexOf(item);
            if (gIdx >= 0 && gIdx < g.Rules.Count - 1)
            {
                g.Rules.Move(gIdx, gIdx + 1);
                SyncFlatRules();
                RecomputePriorities();
                ApplyToEngine();
                _saveSettings();
                return;
            }
        }
    }

    [RelayCommand]
    public void ApplyHighlightRules()
    {
        ApplyToEngine();
        _saveSettings();
        StatusMessage = LocalizationService.IsChinese
            ? $"已热更新 {_highlightEngine.ActiveRuleCount} 条生效规则"
            : $"Applied {_highlightEngine.ActiveRuleCount} active rules";
    }

    [RelayCommand]
    public void ExportHighlightRulesJson()
    {
        JsonBuffer = AppConfigStore.ExportHighlightRules(FlatRules.Select(r => r.ToModel()));
        StatusMessage = LocalizationService.IsChinese ? "已导出至下方 JSON 文本框" : "Exported to JSON box below";
    }

    [RelayCommand]
    public void ImportHighlightRulesJson()
    {
        if (string.IsNullOrWhiteSpace(JsonBuffer))
        {
            return;
        }

        try
        {
            var imported = AppConfigStore.ImportHighlightRules(JsonBuffer);
            if (imported.Count == 0)
            {
                StatusMessage = LocalizationService.IsChinese ? "未解析到有效规则" : "No valid rules found";
                return;
            }

            RuleGroups.Clear();
            EditingRuleTargetGroup = null;
            _editingRuleItem = null;
            foreach (var grp in imported.GroupBy(r => string.IsNullOrWhiteSpace(r.GroupName) ? "默认" : r.GroupName))
            {
                AddGroupWithHook(new HighlightRuleGroupViewModel(new HighlightRuleGroup
                {
                    Name = grp.Key,
                    IsEnabled = true,
                    IsCollapsed = false,
                    Rules = [.. grp],
                }));
            }

            OnPropertyChanged(nameof(HasRuleGroups));
            OnPropertyChanged(nameof(HasNoRuleGroups));
            SyncFlatRules();
            ApplyToEngine();
            _saveSettings();
            StatusMessage = LocalizationService.IsChinese
                ? $"成功导入 {imported.Count} 条规则"
                : $"Imported {imported.Count} rules";
        }
        catch (Exception ex)
        {
            StatusMessage = $"JSON Error: {ex.Message}";
        }
    }
}
