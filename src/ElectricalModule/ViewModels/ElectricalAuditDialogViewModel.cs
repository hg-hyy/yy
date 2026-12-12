using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ElectricalModule.Services;
using Prism.Commands;
using Prism.Mvvm;
using Prism.Dialogs;

namespace ElectricalModule.ViewModels;

/// <summary>审查规则一行（对话框上部勾选区）。</summary>
public class ElectricalAuditRuleItem : BindableBase
{
    private bool _isChecked = true;

    public string Id { get; init; } = "";
    public string Group { get; init; } = "";
    public string Name { get; init; } = "";
    public string Desc { get; init; } = "";
    public string Fix { get; init; } = "";
    /// <summary>展示名：组 + 名称（勾选框文本）。</summary>
    public string Display => string.IsNullOrEmpty(Group) ? Name : $"[{Group}] {Name}";
    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }
}

/// <summary>检查结果一行（对话框下部输出区）。</summary>
public class ElectricalAuditFindingRow : BindableBase
{
    public string Severity { get; init; } = "";
    public string RuleName { get; init; } = "";
    public string Page { get; init; } = "";
    public string Target { get; init; } = "";
    public string Message { get; init; } = "";
    public string Fix { get; init; } = "";
}

/// <summary>
/// 电气审查对话框（Ribbon → 电气 → 电气审查）：
/// 上部 = 铁律 + 审查规则勾选区；「开始检查」→ 调画布规则引擎逐页检查全工程；
/// 下部 = 检查结果（级别 / 规则 / 图纸 / 对象 / 问题 / 整改建议）。
/// </summary>
public class ElectricalAuditDialogViewModel : BindableBase, IDialogAware
{
    private Func<string, Task<string>>? _runCheck;
    private bool _isRunning;

    public ObservableCollection<ElectricalAuditRuleItem> Rules { get; } = new();
    public ObservableCollection<ElectricalAuditFindingRow> Findings { get; } = new();

    private string _summaryText = "勾选要检查的规则，点击「开始检查」。检查范围 = 当前打开的电气工程全部图纸。";
    public string SummaryText { get => _summaryText; set => SetProperty(ref _summaryText, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    public bool IsRunning
    {
        get => _isRunning;
        private set { SetProperty(ref _isRunning, value); StartCheckCommand.RaiseCanExecuteChanged(); }
    }

    public DelegateCommand StartCheckCommand { get; private set; } = null!;
    public DelegateCommand SelectAllCommand { get; private set; } = null!;
    public DelegateCommand SelectNoneCommand { get; private set; } = null!;
    public DelegateCommand RequestCloseCommand { get; private set; } = null!;

    public ElectricalAuditDialogViewModel()
    {
        foreach (var r in ElectricalAuditRules.Catalog)
        {
            Rules.Add(new ElectricalAuditRuleItem
            {
                Id = r.Id, Group = r.Group, Name = r.Name, Desc = r.Desc, Fix = r.Fix,
                IsChecked = true,
            });
        }
        WireCommands();
    }

    private void WireCommands()
    {
        StartCheckCommand = new DelegateCommand(async () => await GuardAsync(RunCheckAsync), () => !IsRunning);
        SelectAllCommand = new DelegateCommand(() => { foreach (var r in Rules) r.IsChecked = true; });
        SelectNoneCommand = new DelegateCommand(() => { foreach (var r in Rules) r.IsChecked = false; });
        RequestCloseCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.OK)));
    }

    /// <summary>统一异常守卫：审查异常转状态文本，不允许逃出打断 UI。</summary>
    private async Task GuardAsync(Func<Task> body)
    {
        try { await body(); }
        catch (Exception ex)
        {
            StatusText = $"检查失败：{ex.Message}";
            SummaryText = "检查失败：" + ex.Message;
        }
    }

    private async Task RunCheckAsync()
    {
        if (_runCheck == null)
        {
            StatusText = "画布未就绪（RunCheck 委托未注入）";
            return;
        }
        IsRunning = true;
        Findings.Clear();
        SummaryText = "正在检查……（逐页执行铁律与规范审查）";
        try
        {
            var enabled = Rules.Where(r => r.IsChecked).Select(r => r.Id).ToArray();
            var raw = await _runCheck(JsonSerializer.Serialize(enabled));
            var doc = JsonNode.Parse(raw);
            if (doc == null) throw new InvalidOperationException("规则引擎返回为空");

            foreach (var f in doc["findings"]?.AsArray() ?? new JsonArray())
            {
                Findings.Add(new ElectricalAuditFindingRow
                {
                    Severity = f?["severity"]?.GetValue<string>() ?? "",
                    RuleName = f?["ruleName"]?.GetValue<string>() ?? "",
                    Page = f?["page"]?.GetValue<string>() ?? "",
                    Target = f?["target"]?.GetValue<string>() ?? "",
                    Message = f?["message"]?.GetValue<string>() ?? "",
                    Fix = f?["fix"]?.GetValue<string>() ?? "",
                });
            }
            int pages = doc["pages"]?.GetValue<int>() ?? 0;
            int errors = doc["errors"]?.GetValue<int>() ?? 0;
            int warnings = doc["warnings"]?.GetValue<int>() ?? 0;
            SummaryText = errors == 0 && warnings == 0
                ? $"✓ 全部通过：{pages} 页图纸，所选规则 {enabled.Length} 项，未发现违规。"
                : $"共 {pages} 页图纸，发现 {errors + warnings} 项违规（错误 {errors} / 警告 {warnings}）——按「整改建议」列逐条处理。";
            StatusText = $"检查完成（{DateTime.Now:HH:mm:ss}）";
        }
        finally
        {
            IsRunning = false;
        }
    }

    // ── IDialogAware ──
    public string Title => "电气审查（铁律 + 设计规范检查）";
    public DialogCloseListener RequestClose { get; } = new();
    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }
    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters.ContainsKey("RunCheck"))
            _runCheck = parameters.GetValue<Func<string, Task<string>>>("RunCheck");
    }
}
