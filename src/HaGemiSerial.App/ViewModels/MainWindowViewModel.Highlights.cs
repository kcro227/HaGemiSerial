using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Protocols.Automation;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    partial void OnHighlightRulesEnabledChanged(bool value)
    {
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    partial void OnEditingRuleKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsEditingRuleHighlight));
        if (value != 0)
        {
            EditingRuleWholeLineIndex = 0;
        }
    }

    partial void OnEditingRuleColorHexChanged(string value) => OnPropertyChanged(nameof(EditingRuleColorBrush));

    private void AddGroupWithHook(HighlightRuleGroupViewModel groupVm)
    {
        groupVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HighlightRuleGroupViewModel.IsEnabled) or nameof(HighlightRuleGroupViewModel.IsCollapsed) or nameof(HighlightRuleGroupViewModel.Name))
            {
                ApplyHighlightRulesToEngine();
                SaveSettingsQuietly();
            }
        };
        HighlightRuleGroups.Add(groupVm);
        OnPropertyChanged(nameof(HasHighlightRuleGroups));
        OnPropertyChanged(nameof(HasNoHighlightRuleGroups));
    }

    private void SyncFlatHighlightRules()
    {
        HighlightRules.Clear();
        var priority = 10_000;
        foreach (var grp in HighlightRuleGroups)
        {
            foreach (var r in grp.Rules)
            {
                r.GroupName = grp.Name;
                r.Priority = priority--;
                HighlightRules.Add(r);
            }
        }
    }

    [RelayCommand]
    public void AddHighlightGroup()
    {
        var n = HighlightRuleGroups.Count + 1;
        var grp = new HighlightRuleGroupViewModel(new HighlightRuleGroup
        {
            Name = $"分组 {n}",
            IsEnabled = true,
            IsCollapsed = false,
        });
        AddGroupWithHook(grp);
        SaveSettingsQuietly();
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
        foreach (var g in HighlightRuleGroups) g.IsRenaming = false;
        group.RenameDraft = group.Name;
        group.IsRenaming = true;
    }

    [RelayCommand]
    public void CommitRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        var next = group.RenameDraft.Trim();
        if (!string.IsNullOrEmpty(next))
        {
            group.Name = next;
        }
        group.IsRenaming = false;
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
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
        if (group is null || !HighlightRuleGroups.Remove(group)) return;
        if (EditingRuleTargetGroup == group)
        {
            IsRuleEditorOpen = false;
            _editingRuleItem = null;
        }
        OnPropertyChanged(nameof(HasHighlightRuleGroups));
        OnPropertyChanged(nameof(HasNoHighlightRuleGroups));
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
        ShowToast($"已删除分组「{group.Name}」");
    }

    [RelayCommand]
    public void OpenNewRuleEditor(HighlightRuleGroupViewModel? group)
    {
        if (HighlightRuleGroups.Count == 0)
        {
            AddHighlightGroup();
        }
        var target = group ?? HighlightRuleGroups.First();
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
        var owner = HighlightRuleGroups.FirstOrDefault(g => g.Rules.Contains(rule)) ?? HighlightRuleGroups.FirstOrDefault();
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
            ShowToast("请输入关键词或正则表达式");
            return;
        }

        var targetGroup = EditingRuleTargetGroup ?? HighlightRuleGroups.FirstOrDefault();
        if (targetGroup is null)
        {
            AddHighlightGroup();
            targetGroup = HighlightRuleGroups[0];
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
            foreach (var g in HighlightRuleGroups)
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
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
        ShowToast("规则已保存");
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
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    // Highlight Rules CRUD & Priority & JSON Import/Export
    [RelayCommand]
    public void AddHighlightRule()
    {
        if (HighlightRuleGroups.Count == 0)
        {
            AddHighlightGroup();
        }
        var target = HighlightRuleGroups[0];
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
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void DeleteHighlightRule(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        foreach (var g in HighlightRuleGroups)
        {
            if (g.Rules.Remove(item))
            {
                break;
            }
        }
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void MoveHighlightRuleUp(HighlightRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var idx = HighlightRules.IndexOf(item);
        if (idx > 0)
        {
            HighlightRules.Move(idx, idx - 1);
            RecomputeHighlightPriorities();
            ApplyHighlightRulesToEngine();
            SaveSettingsQuietly();
        }
    }

    [RelayCommand]
    public void MoveHighlightRuleDown(HighlightRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var idx = HighlightRules.IndexOf(item);
        if (idx >= 0 && idx < HighlightRules.Count - 1)
        {
            HighlightRules.Move(idx, idx + 1);
            RecomputeHighlightPriorities();
            ApplyHighlightRulesToEngine();
            SaveSettingsQuietly();
        }
    }

    [RelayCommand]
    public void ApplyHighlightRules()
    {
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
        HighlightStatusMessage = LocalizationService.IsChinese
            ? $"已热更新 {_highlightEngine.ActiveRuleCount} 条生效规则"
            : $"Applied {_highlightEngine.ActiveRuleCount} active rules";
    }

    [RelayCommand]
    public void ExportHighlightRulesJson()
    {
        HighlightJsonBuffer = AppConfigStore.ExportHighlightRules(HighlightRules.Select(r => r.ToModel()));
        HighlightStatusMessage = LocalizationService.IsChinese ? "已导出至下方 JSON 文本框" : "Exported to JSON box below";
    }

    [RelayCommand]
    public void ImportHighlightRulesJson()
    {
        if (string.IsNullOrWhiteSpace(HighlightJsonBuffer))
        {
            return;
        }

        try
        {
            var imported = AppConfigStore.ImportHighlightRules(HighlightJsonBuffer);
            if (imported.Count == 0)
            {
                HighlightStatusMessage = LocalizationService.IsChinese ? "未解析到有效规则" : "No valid rules found";
                return;
            }

            HighlightRuleGroups.Clear();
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

            OnPropertyChanged(nameof(HasHighlightRuleGroups));
            OnPropertyChanged(nameof(HasNoHighlightRuleGroups));
            SyncFlatHighlightRules();
            ApplyHighlightRulesToEngine();
            SaveSettingsQuietly();
            HighlightStatusMessage = LocalizationService.IsChinese
                ? $"成功导入 {imported.Count} 条规则"
                : $"Imported {imported.Count} rules";
        }
        catch (Exception ex)
        {
            HighlightStatusMessage = $"JSON Error: {ex.Message}";
        }
    }

    // Auto-Reply / Script CRUD
    [RelayCommand]
    public void AddAutoReplyRule()
    {
        AutoReplyRules.Add(new AutoReplyRuleItemViewModel(new AutoReplyRuleConfig
        {
            Name = "Script Echo Rule",
            IsEnabled = true,
            MatchMode = "PlainText",
            MatchPattern = "STATUS",
            DelayMs = 10,
            UseScript = true,
            ScriptCode = "return 'OK: ' + text.trim() + '\\r\\n';",
            MaxTriggersPerSecond = 10,
        }));

        ApplyAutoReplyRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void DeleteAutoReplyRule(AutoReplyRuleItemViewModel? item)
    {
        if (item is not null && AutoReplyRules.Remove(item))
        {
            ApplyAutoReplyRulesToEngine();
            SaveSettingsQuietly();
        }
    }

    [RelayCommand]
    public void ApplyAutoReplyRules()
    {
        ApplyAutoReplyRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void ClearParsedFields() => ParsedFields.Clear();
}
