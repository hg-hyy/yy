using Core.Services;
using System.IO;
using System.Windows;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using MindModule.Models;
using CoreMindMap = Core.Models.MindMap;

namespace MindModule.Services;

/// <summary>
/// MindModule 对外统一门面。
/// 既是模块内的文档仓库，也是 Agent / 其它模块生成测试方案思维导图的入口。
/// </summary>
public interface ITestMindService
{
    /// <summary>当前正在编辑的脑图文档。</summary>
    MindDocument? Current { get; }

    /// <summary>当有新的文档需要打开时触发（视图订阅以刷新画布）。</summary>
    event EventHandler<MindDocument>? DocumentOpened;

    /// <summary>
    /// 资源管理器双击 MindFlow 文件后触发（Json = .mindflow.json 原文或 Markdown 大纲，
    /// IsMarkdown 区分下发通道）。MindFlowViewModel 订阅；页面未就绪时由订阅方挂起补发。
    /// </summary>
    event EventHandler<MindFlowFilePayload>? MindFlowFileRequested;

    /// <summary>
    /// 读取并校验 MindFlow 文件（.mindflow.json 须含 mfDoc；.md 按大纲直通），
    /// 成功后触发 <see cref="MindFlowFileRequested"/>。
    /// </summary>
    bool OpenMindFlowFile(string path);

    /// <summary>当前产品 / 版本下的 MindMaps 工作目录（<c>&lt;id&gt;.mindflow.json</c> 落盘处）。取不到返回空串。</summary>
    string MindMapsFolder { get; }

    /// <summary>
    /// 把 MindFlow 文档原文落盘为 <c>&lt;id&gt;.mindflow.json</c>（同 id 覆盖），返回路径；失败返回 null。
    /// 只负责写文件，不校验、不打开画布 —— 供 <see cref="OpenMindFlowFile"/> 与本地 API 通道复用。
    /// </summary>
    string? SaveMindFlowJson(string json, string title);

    /// <summary>把已有文档设为当前并通知视图。</summary>
    void Open(MindDocument doc);

    /// <summary>打开 TestStudio 既有模型的脑图（资源管理器 / Agent 生成）。</summary>
    void OpenFromCore(CoreMindMap map);

    /// <summary>由 Markdown 构建脑图文档（不打开、不保存）。</summary>
    MindDocument BuildFromMarkdown(string markdown, string title);

    /// <summary>新建空白脑图。</summary>
    MindDocument CreateNew(string? title = null, MindLayoutType layout = MindLayoutType.MindMap);

    /// <summary>
    /// Agent 核心入口：根据 Markdown 生成测试方案思维导图，
    /// 保存到工作空间并切换到脑图工作台。
    /// </summary>
    Task<string> GenerateAndOpenAsync(string title, string markdown);

    /// <summary>保存当前文档到工作空间。</summary>
    void SaveCurrent();

    /// <summary>从文件导入（.md / .json / .testmind.json / .xmind）。</summary>
    Task<MindDocument> ImportFileAsync(string path);

    /// <summary>导出到文件（.md / .json / .xmind / .svg / .png）。</summary>
    Task ExportFileAsync(MindDocument doc, IList<MindNode> nodes, IList<MindEdge> edges, string path);

    /// <summary>拼接「生成测试方案思维导图」提示词，供 Agent 使用。</summary>
    string BuildMindMapPrompt(string name, string testPlan);
}

/// <summary>MindFlow 文件打开载荷：Json = .mindflow.json 原文或 Markdown 大纲（IsMarkdown 区分）。</summary>
public sealed record MindFlowFilePayload(string Json, string Title, bool IsMarkdown);

public sealed class TestMindService : ITestMindService
{
    public const string ViewName = "MindWorkbenchView";
    public const string FlowViewName = "MindFlowView";
    public const string ContentRegion = "ContentRegion";    private readonly IStorageService _storage;
    private readonly IStudioInterface _studio;
    private readonly IEventAggregator _ea;
    private readonly IRegionManager _regionManager;
    private readonly ILogService _log;
    private readonly IPromptService? _promptService;

    public TestMindService(
        IStorageService storage,
        IStudioInterface studio,
        IEventAggregator eventAggregator,
        IRegionManager regionManager,
        ILogService log,
        IPromptService? promptService = null)
    {
        _storage = storage;
        _studio = studio;
        _ea = eventAggregator;
        _regionManager = regionManager;
        _log = log;
        _promptService = promptService;

        // ★ Prism 事件订阅必须挂在单例服务上：模块实例初始化完成后不被任何人持有，
        //   EventAggregator 的弱引用订阅会被 GC 剪枝 —— 表现为「Publish 了但没人收到」。
        _ea.GetEvent<SelectMindMapEvent>().Subscribe(OnSelectMindMap);
        _ea.GetEvent<OpenMindFlowFileEvent>().Subscribe(OnOpenMindFlowFile);
    }

    public MindDocument? Current { get; private set; }

    public event EventHandler<MindDocument>? DocumentOpened;

    public event EventHandler<MindFlowFilePayload>? MindFlowFileRequested;

    // ══════════════════════════════════════════════════════
    // MindFlow 文件（资源管理器双击）
    // ══════════════════════════════════════════════════════

    public bool OpenMindFlowFile(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return false;

            var isMd = path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            string title;
            if (isMd)
            {
                title = Path.GetFileName(path);
                if (title.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) title = title[..^3];
            }
            else
            {
                // 必须是 MindFlow 文档（含 mfDoc），避免把别的 json 灌进画布
                using var doc = System.Text.Json.JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("mfDoc", out var mf)) return false;
                title = mf.TryGetProperty("title", out var t) &&
                        t.ValueKind == System.Text.Json.JsonValueKind.String
                    ? t.GetString() ?? Path.GetFileName(path)
                    : Path.GetFileName(path);
            }

            MindFlowFileRequested?.Invoke(this, new MindFlowFilePayload(text, title, isMd));
            return true;
        }
        catch (Exception ex)
        {
            _log.AddLog("MindModule", $"打开 MindFlow 文件失败: {ex.Message}", "warning");
            return false;
        }
    }

    // ══════════════════════════════════════════════════════
    // MindFlow 落盘（本地 API / 产品内保存共用）
    // ══════════════════════════════════════════════════════

    public string MindMapsFolder
    {
        get
        {
            try
            {
                return _storage.GetFolder(
                    _studio.CurrentProductModel?.ProductName,
                    _studio.CurrentVersionModel?.VersionNumber,
                    Core.Enums.FolderCategory.MindMaps);
            }
            catch (Exception ex)
            {
                _log.AddLog("MindModule", $"取 MindMaps 目录失败: {ex.Message}", "warning");
                return "";
            }
        }
    }

    public string? SaveMindFlowJson(string json, string title)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            string folder = MindMapsFolder;
            if (string.IsNullOrWhiteSpace(folder)) return null;
            Directory.CreateDirectory(folder);          // 兜底：目录可能被手工删掉

            string? id = null;
            using (var doc = System.Text.Json.JsonDocument.Parse(json))
            {
                if (doc.RootElement.TryGetProperty("mfDoc", out var mf) &&
                    mf.TryGetProperty("id", out var i) && i.ValueKind == System.Text.Json.JsonValueKind.String)
                    id = i.GetString();
            }
            if (string.IsNullOrWhiteSpace(id)) id = "mf-" + DateTime.Now.ToString("yyyyMMddHHmmss");

            // id 可能来自外部输入（HTTP API），必须过滤非法文件名字符
            string safeId = string.Join("_", id.Split(Path.GetInvalidFileNameChars()));
            string path = Path.Combine(folder, $"{safeId}.mindflow.json");
            File.WriteAllText(path, json);
            _log.AddLog("MindModule", $"MindFlow 文档已落盘《{title ?? safeId}》 → {path}", "info");
            return path;
        }
        catch (Exception ex)
        {
            _log.AddLog("MindModule", $"MindFlow 文档落盘失败: {ex.Message}", "warning");
            return null;
        }
    }

    // ══════════════════════════════════════════════════════
    // Prism 事件处理（本服务是单例，订阅不会被 GC 剪枝）
    // ══════════════════════════════════════════════════════

    private void OnSelectMindMap(CoreMindMap map)
    {
        if (map == null) return;
        OnUi(() =>
        {
            // ★ 先导航、再打开（与 OnOpenMindFlowFile 同序）。
            //   反过来的话，首次打开时 MindFlowView 还没创建 → DocumentOpened 无人订阅，
            //   文档被丢掉；随后导航建出的空画布只剩默认的「中心主题」。
            //   现象正是：生成完自动打开只有中心主题，而资源管理器再双击一次就正常。
            _regionManager.RequestNavigate(ContentRegion, FlowViewName);
            OpenFromCore(map);
        });
    }

    private void OnOpenMindFlowFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            OnUi(() =>
            {
                _log.AddLog("MindModule", $"收到 OpenMindFlowFileEvent: {path}", "info");
                // OnOpen（资源管理器）总是先导航再 Publish；仅当 MindFlowView 不是活动视图时补导航
                bool active = false;
                try
                {
                    active = _regionManager.Regions[ContentRegion].ActiveViews
                        .Any(v => v.GetType().Name == "MindFlowView");
                }
                catch { /* 区域未就绪则照常导航 */ }
                if (!active) _regionManager.RequestNavigate(ContentRegion, FlowViewName);
                if (!OpenMindFlowFile(path))
                    _log.AddLog("MindModule", $"MindFlow 文件读取/校验失败（须为含 mfDoc 的 .mindflow.json 或 .md）: {path}", "warning");
            });
        }
        catch (Exception ex)
        {
            _log.AddLog("MindModule", $"处理 OpenMindFlowFileEvent 异常: {ex}", "error");
        }
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }

    // ══════════════════════════════════════════════════════
    // 打开 / 新建
    // ══════════════════════════════════════════════════════

    public void Open(MindDocument doc)
    {
        Current = doc;
        DocumentOpened?.Invoke(this, doc);
    }

    public void OpenFromCore(CoreMindMap map)
    {
        // 优先加载富格式（保留形状 / 布局 / 图标等 MindModule 专有信息）
        var rich = TryLoadRich(map.Id, map.ProductName, map.Version);
        Open(rich ?? MindJsonIO.FromCore(map));
    }

    public MindDocument BuildFromMarkdown(string markdown, string title)
        => MindMarkdownIO.Parse(markdown, title);

    public MindDocument CreateNew(string? title = null, MindLayoutType layout = MindLayoutType.MindMap)
    {
        var root = new MindNode
        {
            Text = title ?? "中心主题",
            Level = 0,
            Style = new MindNodeStyle
            {
                Fill = "#4F46E5",
                BorderColor = "#4F46E5",
                BorderThickness = 0,
                FontSize = 16,
                IsBold = true,
                CornerRadius = 12,
            },
        };

        var doc = new MindDocument
        {
            Title = title ?? "新建测试方案脑图",
            LayoutType = layout,
            Root = root,
        };
        doc.RebuildParentReferences();
        return doc;
    }

    // ══════════════════════════════════════════════════════
    // Agent 入口
    // ══════════════════════════════════════════════════════

    public async Task<string> GenerateAndOpenAsync(string title, string markdown)
    {
        if (string.IsNullOrWhiteSpace(title)) title = $"测试方案脑图_{DateTime.Now:yyMMdd_HHmm}";

        var doc = BuildFromMarkdown(markdown, title);
        doc.CreateBy = "AI";
        AttachProductContext(doc);

        Persist(doc);

        await OnUiAsync(() =>
        {
            Open(doc);

            // 通知其它模块（资源管理器高亮等）
            try { _ea.GetEvent<Core.Events.SelectMindMapEvent>().Publish(MindJsonIO.ToCore(doc)); }
            catch (Exception ex) { _log.AddLog("MindModule", $"广播脑图事件失败: {ex.Message}", "warning"); }

            _regionManager.RequestNavigate(ContentRegion, FlowViewName);
        }).ConfigureAwait(false);

        int branches = doc.Root?.Children.Count ?? 0;
        _log.AddLog("MindModule", $"已生成测试方案思维导图《{title}》，一级分支 {branches} 个。", "success");
        return $"已生成并打开思维导图《{title}》：共 {doc.NodeCount} 个主题节点，{branches} 个一级分支。";
    }

    public string BuildMindMapPrompt(string name, string testPlan)
    {
        const string fallback = """
# [TASK_MINDMAP]
## 生成测试方案思维导图
请根据提供的[测试方案]，提取并设计一个可直接指导执行的测试思维导图。

### [测试方案名称]:
{{Name}}

### [测试方案上下文]:
{{testPlan}}

### 要求:
1. 覆盖需求中的全部测试项，每项至少补充 2 个异常场景
2. 多维度覆盖：正常功能 / 异常健壮性 / 边界值 / 性能 / UI 交互
3. 使用 Markdown 标题与列表表达层级，只输出 Markdown
""";

        string template = fallback;
        try
        {
            if (_promptService != null)
            {
                var p = _promptService.GetPrompt("generation", "MINDMAP");
                if (!string.IsNullOrWhiteSpace(p)) template = p;
            }
        }
        catch
        {
            // 提示词缺失时使用内置兜底
        }

        return template.Replace("{{Name}}", name).Replace("{{testPlan}}", testPlan ?? "");
    }

    // ══════════════════════════════════════════════════════
    // 持久化
    // ══════════════════════════════════════════════════════

    public void SaveCurrent()
    {
        if (Current == null) return;
        Current.LastModifiedDate = DateTime.Now;
        Persist(Current);
        _log.AddLog("MindModule", $"脑图《{Current.Title}》已保存", "info");
    }

    private void Persist(MindDocument doc)
    {
        try
        {
            // 1) 标准格式（Core 模型）—— 与 TestStudio 其它模块互通
            _storage.SaveMindMap(MindJsonIO.ToCore(doc));

            // 2) 富格式 —— 保留形状 / 布局 / 图标等 MindModule 专有能力
            string folder = _storage.GetFolder(doc.ProductName, doc.Version, Core.Enums.FolderCategory.MindMaps);
            string richPath = Path.Combine(folder, $"{doc.Id}.testmind.json");
            File.WriteAllText(richPath, MindJsonIO.Serialize(doc));
            doc.FilePath = richPath;
        }
        catch (Exception ex)
        {
            _log.AddLog("MindModule", $"保存脑图失败: {ex.Message}", "warning");
        }
    }

    private MindDocument? TryLoadRich(string id, string? product, string? version)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            string folder = _storage.GetFolder(product, version, Core.Enums.FolderCategory.MindMaps);
            string richPath = Path.Combine(folder, $"{id}.testmind.json");
            if (!File.Exists(richPath)) return null;

            var doc = MindJsonIO.Deserialize(File.ReadAllText(richPath));
            if (doc?.Root != null)
            {
                doc.RebuildParentReferences();
                return doc;
            }
        }
        catch
        {
            // 富格式损坏则回退到标准格式
        }
        return null;
    }

    private void AttachProductContext(MindDocument doc)
    {
        try
        {
            var pm = _studio.CurrentProductModel;
            if (pm != null)
            {
                doc.ProductName = pm.ProductName;
                doc.Version = _studio.CurrentVersionModel?.VersionNumber
                              ?? pm.ActiveVersionModel?.VersionNumber ?? "";
            }
        }
        catch
        {
            // 无产品上下文时忽略
        }
    }

    // ══════════════════════════════════════════════════════
    // 导入 / 导出
    // ══════════════════════════════════════════════════════

    public async Task<MindDocument> ImportFileAsync(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string name = Path.GetFileName(path);

        if (name.EndsWith(".testmind.json", StringComparison.OrdinalIgnoreCase))
        {
            var doc = MindJsonIO.Deserialize(await File.ReadAllTextAsync(path))
                      ?? throw new InvalidDataException("无法解析 MindModule 文件");
            doc.RebuildParentReferences();
            return doc;
        }

        return ext switch
        {
            ".md" or ".markdown" or ".txt" => MindMarkdownIO.Parse(
                await File.ReadAllTextAsync(path), Path.GetFileNameWithoutExtension(path)),

            ".xmind" => await MindXMindIO.ImportAsync(path),

            ".json" => MindJsonIO.Deserialize(await File.ReadAllTextAsync(path))
                       ?? throw new InvalidDataException("无法解析 JSON 脑图"),

            _ => throw new NotSupportedException($"不支持的文件类型：{ext}"),
        };
    }

    public async Task ExportFileAsync(MindDocument doc, IList<MindNode> nodes,
        IList<MindEdge> edges, string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".md":
                await File.WriteAllTextAsync(path, MindMarkdownIO.Serialize(doc));
                break;
            case ".xmind":
                await MindXMindIO.ExportAsync(doc, path);
                break;
            case ".json":
                await File.WriteAllTextAsync(path, MindJsonIO.Serialize(doc));
                break;
            case ".svg":
                MindExportService.ExportSvg(doc, nodes, edges, path);
                break;
            case ".png":
                MindExportService.ExportPng(doc, nodes, edges, path);
                break;
            default:
                throw new NotSupportedException($"不支持的导出类型：{ext}");
        }
        _log.AddLog("MindModule", $"已导出脑图到 {path}", "info");
    }

    // ══════════════════════════════════════════════════════

    private static Task OnUiAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }
}
