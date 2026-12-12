using Core.Models;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;

/// <summary>
/// ★ 电气工程工作区持久化（每项目独立文件夹，2026-10-18 用户需求重构）。
///
/// 磁盘布局（&lt;exe&gt;/TestStudio/ElectricalProjects/）：
///   &lt;项目名&gt;\&lt;项目名&gt;.elecproj     工程数据（ElectricalProjectModel，唯一权威）
///   &lt;项目名&gt;\&lt;项目名&gt;.json         工程状态（isClosed / isExpanded / lastOpened）
///   _templates\*.template.elecproj     内置演示模板缓存（不参与扫描）
///   _closed\&lt;项目名&gt;\                 已关闭的普通项目归档（不参与扫描，可「打开项目」找回）
///
/// ★ 不再有共享的 workspace.json —— 工作区列表 = 扫描根下项目文件夹。
///   旧版 workspace.json 首次启动时自动迁移（拆成各项目文件夹后备份为 .migrated.bak）。
/// ★ JsonOptions 与旧版一致（IncludeFields + 大小写不敏感），保证三种历史数据互通：
///   内置模板、关闭归档的项目文件、旧 workspace.json。
/// </summary>
public static class ProjectWorkspaceService
{
    // ★ 2026-10-28 路径铁律修正：用户数据统一放 {BaseDirectory}/TestStudio/ 下
    //   （与 WorkingMemoryService 的 TestStudio/ChatMemory、TestStudio/Sessions 同根）。
    //   旧路径 {BaseDirectory}/ElectricalProjects 缺 TestStudio/ 层 ⇒ 扫描不到用户放对位置
    //   的工程（铁律失效，用户报「内置项目为何只有 2 个」的根因）。
    // 测试与工具都从这里取路径，别再各自拼一遍 —— 2026-10-28 的层级变更就是这样漏掉了三个测试。
    public static readonly string WorkspaceDir =
        Path.Combine(Core.Services.DataRoot.Resolve(), "ElectricalProjects");

    /// <summary>内置演示模板缓存目录（DemoProjectService 写 *.template.elecproj）。</summary>
    public static string TemplateDir => Path.Combine(WorkspaceDir, "_templates");

    /// <summary>已关闭普通项目的归档目录（扫描时跳过）。</summary>
    public static string ClosedDir => Path.Combine(WorkspaceDir, "_closed");

    private static readonly string LegacyWorkspacePath = Path.Combine(WorkspaceDir, "workspace.json");

    // ★ 关键配置：允许读取私有字段与空值容错
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        IncludeFields = true
    };

    /// <summary>状态文件专用选项：camelCase（对外部工具/脚本友好，与 .elecproj 的 PascalCase 区分角色）。</summary>
    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // ================= 路径助手 =================

    /// <summary>项目文件夹：&lt;WorkspaceDir&gt;\&lt;项目名&gt;（项目名已做文件名净化）。</summary>
    public static string ProjectFolder(string projectName) =>
        Path.Combine(WorkspaceDir, SanitizeFileName(projectName));

    /// <summary>项目数据文件：&lt;项目文件夹&gt;\&lt;项目名&gt;.elecproj。</summary>
    public static string ProjectFilePath(string projectName) =>
        Path.Combine(ProjectFolder(projectName), SanitizeFileName(projectName) + ".elecproj");

    /// <summary>项目状态文件：&lt;项目文件夹&gt;\&lt;项目名&gt;.json。</summary>
    public static string ProjectStatePath(string projectName) =>
        Path.Combine(ProjectFolder(projectName), SanitizeFileName(projectName) + ".json");

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        return string.IsNullOrWhiteSpace(name) ? "project" : name;
    }

    // ================= 保存 =================

    /// <summary>
    /// 持久化整个工作区：每个项目写自己的文件夹（.elecproj 数据 + .json 状态）。
    /// 不再生成共享的 workspace.json。
    /// </summary>
    public static void SaveWorkspace(IEnumerable<ElectricalProjectModel> projects)
    {
        try
        {
            Directory.CreateDirectory(WorkspaceDir);
            var list = projects.ToList();
            foreach (var p in list)
            {
                SaveProjectFolder(p);
            }
            System.Diagnostics.Debug.WriteLine($"[工作区保存成功] 已按项目文件夹持久化 {list.Count} 个项目");
            LogService.Instance.AddLog("ProjectWorkspaceService",
                $"[工作区保存成功] 每项目独立文件夹，共 {list.Count} 个", "notice");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[工作区保存失败] {ex.Message}", "error");
        }
    }

    /// <summary>
    /// 把单个项目独立持久化成项目文件夹（*.elecproj + *.json 状态）——
    /// 「关闭项目」归档 / API 导入落盘都走这里。
    /// </summary>
    public static string SaveProjectFile(ElectricalProjectModel project)
    {
        try
        {
            SaveProjectFolder(project);
            var path = ProjectFilePath(project.ProjectName);
            project.ProjectFilePath = path;
            LogService.Instance.AddLog("ProjectWorkspaceService",
                $"[项目已保存] {project.ProjectName} -> {path}", "notice");
            return path;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[项目保存失败] {ex.Message}", "error");
            return string.Empty;
        }
    }

    /// <summary>写项目文件夹：数据 .elecproj + 状态 .json（状态是 UI 侧易变字段的权威来源）。</summary>
    /// <summary>
    /// ★ 2026-10-28 解析工程的落盘位置（文件夹 + 文件名主干）。
    ///   优先沿用 <see cref="ElectricalProjectModel.ProjectFilePath"/> 已指向的真实路径，
    ///   只有"路径为空 / 文件已不存在 / 父目录不是工作区根"时才按 ProjectName 推导。
    ///   目的：文件夹名、ProjectName、文件名三者即使不一致，也绝不新建第二份文件夹
    ///   （用户报「电气项目重复」的根因就是旧实现无条件按 ProjectName 推导）。
    /// </summary>
    private static (string Dir, string BaseName) ResolveProjectLocation(ElectricalProjectModel project)
    {
        var existing = project.ProjectFilePath;
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try
            {
                var full = Path.GetFullPath(existing);
                var folder = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    var parent = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var root = WorkspaceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(parent, root, StringComparison.OrdinalIgnoreCase))
                        return (folder, Path.GetFileNameWithoutExtension(full));
                }
            }
            catch { /* 路径非法就退回 ProjectName */ }
        }

        var name = SanitizeFileName(project.ProjectName);
        return (ProjectFolder(project.ProjectName), name);
    }

    private static void SaveProjectFolder(ElectricalProjectModel project)
    {
        // ★★ 2026-10-25 防"工程交叉污染"落盘的最后闸门：同一工程内页 Id 必须唯一。
        //   历史事故：同一 DiagramTabItem 实例被挂进两个工程的 Pages（RegisterTabToActiveProject
        //   无归属守卫），退出时 SaveWorkspace 把脏状态写进磁盘 —— 用户看到"同一页出现两份、
        //   两个工程打开同一份内容、删除互相影响"。在唯一的写盘 choke point 统一去重。
        var dropped = DeduplicatePages(project);

        // ★★ 2026-10-28 防「工程文件夹分裂」：优先沿用 ProjectFilePath 已指向的文件夹与文件名。
        //   历史事故（用户报「电气项目重复」）：内置工程文件夹名带「（内置）」而 ProjectName 不带，
        //   旧实现一律按 ProjectName 推导路径 ⇒ 保存时另建一个同名文件夹，
        //   项目树里同一工程出现两份（文件夹/ProjectName/文件名 三者不一致的必然结果）。
        //   现在：已有有效路径就原样沿用；只有全新工程才按 ProjectName 推导。
        var (dir, baseName) = ResolveProjectLocation(project);
        Directory.CreateDirectory(dir);

        // 同名项目重新激活（关闭归档后又打开/导入）→ 清掉 _closed 里的旧归档：
        // 一个项目不能同时"活跃"又"归档"，否则用户会在归档目录里翻到旧副本造成困惑。
        var staleClosed = Path.Combine(ClosedDir, SanitizeFileName(project.ProjectName));
        if (Directory.Exists(staleClosed))
        {
            try { Directory.Delete(staleClosed, recursive: true); } catch { /* 清不掉不影响主流程 */ }
        }

        var json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(Path.Combine(dir, baseName + ".elecproj"), json);

        if (dropped > 0)
            LogService.Instance.AddLog("ProjectWorkspaceService",
                $"[页去重] {project.ProjectName} 保存前清除 {dropped} 条重复页（同 Id 保留内容最长的一条）", "warning");

        // 回写文件路径：任何保存路径（SaveWorkspace / SaveProjectFile）后模型都指向自己的 .elecproj，
        // 避免 ProjectFilePath 停留在临时/失效路径上（2026-10-18 用户诉求的延伸）。
        project.ProjectFilePath = Path.Combine(dir, baseName + ".elecproj");

        var state = new ProjectStateFile
        {
            IsClosed = project.IsClosed,
            IsExpanded = project.IsExpanded,
            LastOpened = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        File.WriteAllText(Path.Combine(dir, baseName + ".json"),
            JsonSerializer.Serialize(state, StateJsonOptions));
    }

    /// <summary>
    /// 项目归档：把项目文件夹移到 _closed\&lt;项目名&gt;\（关闭普通项目用，
    /// 数据完整保留、扫描时不可见，「打开项目」选文件即找回）。
    /// </summary>
    public static bool ArchiveProjectFolder(string projectName)
    {
        try
        {
            var src = ProjectFolder(projectName);
            if (!Directory.Exists(src)) return false;
            var dst = Path.Combine(ClosedDir, SanitizeFileName(projectName));
            Directory.CreateDirectory(ClosedDir);
            if (Directory.Exists(dst)) Directory.Delete(dst, recursive: true);
            Directory.Move(src, dst);
            LogService.Instance.AddLog("ProjectWorkspaceService",
                $"[项目已归档] {projectName} -> {dst}", "notice");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[项目归档失败] {ex.Message}", "warning");
            return false;
        }
    }

    /// <summary>项目重命名后迁移文件夹（旧文件夹删除，内容随新名走）。</summary>
    public static bool RenameProjectFolder(string oldName, string newName)
    {
        try
        {
            var src = ProjectFolder(oldName);
            var dst = ProjectFolder(newName);
            if (!Directory.Exists(src)) return false;
            Directory.CreateDirectory(WorkspaceDir);
            if (Directory.Exists(dst)) Directory.Delete(dst, recursive: true);
            Directory.Move(src, dst);

            // 文件夹内两个文件同步改名（<旧名>.elecproj/.json → <新名>.elecproj/.json）
            var oldSafe = SanitizeFileName(oldName);
            var newSafe = SanitizeFileName(newName);
            foreach (var (oldExt, newExt) in new[] { (".elecproj", ".elecproj"), (".json", ".json") })
            {
                var oldFile = Path.Combine(dst, oldSafe + oldExt);
                var newFile = Path.Combine(dst, newSafe + newExt);
                if (File.Exists(oldFile) && !string.Equals(oldFile, newFile, StringComparison.OrdinalIgnoreCase))
                    File.Move(oldFile, newFile, overwrite: true);
            }
            LogService.Instance.AddLog("ProjectWorkspaceService",
                $"[项目文件夹已改名] {oldName} -> {newName}", "notice");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[项目文件夹改名失败] {ex.Message}", "warning");
            return false;
        }
    }

    // ================= 读取 =================

    /// <summary>
    /// ★ 把一份 *.elecproj / 工程 JSON 文本反序列化成项目对象。
    ///   与旧版共用同一套 JsonOptions（IncludeFields + 大小写不敏感），保证历史数据互通。
    /// </summary>
    public static ElectricalProjectModel? TryDeserializeProject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<ElectricalProjectModel>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[项目反序列化失败] {ex.Message}", "error");
            return null;
        }
    }

    /// <summary>
    /// ★ 2026-10-25 页 Id 去重（保存前 / 加载后 / 导入前都走它）：
    ///   同一工程内两条同 Id 页记录 = 交叉污染的磁盘形态（同一页出现两份、删除互相影响）。
    ///   保留"内容最长"的那条（活画布导出通常格数更多、体积更大；文件导入的旧副本更小），
    ///   其余丢弃。返回丢弃条数；0 = 无需处理。
    /// </summary>
    public static int DeduplicatePages(ElectricalProjectModel project)
    {
        if (project?.Pages == null || project.Pages.Count < 2) return 0;

        var best = new Dictionary<string, DiagramTabItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in project.Pages)
        {
            var id = page.Id ?? string.Empty;
            if (!best.TryGetValue(id, out var keep)) { best[id] = page; continue; }
            if ((page.JsonContent?.Length ?? 0) > (keep.JsonContent?.Length ?? 0)) best[id] = page;
        }

        var dropped = project.Pages.Count - best.Count;
        if (dropped <= 0) return 0;

        var kept = new HashSet<DiagramTabItem>(best.Values);
        project.Pages = new ObservableCollection<DiagramTabItem>(project.Pages.Where(kept.Contains));
        return dropped;
    }

    /// <summary>
    /// 加载工作区：扫描根下项目文件夹（跳过 _templates / _closed / 散落文件）。
    /// 首次运行若发现旧版 workspace.json，先迁移再扫描。
    /// ★ 2026-10-25 加载即自愈：页 Id 去重（同一工程内同 Id 只留内容最长的一条）。
    /// </summary>
    public static List<ElectricalProjectModel> LoadWorkspace()
    {
        try
        {
            MigrateLegacyWorkspaceIfNeeded();

            var list = new List<ElectricalProjectModel>();
            if (!Directory.Exists(WorkspaceDir)) return list;

            foreach (var dir in Directory.GetDirectories(WorkspaceDir))
            {
                var name = Path.GetFileName(dir);
                // 跳过内部目录（下划线开头 = 模板/归档）
                if (name.StartsWith("_", StringComparison.Ordinal)) continue;

                var elecproj = Path.Combine(dir, name + ".elecproj");
                if (!File.Exists(elecproj))
                {
                    // 兜底：文件夹里任意一个 .elecproj（防手工改名）
                    elecproj = Directory.GetFiles(dir, "*.elecproj").FirstOrDefault();
                    if (elecproj == null) continue;
                }

                var project = TryDeserializeProject(File.ReadAllText(elecproj));
                if (project == null) continue;

                // ★ 加载即自愈：页 Id 去重（历史脏数据修复，见 DeduplicatePages 注释）。
                //   ⚠ 不做"结构标识符归属清算"：用户页面的 Higher/Location/DocType 本就可以是
                //     工程 StructureManager 里没有的自定义代码（如 YBQ-PLC/MCC-01/EPS），
                //     按默认清单"校正"会误伤合法数据 —— 2026-10-25 评估后明确放弃该建议。
                var deduped = DeduplicatePages(project);
                if (deduped > 0)
                    LogService.Instance.AddLog("ProjectWorkspaceService",
                        $"[加载自愈] {project.ProjectName} 清掉 {deduped} 条重复页（同 Id 保留内容最长）", "warning");

                // 状态文件（isClosed/isExpanded 的权威来源）覆盖模型内同名字段
                var state = LoadProjectState(project.ProjectName);
                if (state != null)
                {
                    project.IsClosed = state.IsClosed;
                    project.IsExpanded = state.IsExpanded;
                }
                if (string.IsNullOrEmpty(project.ProjectFilePath))
                    project.ProjectFilePath = elecproj;

                list.Add(project);
            }

            if (list.Count > 0)
                LogService.Instance.AddLog("ProjectWorkspaceService",
                    $"[工作区加载成功] 按项目文件夹恢复 {list.Count} 个项目", "notice");
            return list;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[工作区加载失败] {ex.Message}", "error");
            return new List<ElectricalProjectModel>();
        }
    }

    /// <summary>读取项目状态文件（不存在/损坏返回 null，调用方用模型内默认值）。</summary>
    public static ProjectStateFile? LoadProjectState(string projectName)
    {
        try
        {
            var path = ProjectStatePath(projectName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<ProjectStateFile>(File.ReadAllText(path), StateJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    // ================= 旧版迁移 =================

    /// <summary>
    /// 旧版 workspace.json（所有项目挤在一个文件里）→ 拆成每项目文件夹，
    /// 原文件备份为 workspace.json.migrated.bak。
    /// ★ 幂等且不丢数据：即使旧构建在迁移后又写了一份新的 workspace.json
    ///   （用户回退用过旧版），也会再次迁移后覆盖备份，绝不跳过内容直接删。
    /// </summary>
    private static void MigrateLegacyWorkspaceIfNeeded()
    {
        try
        {
            if (!File.Exists(LegacyWorkspacePath)) return;

            var projects = JsonSerializer.Deserialize<List<ElectricalProjectModel>>(
                File.ReadAllText(LegacyWorkspacePath), JsonOptions) ?? new List<ElectricalProjectModel>();

            var migrated = 0;
            foreach (var p in projects)
            {
                if (p == null || p.Pages.Count == 0) continue;
                SaveProjectFolder(p);
                migrated++;
            }

            var backup = LegacyWorkspacePath + ".migrated.bak";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(LegacyWorkspacePath, backup);
            LogService.Instance.AddLog("ProjectWorkspaceService",
                $"[工作区迁移] 旧 workspace.json 已拆成 {migrated} 个项目文件夹，原文件备份为 {Path.GetFileName(backup)}", "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ProjectWorkspaceService", $"[工作区迁移失败] {ex.Message}", "warning");
        }
    }
}

/// <summary>
/// 项目状态文件（&lt;项目名&gt;.json）：随项目文件夹走的 UI 侧易变状态，
/// 替代旧版共享 workspace.json 里每个项目的那份状态。工程数据本身不在这里。
/// </summary>
public sealed class ProjectStateFile
{
    /// <summary>是否已关闭归档（树上显示灰色 📦 节点，右键「重新打开」恢复）。</summary>
    public bool IsClosed { get; set; }

    /// <summary>项目树节点是否展开。</summary>
    public bool IsExpanded { get; set; } = true;

    /// <summary>最后持久化时间（yyyy-MM-dd HH:mm:ss）。</summary>
    public string? LastOpened { get; set; }
}
