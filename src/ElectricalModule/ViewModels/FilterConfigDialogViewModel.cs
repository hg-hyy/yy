using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「筛选器配置」对话框 VM（方案下拉 + 规则行增删/复制/移动）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class FilterConfigDialogViewModel : BindableBase, IDialogAware
{
    public FilterConfigDialogViewModel()
    {
        AddSchemeCommand = new DelegateCommand(OnAddScheme);
        SaveSchemeCommand = new DelegateCommand(OnSaveScheme);
        CopySchemeCommand = new DelegateCommand(OnCopyScheme);
        DelSchemeCommand = new DelegateCommand(OnDelScheme);
        AddRowCommand = new DelegateCommand(OnAddRow);
        DelRowCommand = new DelegateCommand(OnDelRow);
        MoveUpCommand = new DelegateCommand(OnMoveUp);
        MoveDownCommand = new DelegateCommand(OnMoveDown);
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public FilterSchemeManager SchemeManager { get; private set; } = new();

    private FilterSchemeModel? _currentScheme;
    public FilterSchemeModel? CurrentScheme
    {
        get => _currentScheme;
        set
        {
            if (!SetProperty(ref _currentScheme, value)) return;
            // 切换方案 → 规则表格换绑（原 CboSchemes_SelectionChanged）
            RaisePropertyChanged(nameof(CurrentCriteria));
        }
    }

    /// <summary>当前方案的规则行集合（GridCriteria.ItemsSource）。</summary>
    public ObservableCollection<FilterCriterionRow>? CurrentCriteria => _currentScheme?.Criteria;

    private FilterCriterionRow? _selectedCriterion;
    public FilterCriterionRow? SelectedCriterion
    {
        get => _selectedCriterion;
        set => SetProperty(ref _selectedCriterion, value);
    }

    public DelegateCommand AddSchemeCommand { get; }
    public DelegateCommand SaveSchemeCommand { get; }
    public DelegateCommand CopySchemeCommand { get; }
    public DelegateCommand DelSchemeCommand { get; }
    public DelegateCommand AddRowCommand { get; }
    public DelegateCommand DelRowCommand { get; }
    public DelegateCommand MoveUpCommand { get; }
    public DelegateCommand MoveDownCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnAddScheme()
    {
        var newScheme = new FilterSchemeModel
        {
            Name = $"自定义筛选方案_{SchemeManager.Schemes.Count + 1}",
            Description = "自定义工程过滤规则"
        };
        SchemeManager.Schemes.Add(newScheme);
        CurrentScheme = newScheme;
    }

    private void OnSaveScheme()
    {
        if (_currentScheme == null) return;
        MessageBox.Show($"筛选方案 [{_currentScheme.Name}] 已保存！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnCopyScheme()
    {
        if (_currentScheme == null) return;
        var copy = new FilterSchemeModel
        {
            Name = $"{_currentScheme.Name}_副本",
            Description = _currentScheme.Description
        };
        foreach (var c in _currentScheme.Criteria)
        {
            copy.Criteria.Add(new FilterCriterionRow
            {
                IsActive = c.IsActive,
                IsNegated = c.IsNegated,
                Rule = c.Rule,
                Operator = c.Operator,
                Value = c.Value,
                Language = c.Language
            });
        }
        SchemeManager.Schemes.Add(copy);
        CurrentScheme = copy;
    }

    private void OnDelScheme()
    {
        if (_currentScheme == null) return;
        if (SchemeManager.Schemes.Count <= 1) return;
        SchemeManager.Schemes.Remove(_currentScheme);
        CurrentScheme = SchemeManager.Schemes.FirstOrDefault();
    }

    private void OnAddRow()
    {
        _currentScheme?.Criteria.Add(new FilterCriterionRow { Rule = "使用次数", Operator = "=", Value = "0" });
    }

    private void OnDelRow()
    {
        if (_currentScheme == null || SelectedCriterion == null) return;
        _currentScheme.Criteria.Remove(SelectedCriterion);
    }

    private void OnMoveUp()
    {
        if (_currentScheme == null || SelectedCriterion == null) return;
        int idx = _currentScheme.Criteria.IndexOf(SelectedCriterion);
        if (idx > 0) _currentScheme.Criteria.Move(idx, idx - 1);
    }

    private void OnMoveDown()
    {
        if (_currentScheme == null || SelectedCriterion == null) return;
        int idx = _currentScheme.Criteria.IndexOf(SelectedCriterion);
        if (idx >= 0 && idx < _currentScheme.Criteria.Count - 1) _currentScheme.Criteria.Move(idx, idx + 1);
    }

    private void OnOk()
    {
        var name = _currentScheme?.Name ?? "";
        RequestClose.Invoke(new DialogParameters { { "CurrentSchemeName", name } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "筛选器";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var manager = parameters?.GetValue<FilterSchemeManager>("Manager");
        if (manager != null) SchemeManager = manager;

        var defaultSchemeName = parameters?.GetValue<string>("DefaultSchemeName") ?? "";

        CurrentScheme = SchemeManager.Schemes.FirstOrDefault(s => s.Name == defaultSchemeName)
                        ?? SchemeManager.Schemes.FirstOrDefault();
    }
}
