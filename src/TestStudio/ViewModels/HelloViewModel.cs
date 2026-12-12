using Core.Enums;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Core.Models;
using Shared.Helpers;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Xml.Linq;

namespace TestStudio.ViewModels;

public class HelloViewModel : BindableBase
{
    // 测试资源统计
    private int _totalPRDs; public int TotalPRDs { get => _totalPRDs; set => SetProperty(ref _totalPRDs, value); }
    private int _totalDSDs; public int TotalDSDs { get => _totalDSDs; set => SetProperty(ref _totalDSDs, value); }
    private int _totalPlans; public int TotalPlans { get => _totalPlans; set => SetProperty(ref _totalPlans, value); }
    private int _totalCases; public int TotalCases { get => _totalCases; set => SetProperty(ref _totalCases, value); }
    private int _totalResults; public int TotalResults { get => _totalResults; set => SetProperty(ref _totalResults, value); }
    private int _totalBugs; public int TotalBugs { get => _totalBugs; set => SetProperty(ref _totalBugs, value); }

    private int _totalReports; public int TotalReports { get => _totalReports; set => SetProperty(ref _totalReports, value); }
    private int _totalScenarios; public int TotalScenarios { get => _totalScenarios; set => SetProperty(ref _totalScenarios, value); }
    private int _totalFlows; public int TotalFlows { get => _totalFlows; set => SetProperty(ref _totalFlows, value); }
    private int _totalApis; public int TotalApis { get => _totalApis; set => SetProperty(ref _totalApis, value); }
    private int _totalScripts; public int TotalScripts { get => _totalScripts; set => SetProperty(ref _totalScripts, value); }
    private int _totalSkills; public int TotalSkills { get => _totalSkills; set => SetProperty(ref _totalSkills, value); }

    private int _totalTestCaseItems; public int TotalTestCaseItems { get => _totalTestCaseItems; set => SetProperty(ref _totalTestCaseItems, value); }

    private double _passRate = 0; public double PassRate { get => _passRate; set => SetProperty(ref _passRate, value); }
    private string _passRateDetail = "暂无执行记录";
    public string PassRateDetail { get => _passRateDetail; set => SetProperty(ref _passRateDetail, value); }

    private int _notRunCount = 0; public int NotRunCount { get => _notRunCount; set => SetProperty(ref _notRunCount, value); }
    private int _failedCount = 0; public int FailedCount { get => _failedCount; set => SetProperty(ref _failedCount, value); }
    private int _skippedCount = 0; public int SkippedCount { get => _skippedCount; set => SetProperty(ref _skippedCount, value); }

    // --- 当前版本：版本号 / 定版状态与时间 / 需求文档标题 ---
    private string _currentVersionName = "";
    public string CurrentVersionName { get => _currentVersionName; set => SetProperty(ref _currentVersionName, value); }

    private bool _isCurrentVersionFixed;
    public bool IsCurrentVersionFixed { get => _isCurrentVersionFixed; set => SetProperty(ref _isCurrentVersionFixed, value); }

    private string _currentVersionFixedText = "";
    public string CurrentVersionFixedText { get => _currentVersionFixedText; set => SetProperty(ref _currentVersionFixedText, value); }

    private int _currentVersionRequirementCount;
    public int CurrentVersionRequirementCount { get => _currentVersionRequirementCount; set => SetProperty(ref _currentVersionRequirementCount, value); }

    public ObservableCollection<VersionRequirementItem> CurrentVersionRequirements { get; } = new();

    // --- 近 7 天执行趋势 ---
    public ObservableCollection<TrendPoint> Trend { get; } = new();

    private int _trendTotal;
    public int TrendTotal { get => _trendTotal; set => SetProperty(ref _trendTotal, value); }

    private string _trendSummary = "近 7 天暂无执行";
    public string TrendSummary { get => _trendSummary; set => SetProperty(ref _trendSummary, value); }

    public DelegateCommand RefrshCommand { get; set; }

    public DelegateCommand<VersionRequirementItem> OpenRequirementCommand { get; }

    #region ctor

    private readonly IDialogService _dialogService;

    private readonly IStorageService _storageService;

    private readonly IStudioInterface _studioInterface;

    private readonly IDocumentService _documentService;

    private readonly IRegionManager _regionManager;

    private readonly IEventAggregator _ea;

    public HelloViewModel(
        IStorageService storageService,
        IEventAggregator eventAggregator,
        IDialogService dialogService,
        IStudioInterface studioInterface,
        IDocumentService documentService,
        IRegionManager regionManager)
    {
        _storageService = storageService;
        _dialogService = dialogService;
        _ea = eventAggregator;

        _studioInterface = studioInterface;
        _documentService = documentService;
        _regionManager = regionManager;

        RefrshCommand = new DelegateCommand(OnRefresh);
        OpenRequirementCommand = new DelegateCommand<VersionRequirementItem>(OnOpenRequirement);

        // StorageService 发布的是 "ActivityUpdated:{产品名}"，旧代码只认 "ActivityUpdated"，
        // 于是执行/生成等活动中列表从不实时刷新。这里按前缀匹配，同时兼容产品切换时
        // MainWindowViewModel 发布的裸 "ActivityUpdated"。
        _ea.GetEvent<MessageEvent>().Subscribe(msg =>
        {
            if (!string.IsNullOrEmpty(msg) && msg.StartsWith("ActivityUpdated", StringComparison.Ordinal))
                LoadActivities();
        }, ThreadOption.UIThread);

        _ea.GetEvent<MessageEvent>().Subscribe(async msg =>
        {
            if (msg == "ProjectSelected") await OnLoadTestDataAsync();
        }, ThreadOption.UIThread);

        // 版本切换 / 定版状态变化后，Dashboard 的当前版本信息要立即跟着变
        _ea.GetEvent<ProductEvent>().Subscribe(async () => await OnLoadTestDataAsync(), ThreadOption.UIThread);

        // 点击产品时调用
        OpenProductStructureCommand = new DelegateCommand<ProductModel>(product =>
        {

            if (product == null) return;

            var p = new DialogParameters();

            p.Add("ProductName", product.ProductName);
            p.Add("Version", product.LastActiveVersion);

            _dialogService.Show("ProductView", p, result =>
            {
                // 弹窗关闭后的逻辑
            });
        });
    }

    #endregion

    #region 产品

    public ObservableCollection<ActivityModel> Activities { get; set; } = new();

    private string _currentProductName;
    public string CurrentProductName { get => _currentProductName; set => SetProperty(ref _currentProductName, value); }

    public ObservableCollection<ProductModel> RecentProjects { get; set; } = new ObservableCollection<ProductModel>();
    public DelegateCommand<ProductModel> OpenProductStructureCommand { get; }

    private ActivityModel _selectedActivity;
    public ActivityModel SelectedActivity
    {
        get => _selectedActivity;
        set => SetProperty(ref _selectedActivity, value);
    }

    private async Task OnLoadTestDataAsync()
    {
        CurrentProductName = _storageService.CurrentWorkspace?.LastProductName;

        if (string.IsNullOrEmpty(CurrentProductName) || _studioInterface.CurrentProductModel == null)
        {
            ResetAllData();
            // 活动流是全局的：即使没选产品，也应展示 TestStudio 的历史活动。
            LoadActivities();
            return;
        }

        try
        {
            // 把所有 I/O + 计算全部放到后台线程执行，避免阻塞 UI
            var result = await Task.Run(() => LoadDataFromStorage());

            // ---- 回到 UI 线程统一赋值 ----
            TotalCases = result.TotalCases;
            TotalTestCaseItems = result.TotalTestCaseItems;
            TotalResults = result.TotalResults;
            FailedCount = result.FailedCount;
            NotRunCount = result.NotRunCount;
            SkippedCount = result.SkippedCount;
            PassRate = result.PassRate;
            PassRateDetail = result.PassRateDetail;

            TotalPRDs = result.TotalPRDs;
            TotalDSDs = result.TotalDSDs;
            TotalPlans = result.TotalPlans;
            TotalBugs = result.TotalBugs;
            TotalReports = result.TotalReports;
            TotalScenarios = result.TotalScenarios;
            TotalFlows = result.TotalFlows;
            TotalSkills = result.TotalSkills;
            TotalScripts = result.TotalScripts;
            TotalApis = result.TotalApis;

            RecentProjects.Clear();
            if (result.ProductModel != null)
                RecentProjects.Add(result.ProductModel);

            CurrentVersionName = result.VersionName;
            IsCurrentVersionFixed = result.VersionIsFixed;
            CurrentVersionFixedText = result.VersionFixedText;

            CurrentVersionRequirements.Clear();
            foreach (var requirement in result.VersionRequirements)
                CurrentVersionRequirements.Add(requirement);
            CurrentVersionRequirementCount = CurrentVersionRequirements.Count;

            Trend.Clear();
            foreach (var point in result.Trend) Trend.Add(point);

            TrendTotal = result.TrendTotal;
            TrendSummary = result.TrendSummary;

            LoadActivities();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("HelloView", $"加载测试数据异常: {ex.Message}", "error");
            ResetAllData();
            LoadActivities();
        }
    }

    /// <summary>
    /// 在后台线程执行所有 I/O + 计算，返回纯数据 DTO，不触碰任何 UI 属性
    /// </summary>
    private DashboardData LoadDataFromStorage()
    {
        // 1. 获取所有定义的测试用例
        var sourceFiles = _storageService.GetTestCases() ?? new List<TestCase>();

        var allDefinedItems = sourceFiles
            .Where(f => f != null)
            .SelectMany(f => (f.TestCaseItemList ?? new List<TestCaseItem>())
                .Where(item => item != null)
                .Select(item => new
                {
                    CombinedKey = $"{f.Id}_{item.Id}",
                    Item = item
                }))
            .ToList();

        int totalCases = sourceFiles.Count;
        int totalTestCaseItems = allDefinedItems.Count;

        // 2. 获取执行结果（每个结果文件 = 一次执行记录）
        var resultFiles = _storageService.GetRunnedTestCases() ?? new List<TestCase>();
        int totalResults = resultFiles.Count;

        int passed = 0;
        int failed = 0;
        int skipped = 0;
        int notRun = 0;

        // 3. 构建最新结果映射表：Key = 源用例文件ID + 用例项ID
        //    只认带 SourceTestCaseId 的结果文件，否则会拼出 "_itemId" 这种伪键。
        var latestResultsMap = resultFiles
            .Where(f => f != null && !string.IsNullOrEmpty(f.SourceTestCaseId))
            .OrderBy(f => f.LastModifiedDate)
            .SelectMany(f => (f.TestCaseItemList ?? new List<TestCaseItem>())
                .Where(item => item != null)
                .Select(item => new
                {
                    CombinedKey = $"{f.SourceTestCaseId}_{item.Id}",
                    Status = item.Status
                }))
            .GroupBy(x => x.CombinedKey)
            .ToDictionary(g => g.Key, g => g.Last().Status);

        // 4. 以定义文件为基准统计。Skipped 单独计数（既不算通过也不算失败），
        //    Running/NotRun/无记录统一算「未执行」。
        foreach (var def in allDefinedItems)
        {
            if (latestResultsMap.TryGetValue(def.CombinedKey, out var lastStatus))
            {
                switch (lastStatus)
                {
                    case TestCaseStatus.Passed: passed++; break;
                    case TestCaseStatus.Failed: failed++; break;
                    case TestCaseStatus.Skipped: skipped++; break;
                    default: notRun++; break;
                }
            }
            else
            {
                notRun++;
            }
        }

        // 通过率只统计「已得出结果」的用例：跳过的不参与，避免长期不跑/被跳过把通过率拖成假低。
        int concluded = passed + failed;
        double passRate = concluded > 0
            ? Math.Round((double)passed / concluded * 100, 1)
            : 0;

        string passRateDetail = concluded > 0
            ? $"通过 {passed} / 已出结果 {concluded}"
            : "暂无执行记录";

        // 5. 近 7 天执行趋势
        var (trend, trendTotal, trendPassed, trendFailed) = BuildTrend(resultFiles);

        // 6. 资产统计
        int totalPRDs = _storageService.GetStorys()?.Count ?? 0;
        int totalDSDs = _storageService.GetDSDocuments()?.Count ?? 0;
        int totalPlans = _storageService.GetTestPlans()?.Count ?? 0;
        int totalBugs = _storageService.GetBugs()?.Count ?? 0;
        int totalReports = _storageService.GetTestReports()?.Count ?? 0;
        int totalScenarios = _storageService.GetScenarios()?.Count ?? 0;
        int totalFlows = _storageService.GetFlowGraphs()?.Count ?? 0;
        int totalSkills = _storageService.GetSkills()?.Count ?? 0;
        int totalScripts = _storageService.GetTestScripts()?.Count ?? 0;

        int httpCount = _storageService.GetApis("http")?.Count ?? 0;
        int mqttCount = _storageService.GetApis("mqtt")?.Count ?? 0;
        int wsCount = _storageService.GetApis("ws")?.Count ?? 0;
        int totalApis = httpCount + mqttCount + wsCount;

        // 7. 产品模型
        var productModel = _storageService.CurrentWorkspace?.ProductModels?.Values
            .FirstOrDefault(p => p.ProductName == CurrentProductName);

        // 8. 当前版本信息（版本号 / 定版时间）+ 需求文档标题（本版本 PRDocuments 目录）
        var version = productModel?.ActiveVersionModel;
        string versionName = version?.VersionNumber ?? "";
        bool versionIsFixed = version?.IsFixed ?? false;
        string versionFixedText = version == null
            ? "未选择版本"
            : !version.IsFixed
                ? "未定版"
                : version.FixedDate.HasValue
                    ? $"已定版 · {version.FixedDate.Value:yyyy-MM-dd HH:mm}"
                    : "已定版 · 时间未记录";

        var requirementTitles = LoadRequirementTitles(productModel?.ProductName ?? CurrentProductName);

        return new DashboardData
        {
            TotalCases = totalCases,
            TotalTestCaseItems = totalTestCaseItems,
            TotalResults = totalResults,
            FailedCount = failed,
            NotRunCount = notRun,
            SkippedCount = skipped,
            PassRate = passRate,
            PassRateDetail = passRateDetail,

            TotalPRDs = totalPRDs,
            TotalDSDs = totalDSDs,
            TotalPlans = totalPlans,
            TotalBugs = totalBugs,
            TotalReports = totalReports,
            TotalScenarios = totalScenarios,
            TotalFlows = totalFlows,
            TotalSkills = totalSkills,
            TotalScripts = totalScripts,
            TotalApis = totalApis,

            Trend = trend,
            TrendTotal = trendTotal,
            TrendSummary = trendTotal > 0
                ? $"执行 {trendTotal} 条次 · 通过 {trendPassed} · 失败 {trendFailed}"
                : "近 7 天暂无执行",

            VersionName = versionName,
            VersionIsFixed = versionIsFixed,
            VersionFixedText = versionFixedText,
            VersionRequirements = requirementTitles,

            ProductModel = productModel
        };
    }

    /// <summary>
    /// 当前版本的需求：只统计「文档名包含当前项目名称」的需求文档，
    /// 并从文档正文里提取需求编号与标题（docx / pdf / md / txt / PRDocument.Content）。
    /// 文件名本身不是需求标题，绝不回退到文件名。
    /// </summary>
    private string _versionInfoText = "";

    /// <summary>
    /// 需求纪要会议结论里的「版本号 · 定版时间」（2026-11-10）。
    /// HelloView 顶部展示：让测试人员一眼看到当前依据的是哪个版本、什么时候定版。
    /// </summary>
    public string VersionInfoText
    {
        get => _versionInfoText;
        set => SetProperty(ref _versionInfoText, value);
    }

    private List<VersionRequirementItem> LoadRequirementTitles(string projectName)
    {
        var requirements = new List<VersionRequirementItem>();
        string? latestVersion = null;
        DateTime? latestDue = null;

        List<PRDocument> documents;
        try
        {
            // 2026-11-10：口径保持「只扫当前激活版本」的 PRDocuments（用户确认这是正确设计）——
            // 路径即 <应用目录>/TestStudio/Workspaces/<工作空间>/<产品>/<版本>/PRDocuments。
            // 首页列表为空时先检查：当前激活的产品/版本是否就是目录里的那个。
            documents = _storageService.GetPRDocuments() ?? new List<PRDocument>();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("HelloView", $"读取需求文档失败: {ex.Message}", "warning");
            return requirements;
        }

        foreach (var doc in documents)
        {
            if (doc == null) continue;

            string documentName = !string.IsNullOrWhiteSpace(doc.Name)
                ? doc.Name
                : Path.GetFileName(doc.FilePath ?? "");

            // 2026-11-10（用户实测）：三个条件任一通过即解析，避免误杀
            //   ① 文档就在当前激活版本的 PRDocuments 目录里（目录即归属）；
            //   ② 文件名包含当前产品名（原逻辑）；
            //   ③ 文件名包含「需求分析纪要」——用户明确的文档命名规则，
            //      例：261023_需求分析纪要_(035)国产数采网关需求分析.docx。
            bool inCurrentDir = IsInCurrentPrDocuments(doc);
            bool nameMatchesProject = IsDocumentOfProject(documentName, projectName);
            bool isRequirementMinute = documentName.Contains("需求分析纪要", StringComparison.OrdinalIgnoreCase);
            if (!inCurrentDir && !nameMatchesProject && !isRequirementMinute) continue;

            try
            {
                string text = ReadDocumentText(doc);
                requirements.AddRange(ExtractRequirementTitles(text));

                // 2026-11-10：需求纪要的「会议结论」里带版本号与定版时间，一并解析供首页展示
                var (versionNumber, dueDate) = RequirementDocParser.ParseMeetingConclusion(text);
                if (!string.IsNullOrWhiteSpace(versionNumber)) latestVersion = versionNumber;
                if (dueDate.HasValue) latestDue = dueDate.Value;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("HelloView", $"解析需求文档失败: {documentName}, {ex.Message}", "warning");
            }
        }

        VersionInfoText = (latestVersion == null && latestDue == null)
            ? ""
            : $"{(string.IsNullOrWhiteSpace(latestVersion) ? "版本未识别" : latestVersion)}"
              + (latestDue.HasValue ? $" · 定版 {latestDue.Value:yyyy-MM-dd}" : "");

        return requirements
            .Where(item => !string.IsNullOrWhiteSpace(item.Title))
            // 同一需求可能在多份文档里重复出现：有编号按编号去重，无编号按标题去重
            .GroupBy(item => item.Id > 0 ? $"#{item.Id}" : item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(100)
            .ToList();
    }

    /// <summary>
    /// 文档名是否属于当前项目。文件名里常夹带「应用 / 项目 / 需求 / 文档」等修饰词，
    /// 例如项目「AE数据存储扩展项目」对应文档「高桥石化AE 数据存储扩展应用项目需求.docx」，
    /// 所以先去掉空白与标点，再去掉修饰词后比较包含关系。
    /// </summary>
    /// <summary>
    /// 文档是否就在「当前激活版本」的 PRDocuments 目录下（2026-11-10）。
    /// 是则无需再做文件名匹配——目录已经证明归属。
    /// </summary>
    private bool IsInCurrentPrDocuments(PRDocument doc)
    {
        if (string.IsNullOrWhiteSpace(doc.FilePath)) return false;

        var ws = _storageService.CurrentWorkspace;
        var product = ws?.ProductModels.Values
            .FirstOrDefault(p => p.ProductName == _storageService.CurrentActiveProductName);
        var version = product?.ActiveVersionModel?.VersionNumber;
        if (ws == null || product == null || string.IsNullOrEmpty(version)) return false;

        try
        {
            string dir = Path.Combine(
                _storageService.GetVersionRoot(ws.Name, product.ProductName, version), "PRDocuments");
            return Path.GetFullPath(doc.FilePath)
                .StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDocumentOfProject(string documentName, string projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName)) return true;

        string name = NormalizeForMatch(documentName);
        string project = NormalizeForMatch(projectName);
        if (name.Length == 0 || project.Length == 0) return true;

        if (name.Contains(project, StringComparison.OrdinalIgnoreCase)) return true;

        string strippedName = RemoveMatchFillers(name);
        string strippedProject = RemoveMatchFillers(project);
        return strippedProject.Length >= 2
            && strippedName.Contains(strippedProject, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] MatchFillers = { "应用", "项目", "需求", "文档" };

    private static string NormalizeForMatch(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch)) builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    private static string RemoveMatchFillers(string value)
    {
        foreach (var filler in MatchFillers) value = value.Replace(filler, "");
        return value;
    }

    /// <summary>读取需求文档正文；JSON 文档优先用已保存的 Content。</summary>
    private string ReadDocumentText(PRDocument doc)
    {
        if (!string.IsNullOrWhiteSpace(doc.Content))
            return Core.Helpers.HtmlHelper.StripTags(doc.Content);

        string path = doc.FilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".docx" => ReadDocxText(path),
            ".md" or ".txt" => File.ReadAllText(path),
            ".pdf" => _documentService.ExtractTextFromPdf(path),
            _ => ""
        };
    }

    /// <summary>docx 是 zip 包，正文在 word/document.xml 的段落里。</summary>
    private static string ReadDocxText(string filePath)
    {
        using var archive = ZipFile.OpenRead(filePath);
        var entry = archive.GetEntry("word/document.xml");
        if (entry == null) return "";

        using var stream = entry.Open();
        var document = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var builder = new StringBuilder();
        foreach (var paragraph in document.Descendants(w + "p"))
        {
            string text = string.Concat(paragraph.Descendants(w + "t").Select(node => node.Value));
            if (!string.IsNullOrWhiteSpace(text)) builder.AppendLine(text);
        }
        return builder.ToString();
    }

    private static readonly Regex RequirementIdTitleRegex = new(@"^需求\s*[#＃]?\s*(\d+)\s*[:：]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex RequirementLabelRegex = new(@"^需求标题\s*[:：]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex TitleSectionRegex = new(@"^需求(标题|列表|清单)\s*[:：]?$", RegexOptions.Compiled);
    private static readonly Regex NumberedItemRegex = new(@"^\d+\s*[、.．)）]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex SectionEndRegex = new(@"^(\d+\s*[)）.、．]\s*)?(需求背景|技术可行性|实现目标|需求描述)", RegexOptions.Compiled);

    /// <summary>
    /// 从正文里提取需求编号与标题：「需求22035：xxx」、单独一行的
    /// 「需求标题：1、xxx 2、xxx」，以及「需求标题」小节下的编号条目。
    /// 正文里的「1）需求背景」等小节不会被当成标题。
    /// </summary>
    private static List<VersionRequirementItem> ExtractRequirementTitles(string text)
    {
        var titles = new List<VersionRequirementItem>();
        if (string.IsNullOrWhiteSpace(text)) return titles;

        bool inTitleSection = false;

        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('#').Trim()
                .TrimStart('•', '●', '·', '-', '*', '\u25CF', '\u2022').Trim();
            if (line.Length == 0) continue;

            var match = RequirementIdTitleRegex.Match(line);
            if (match.Success)
            {
                inTitleSection = false;
                AddTitle(titles, match.Groups[2].Value, match.Groups[1].Value);
                continue;
            }

            match = RequirementLabelRegex.Match(line);
            if (match.Success)
            {
                inTitleSection = false;
                foreach (var part in Regex.Split(match.Groups[1].Value, @"[；;，,]|\s*\d+\s*[、.．)）]\s*"))
                    AddTitle(titles, part, null);
                continue;
            }

            if (TitleSectionRegex.IsMatch(line))
            {
                inTitleSection = true;
                continue;
            }

            if (!inTitleSection) continue;

            if (SectionEndRegex.IsMatch(line))
            {
                inTitleSection = false;
                continue;
            }

            match = NumberedItemRegex.Match(line);
            if (match.Success) AddTitle(titles, match.Groups[1].Value, null);
            else inTitleSection = false;
        }

        return titles;
    }

    private static void AddTitle(List<VersionRequirementItem> titles, string value, string idText)
    {
        string title = (value ?? "").Trim().TrimEnd('：', ':', '；', ';', '，', ',', '。', '.', '、');
        if (title.Length < 2 || title.Length > 300) return;
        if (title is "需求" or "需求标题" or "需求背景" or "需求描述") return;

        int.TryParse(idText, out int id);
        titles.Add(new VersionRequirementItem { Id = id, Title = title });
    }

    /// <summary>
    /// 近 7 天执行趋势（按结果文件的最后修改日期归日，含重复执行的条次）。
    /// </summary>
    private static (List<TrendPoint> trend, int total, int passed, int failed)
        BuildTrend(List<TestCase> resultFiles)
    {
        const double ChartHeight = 60;

        var today = DateTime.Today;
        var points = Enumerable.Range(0, 7)
            .Select(offset =>
            {
                var day = today.AddDays(offset - 6);
                return new TrendPoint { Day = day, DayLabel = day.ToString("MM-dd") };
            })
            .ToList();

        var pointByDay = points.ToDictionary(p => p.Day);

        int trendPassed = 0;
        int trendFailed = 0;

        foreach (var file in resultFiles
                     .Where(f => f != null && f.LastModifiedDate >= today.AddDays(-6))
                     .OrderByDescending(f => f.LastModifiedDate))
        {
            bool inRange = pointByDay.TryGetValue(file.LastModifiedDate.Date, out var point);

            foreach (var item in file.TestCaseItemList ?? new List<TestCaseItem>())
            {
                if (item == null) continue;

                if (item.Status == TestCaseStatus.Passed)
                {
                    if (inRange) point.Passed++;
                    trendPassed++;
                }
                else if (item.Status == TestCaseStatus.Failed)
                {
                    if (inRange) point.Failed++;
                    trendFailed++;
                }
            }
        }

        int maxTotal = points.Count == 0 ? 0 : points.Max(p => p.Total);
        foreach (var point in points)
        {
            if (maxTotal <= 0) continue;

            point.PassedHeight = ScaleHeight(point.Passed, maxTotal, ChartHeight);
            point.FailedHeight = ScaleHeight(point.Failed, maxTotal, ChartHeight);
        }

        return (points, trendPassed + trendFailed, trendPassed, trendFailed);
    }

    private static double ScaleHeight(int value, int maxTotal, double chartHeight)
    {
        // 有值就至少给 2px，否则「1 条失败 vs 100 条通过」的那根柱子肉眼不可见。
        if (value <= 0) return 0;
        return Math.Max(2, Math.Round((double)value / maxTotal * chartHeight, 1));
    }

    /// <summary>
    /// 后台线程传递给 UI 线程的纯数据载体，不含任何 UI 引用
    /// </summary>
    private sealed class DashboardData
    {
        public int TotalCases { get; init; }
        public int TotalTestCaseItems { get; init; }
        public int TotalResults { get; init; }
        public int FailedCount { get; init; }
        public int NotRunCount { get; init; }
        public int SkippedCount { get; init; }
        public double PassRate { get; init; }
        public string PassRateDetail { get; init; } = "";

        public int TotalPRDs { get; init; }
        public int TotalDSDs { get; init; }
        public int TotalPlans { get; init; }
        public int TotalBugs { get; init; }
        public int TotalReports { get; init; }
        public int TotalScenarios { get; init; }
        public int TotalFlows { get; init; }
        public int TotalSkills { get; init; }
        public int TotalScripts { get; init; }
        public int TotalApis { get; init; }

        public List<TrendPoint> Trend { get; init; } = new();
        public int TrendTotal { get; init; }
        public string TrendSummary { get; init; } = "";

        public string VersionName { get; init; } = "";
        public bool VersionIsFixed { get; init; }
        public string VersionFixedText { get; init; } = "";
        public List<VersionRequirementItem> VersionRequirements { get; init; } = new();

        // 直接传引用即可，UI 线程只读
        public ProductModel? ProductModel { get; init; }
    }

    // 新增：专门的清理方法
    private void ResetAllData()
    {
        CurrentProductName = "";
        TotalPRDs = 0;
        TotalDSDs = 0;
        TotalPlans = 0;
        TotalCases = 0;
        TotalResults = 0;
        TotalTestCaseItems = 0;
        TotalBugs = 0;
        TotalReports = 0;
        TotalScenarios = 0;
        TotalFlows = 0;
        TotalSkills = 0;
        TotalScripts = 0;
        TotalApis = 0;

        // 旧实现只清资产计数，通过率/失败/未执行会保留上一个产品的值 →
        // 切到空产品后 Dashboard 仍显示旧数据（即用户反馈的「统计不正确」之一）。
        PassRate = 0;
        PassRateDetail = "暂无执行记录";
        FailedCount = 0;
        NotRunCount = 0;
        SkippedCount = 0;

        Trend.Clear();
        TrendTotal = 0;
        TrendSummary = "近 7 天暂无执行";

        RecentProjects.Clear();

        CurrentVersionName = "";
        IsCurrentVersionFixed = false;
        CurrentVersionFixedText = "";
        CurrentVersionRequirements.Clear();
        CurrentVersionRequirementCount = 0;

        Activities.Clear();
    }

    private void LoadActivities()
    {
        // 2026-11-10（用户明确需求）：最近活动「只显示当前激活产品 + 版本」的活动，
        // 其他产品/版本的记录不混进来（切换产品/版本后自动变成对应范围）。
        var ws = _storageService.CurrentWorkspace;
        var productName = _storageService.CurrentActiveProductName;
        var version = (ws != null && !string.IsNullOrWhiteSpace(productName)
                       && ws.ProductModels.TryGetValue(productName, out var product))
            ? product.ActiveVersionModel?.VersionNumber
            : null;

        var list = (_storageService.GetAllRecentActivities(0) ?? new List<ActivityModel>())
            .Where(a => string.Equals(a.WorkspaceName, ws?.Name, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(a.ProductName, productName, StringComparison.OrdinalIgnoreCase)
                     && (string.IsNullOrEmpty(version)
                         || string.Equals(a.Version, version, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Application.Current.Dispatcher.Invoke(() =>
        {
            Activities.Clear();
            foreach (var item in list) Activities.Add(item);
        });
    }

    /// <summary>点击需求：跳转到需求列表（StoryView），按需求编号匹配定位。</summary>
    private void OnOpenRequirement(VersionRequirementItem item)
    {
        var story = item != null && item.Id > 0
            ? new ZenDaoStory { Id = item.Id, Title = item.Title }
            : null;

        // 导航是异步的：等 StoryView/ViewModel 就绪后再发定位事件，否则首次打开会丢事件
        _regionManager.RequestNavigate("ContentRegion", "StoryView", result =>
        {
            if (result.Success && story != null)
                _ea.GetEvent<SelectedStoyEvent>().Publish(new StoryNavParams { Story = story, IsOffline = true });
        });
    }

    private void OnRefresh()
    {
        _ = OnLoadTestDataAsync();
    }

    #endregion
}

/// <summary>看板里的一条需求：编号来自正文标题「需求22035：…」。</summary>
public sealed class VersionRequirementItem
{
    public int Id { get; init; }
    public string Title { get; init; } = "";
    public bool HasId => Id > 0;
    public string NumberText => HasId ? $"需求{Id}" : "";
}

/// <summary>近 7 天趋势中的一天：柱高在加载时按当周峰值归一化。</summary>
public sealed class TrendPoint
{
    public DateTime Day { get; init; }
    public string DayLabel { get; init; } = "";
    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Total => Passed + Failed;
    public double PassedHeight { get; set; }
    public double FailedHeight { get; set; }
}
