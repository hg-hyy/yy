using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「选择导出图纸」对话框 VM（Ribbon 导出 DWG 前的项目/图纸页选择）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class SelectCadPageDialogViewModel : BindableBase, IDialogAware
{
    private DiagramTabItem? _preferred;

    public SelectCadPageDialogViewModel()
    {
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public ObservableCollection<ElectricalProjectModel> Projects { get; } = new();

    public ObservableCollection<DiagramTabItem> Pages { get; } = new();

    private ElectricalProjectModel? _selectedProject;
    public ElectricalProjectModel? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (!SetProperty(ref _selectedProject, value)) return;
            ReloadPages();
        }
    }

    private DiagramTabItem? _selectedPage;
    public DiagramTabItem? SelectedPage
    {
        get => _selectedPage;
        set => SetProperty(ref _selectedPage, value);
    }

    /// <summary>导出范围下拉：0=仅所选图纸页，1=整个项目批量导出。</summary>
    private int _selectedScopeIndex;
    public int SelectedScopeIndex
    {
        get => _selectedScopeIndex;
        set => SetProperty(ref _selectedScopeIndex, value);
    }

    public bool IsProjectBatchExport => SelectedScopeIndex == 1;

    /// <summary>切换项目 → 重载图纸页列表并预选首选页（原 CmbProject_SelectionChanged）。</summary>
    private void ReloadPages()
    {
        Pages.Clear();
        if (_selectedProject is not ElectricalProjectModel project)
            return;

        foreach (var page in project.Pages.OrderBy(p => p.PageIndex).ThenBy(p => p.Title))
            Pages.Add(page);

        SelectedPage = Pages.FirstOrDefault(p => ReferenceEquals(p, _preferred))
                       ?? Pages.FirstOrDefault();
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        if (SelectedPage == null)
        {
            MessageBox.Show("请先选择一个图纸页。", "选择图纸", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RequestClose.Invoke(new DialogParameters
        {
            { "Page", SelectedPage },
            { "Project", SelectedProject },
            { "IsBatch", IsProjectBatchExport }
        }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "选择导出图纸";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var projects = parameters?.GetValue<List<ElectricalProjectModel>>("Projects") ?? new List<ElectricalProjectModel>();
        _preferred = parameters?.GetValue<DiagramTabItem?>("PreferredPage");

        Projects.Clear();
        foreach (var p in projects.Where(x => x != null))
            Projects.Add(p);

        SelectedProject = Projects.FirstOrDefault(p => p.Pages.Contains(_preferred))
                          ?? Projects.FirstOrDefault();
    }
}
