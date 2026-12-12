using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using Core.Models;
using ElectricalModule.Services.Plc;
using Microsoft.Win32;

namespace ElectricalModule.ViewModels;

public class IoListConfirmDialogViewModel : BindableBase, IDialogAware
{
    public string Title => "确认 PLC I/O 清单";
    public DialogCloseListener RequestClose { get; }

    public string[] ContactChoices { get; } = { "", "NC", "NO" };
    public string[] RoleChoices { get; } =
        { "", "EStop", "Stop", "Start", "Overload", "Feedback", "Selector", "Coil", "Indicator", "Alarm", "Valve", "Other" };

    private IoList _ioList = new();
    public IoList IoList
    {
        get => _ioList;
        private set => SetProperty(ref _ioList, value);
    }

    public ObservableCollection<IoPoint> Points => IoList.Points;
    public ObservableCollection<IoIssue> Issues { get; } = new();

    public string ControlRequirements
    {
        get => IoList.ControlRequirements;
        set { IoList.ControlRequirements = value ?? ""; RaisePropertyChanged(); Recheck(); }
    }

    private string _status = "";
    public string StatusMessage { get => _status; set => SetProperty(ref _status, value); }

    private string _externalInfo = "未导入外部 IO 表（可选，导入后会与图纸清单做一致性核对）";
    public string ExternalInfo { get => _externalInfo; set => SetProperty(ref _externalInfo, value); }

    private int _errorCount;
    public int ErrorCount { get => _errorCount; private set => SetProperty(ref _errorCount, value); }

    private int _warningCount;
    public int WarningCount { get => _warningCount; private set => SetProperty(ref _warningCount, value); }

    private List<ExternalIoRow>? _external;
    private bool _suspend;

    public DelegateCommand ImportExternalCommand { get; }
    public DelegateCommand AdoptNamesCommand { get; }
    public DelegateCommand RecheckCommand { get; }
    public DelegateCommand ConfirmAllCommand { get; }
    public DelegateCommand ExportCsvCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    public IoListConfirmDialogViewModel()
    {
        ImportExternalCommand = new DelegateCommand(ImportExternal);
        AdoptNamesCommand = new DelegateCommand(AdoptNames);
        RecheckCommand = new DelegateCommand(Recheck);
        ConfirmAllCommand = new DelegateCommand(ConfirmAll);
        ExportCsvCommand = new DelegateCommand(ExportCsv);
        OkCommand = new DelegateCommand(Ok);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        IoList = parameters.GetValue<IoList>("IoList");
        foreach (var p in IoList.Points) p.PropertyChanged += OnPointChanged;

        RaisePropertyChanged(nameof(Points));
        RaisePropertyChanged(nameof(ControlRequirements));
        Recheck();
    }

    private void OnPointChanged(object? sender, PropertyChangedEventArgs e) => Recheck();

    // ───── 核对 ─────

    private void Recheck()
    {
        if (_suspend) return;

        var all = IoListValidator.Validate(IoList);
        if (_external != null) all.AddRange(IoConsistencyChecker.Compare(IoList, _external));

        if (string.IsNullOrWhiteSpace(IoList.ControlRequirements))
            all.Add(new IoIssue(IssueSeverity.Warning, "NO_REQUIREMENTS",
                "未填写控制要求：AI 只能生成最通用的启保停逻辑，工艺顺序、模式、延时参数都需要你补充"));

        Issues.Clear();
        foreach (var i in all.OrderBy(i => i.Severity)) Issues.Add(i);

        ErrorCount = all.Count(i => i.Severity == IssueSeverity.Error);
        WarningCount = all.Count(i => i.Severity == IssueSeverity.Warning);
    }

    private void ConfirmAll()
    {
        _suspend = true;
        foreach (var p in IoList.Active) p.Confirmed = true;
        _suspend = false;
        Recheck();
        StatusMessage = "已将所有启用的点位标记为已确认——请确保你确实核对过地址";
    }

    // ───── 外部表 ─────

    private void ImportExternal()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择外部 IO 表（TIA 变量表导出 / Excel / CSV）",
            Filter = "IO 表 (*.csv;*.txt;*.xlsx)|*.csv;*.txt;*.xlsx|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            _external = IoTableReader.Read(dlg.FileName);
            if (_external.Count == 0)
            {
                ExternalInfo = $"{Path.GetFileName(dlg.FileName)}：没有识别到“名称 + 地址”列，请检查表头";
                StatusMessage = "导入失败：没有识别到有效的表头（需要同时包含名称和地址两列）";
                _external = null;
            }
            else
            {
                ExternalInfo = $"已导入 {Path.GetFileName(dlg.FileName)}：{_external.Count} 行";
                StatusMessage = "外部 IO 表已导入，已与图纸清单做一致性核对";
            }
        }
        catch (Exception ex)
        {
            _external = null;
            StatusMessage = $"读取外部 IO 表失败：{ex.Message}";
        }
        Recheck();
    }

    private void AdoptNames()
    {
        if (_external == null) { StatusMessage = "请先导入外部 IO 表"; return; }

        _suspend = true;
        var n = IoConsistencyChecker.AdoptExternalNames(IoList, _external);
        _suspend = false;

        StatusMessage = n > 0 ? $"已采用外部表中的 {n} 个名称（手工改过的名称不会被覆盖）" : "没有可采用的名称";
        Recheck();
    }

    private void ExportCsv()
    {
        var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"{IoList.ProjectName}_IO_tags.csv" };
        if (dlg.ShowDialog() != true) return;

        File.WriteAllText(dlg.FileName, IoListExporter.ToTiaCsv(IoList), new UTF8Encoding(true));
        StatusMessage = $"已导出 {Path.GetFileName(dlg.FileName)}（列名请先与 TIA 导出的变量表核对后再导入）";
    }

    // ───── 确认 ─────

    private void Ok()
    {
        Recheck();
        if (ErrorCount > 0)
        {
            StatusMessage = $"还有 {ErrorCount} 个错误，必须解决后才能继续生成程序";
            return;
        }

        RequestClose.Invoke(new DialogParameters { { "IoList", IoList } }, ButtonResult.OK);
    }
}
