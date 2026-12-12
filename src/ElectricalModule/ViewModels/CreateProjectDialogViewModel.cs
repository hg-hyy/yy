using System;
using System.IO;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「创建项目」对话框 VM（NewProjectDialog.xaml，x:Class=CreateProjectDialog）。
/// 表单 + 文件夹/模板浏览 + EPLAN 规范工程模型构建。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class CreateProjectDialogViewModel : BindableBase, IDialogAware
{
    public CreateProjectDialogViewModel()
    {
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        BrowseFolderCommand = new DelegateCommand(OnBrowseFolder);
        BrowseTemplateCommand = new DelegateCommand(OnBrowseTemplate);
    }

    private string _projName = "新项目";
    public string ProjName
    {
        get => _projName;
        set => SetProperty(ref _projName, value);
    }

    private string _projPath = "$(MD_PROJECTS)";
    public string ProjPath
    {
        get => _projPath;
        set => SetProperty(ref _projPath, value);
    }

    private string _template = "IEC_bas003.zw9";
    public string Template
    {
        get => _template;
        set => SetProperty(ref _template, value);
    }

    private bool _setDate = true;
    public bool SetDate
    {
        get => _setDate;
        set => SetProperty(ref _setDate, value);
    }

    private string _createDate = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
    public string CreateDate
    {
        get => _createDate;
        set => SetProperty(ref _createDate, value);
    }

    private bool _setAuthor = true;
    public bool SetAuthor
    {
        get => _setAuthor;
        set => SetProperty(ref _setAuthor, value);
    }

    private string _author = Environment.UserName.ToUpper();
    public string Author
    {
        get => _author;
        set => SetProperty(ref _author, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand BrowseFolderCommand { get; }
    public DelegateCommand BrowseTemplateCommand { get; }

    // 浏览保存文件夹（FolderBrowserDialog 是系统模态选择器，与 WPF ShowDialog 无关，
    // 不阻断 WebView2 通信循环之外的场景——保持原交互）
    private void OnBrowseFolder()
    {
        using var fbd = new System.Windows.Forms.FolderBrowserDialog();
        if (fbd.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            ProjPath = fbd.SelectedPath;
        }
    }

    // 浏览模板文件
    private void OnBrowseTemplate()
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "EPLAN 基本项目模板 (*.zw9;*.ept)|*.zw9;*.ept|所有文件 (*.*)|*.*",
            FileName = "IEC_bas003.zw9"
        };
        if (ofd.ShowDialog() == true)
        {
            Template = Path.GetFileName(ofd.FileName);
        }
    }

    private void OnOk()
    {
        var pName = ProjName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(pName))
        {
            MessageBox.Show("项目名称不能为空！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var author = SetAuthor ? Author?.Trim() ?? "" : Environment.UserName;
        var date = SetDate ? CreateDate?.Trim() ?? "" : DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");

        // 构建符合 EPLAN 规范的全新工程项目
        var project = new ElectricalProjectModel
        {
            ProjectName = pName,
            ProjectFilePath = ProjPath?.Trim() ?? ""
        };

        // 注入项目级全局元数据属性
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "项目描述", Value = pName });
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "项目启动", Value = date });
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "创建者", Value = author });
        project.ProjectProperties.Add(new ProjectPropertyRow { Name = "模板", Value = Template?.Trim() ?? "" });

        // 默认生成标准首页封面与首张多线原理图
        project.Pages.Add(new DiagramTabItem
        {
            Title = $"{pName} 封面",
            DocType = "Cover",
            PageIndex = 1,
            Metadata = new DiagramMetadata { Title = $"{pName} 封面", Author = author, CreateTime = date }
        });

        project.Pages.Add(new DiagramTabItem
        {
            Title = "380V主电源进线",
            HigherLevel = "GP",
            Location = "GPDB",
            DocType = "EFS1",
            PageIndex = 1,
            Metadata = new DiagramMetadata { Title = "380V主电源进线", Author = author, CreateTime = date }
        });

        RequestClose.Invoke(new DialogParameters { { "CreatedProject", project } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "创建项目";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters) { }
}
