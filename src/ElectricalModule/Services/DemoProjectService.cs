using Core.Models;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shared.Services;
using Core.Services;

/// <summary>
/// ★★ 内置演示项目（Demo Project）的播种与保活服务。
///
/// 设计目标（用户需求）：
///   · 内置   —— 随程序发布，首次运行自动出现在项目树里，无需用户手工新建；
///   · 无法删除 —— 工作区里永远有它（关闭 = 归档，不从工作区移除）；
///                 万一工作区被清空/损坏，下次启动会用内置模板重新播种；
///   · 可以修改 —— 它就是普通项目，画图 / 改名 / 增删页都会照常落盘并被保活逻辑尊重；
///   · 可以关闭 —— 关闭后变成树上的灰色「📦（已关闭）」节点，右键「重新打开」即恢复；
///   · 保持最新 —— 内置模板更新后，**用户没动过**的工作区副本会被自动刷新成最新模板
///                 （内容指纹判据，见 <see cref="ComputeContentHash"/> / <see cref="TryRefreshFromUpdatedTemplate"/>），
///                 改过的副本原样保留。修复「工作区副本遮蔽新模板 → 重跑生成器后应用仍显示旧演示」。
///
/// 数据来源（每个模板独立，优先级从高到低）：
///   1) 工作区里已有同 Id 的 IsBuiltIn 项目   → 保留用户的全部修改（指纹未变时自动升级到最新模板）；
///   2) &lt;exe&gt;/ElectricalProjects/&lt;项目名&gt;.elecproj 存在 → 从它恢复（用户曾经关闭/导出过的副本）；
///   3) 内置模板（嵌入资源 *.elecproj）       → 播种一份全新的演示工程。
///
/// 模板清单见 <see cref="Templates"/>：
///   · DemoProject.elecproj             「演示项目（内置）」        PLC 恒压供水控制系统
///   · DemoProjectReversing.elecproj    「电机正反转演示（内置）」  三相电机正反转控制
///
/// 模板由 tools/build-demo-project.mjs / build-demo-project-reversing.mjs 用**真实前端**
/// （headless Chrome）逐页生成，与手工绘图的产物逐字节同源；改动演示内容请重跑对应脚本，
/// 不要手改 .elecproj。产物随仓库 git 管理（src/ElectricalModule/Resources/），
/// 重跑后必须提交（tools/verify-demo-in-sync.mjs 守着「已提交 = 最新」）。
/// </summary>
public static class DemoProjectService
{
    /// <summary>第一个内置演示项目的固定名称（也是关闭归档时的 .elecproj 文件名）。</summary>
    public const string BuiltInProjectName = "演示项目（内置）";

    /// <summary>
    /// 内置模板描述：名称 / 嵌入资源逻辑名 / 落盘缓存名 / 固定 Id。
    /// ★ Id 必须与生成脚本写进 .elecproj 的 Id 逐字一致 —— 工作区匹配、关闭快照恢复都靠它。
    /// </summary>
    private sealed class DemoTemplate
    {
        public required string Name { get; init; }
        public required string ResourceName { get; init; }
        public required string CacheFileName { get; init; }
        public required string FixedId { get; init; }
    }

    /// <summary>内置模板清单（顺序 = 播种后在工作区里的自上而下顺序）。</summary>
    private static readonly DemoTemplate[] Templates = new[]
    {
        new DemoTemplate
        {
            Name = "演示项目（内置）",
            ResourceName = "ElectricalModule.Resources.DemoProject.elecproj",
            CacheFileName = "DemoProject.template.elecproj",
            FixedId = "demoproject00000000000000000001",
        },
        new DemoTemplate
        {
            Name = "电机正反转演示（内置）",
            ResourceName = "ElectricalModule.Resources.DemoProjectReversing.elecproj",
            CacheFileName = "DemoProjectReversing.template.elecproj",
            FixedId = "demoprojectrev0000000000000002",
        },
    };

    /// <summary>内置模板落盘缓存目录（首次播种时写出，便于用户/脚本查看与替换）。
    /// ★ 放在 _templates 子目录：LoadWorkspace 扫描根下项目文件夹时会跳过下划线开头的目录。</summary>
    private static string TemplateDir => ProjectWorkspaceService.TemplateDir;

    /// <summary>
    /// 确保工作区里有**每一个**内置演示项目（缺谁补缺、旧而未改的自动升级）。
    ///   返回 true 表示本次真的播种/恢复/刷新了至少一个（调用方据此决定是否落盘 / 刷新项目树）。
    /// </summary>
    public static bool EnsureSeeded(ObservableCollection<ElectricalProjectModel> workspace)
    {
        try
        {
            var seeded = false;
            var insertAt = 0;
            foreach (var tpl in Templates)
            {
                // 1) 工作区里已经有这一份 → 尊重用户的一切修改（指纹未变时自动升级到最新模板）
                //    ★ 判据用固定 Id（改名也不失联），兼容旧数据的空 Id 退化到按名字认。
                var existing = workspace.FirstOrDefault(p =>
                    string.Equals(p.Id, tpl.FixedId, StringComparison.OrdinalIgnoreCase)
                    || (p.IsBuiltIn && string.Equals(p.ProjectName, tpl.Name, StringComparison.Ordinal)));
                if (existing != null)
                {
                    // 名字被改过也认（Id 是唯一判据），但兜底修正空名
                    if (string.IsNullOrWhiteSpace(existing.ProjectName)) existing.ProjectName = tpl.Name;
                    // ★ 保活升级：内置模板已更新且本副本自播种后未被改动 → 自动刷新成最新模板
                    if (TryRefreshFromUpdatedTemplate(existing, tpl)) seeded = true;
                    continue;
                }

                // 2) 用户曾经「关闭」过 → 优先从它的独立快照恢复（保住改动）
                //    ★ 只认本模板的那一份（按固定 Id 匹配，其次按名字）——
                //      两个演示工程并存时不能"随便抓一份最近的"。
                ElectricalProjectModel? demo = TryLoadArchivedCopy(tpl);

                // 3) 退回到随程序内置的模板
                demo ??= LoadTemplate(tpl);
                if (demo == null)
                {
                    LogService.Instance.AddLog("DemoProjectService",
                        $"[演示项目] 内置模板缺失，跳过播种「{tpl.Name}」（请重跑 tools/build-demo-project*.mjs 重新生成）", "warning");
                    continue;
                }

                demo.IsBuiltIn = true;
                demo.IsClosed = false;
                if (string.IsNullOrWhiteSpace(demo.ProjectName)) demo.ProjectName = tpl.Name;
                if (string.IsNullOrWhiteSpace(demo.Id)) demo.Id = tpl.FixedId;

                // 给每页兜底 Id（防止模板被手工编辑后出现空 Id → Tab 无法稳定还原）
                foreach (var page in demo.Pages)
                {
                    if (string.IsNullOrWhiteSpace(page.Id)) page.Id = Guid.NewGuid().ToString("N");
                }

                // ★ 记下「播种时内容指纹」：这是后续「自动刷新 vs 保留用户修改」判据的基线。
                //   来自模板 → 基线与模板一致，模板更新后若用户没动过就会被刷新；
                //   来自关闭快照 → 基线就是快照本身，之后的任何改动都算用户修改（快照里的编辑不会被冲掉）。
                demo.BuiltInTemplateHash = ComputeContentHash(demo);

                // 排到最前，用户打开工作台第一眼就能看到演示工程（多个时保持清单顺序相邻）
                if (insertAt >= workspace.Count) workspace.Add(demo);
                else workspace.Insert(insertAt, demo);
                insertAt++;

                LogService.Instance.AddLog("DemoProjectService",
                    $"[演示项目] 已播种内置演示项目「{demo.ProjectName}」（{demo.Pages.Count} 页图纸）", "success");
                seeded = true;
            }
            return seeded;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DemoProjectService", $"[演示项目] 播种失败: {ex.Message}", "error");
            return false;
        }
    }

    /// <summary>
    /// 「保活升级」：内置模板更新后，把工作区里**自播种后未被用户改动**的旧副本
    /// 自动刷新成最新模板。判据 = 内容指纹（<see cref="ComputeContentHash"/>）：
    ///   · 副本的播种指纹 == 最新模板指纹                       → 已是最新，什么都不做；
    ///   · 播种指纹为 null（旧数据，未曾指纹化）                 → 无法判定，保守不动 + 提示重置脚本；
    ///   · 副本当前内容指纹 != 播种指纹                          → 用户改过（画图/改名/增删页…），原样保留；
    ///   · 其余（播种指纹旧了，但内容仍与播种时一致 = 用户没动过） → 备份旧文件后整体换成最新模板。
    /// 返回 true 表示发生了刷新（调用方据此落盘）。
    /// </summary>
    private static bool TryRefreshFromUpdatedTemplate(ElectricalProjectModel existing, DemoTemplate tpl)
    {
        try
        {
            if (string.IsNullOrEmpty(existing.BuiltInTemplateHash))
            {
                // 旧版本播种的副本：没有基线指纹，无法证明"用户没动过"——不冒险覆盖，
                // 指路重置脚本（会先备份再挪走，下次启动从最新内嵌模板重新播种）。
                LogService.Instance.AddLog("DemoProjectService",
                    $"[演示项目] 「{tpl.Name}」是旧版本副本（无模板指纹），跳过自动升级；" +
                    "如无需保留改动，运行 tools/reset-demo-workspace.sh 后重启即可刷新", "warning");
                return false;
            }

            var fresh = LoadTemplate(tpl);
            if (fresh == null) return false;
            var freshHash = ComputeContentHash(fresh);
            if (string.Equals(existing.BuiltInTemplateHash, freshHash, StringComparison.OrdinalIgnoreCase))
                return false;   // 与当前内置模板同代，无需动作

            // 模板确实更新了 → 看用户有没有动过这份副本
            if (!string.Equals(ComputeContentHash(existing), existing.BuiltInTemplateHash, StringComparison.OrdinalIgnoreCase))
            {
                LogService.Instance.AddLog("DemoProjectService",
                    $"[演示项目] 「{tpl.Name}」已被修改，保留当前版本；内置模板有更新，" +
                    "如需重置请运行 tools/reset-demo-workspace.sh（会先备份）", "notice");
                return false;
            }

            // 用户没动过 → 备份旧副本，整体换成最新模板
            BackupProjectBeforeUpgrade(existing);
            ReplaceWithTemplate(existing, fresh);
            existing.BuiltInTemplateHash = freshHash;
            existing.IsBuiltIn = true;
            existing.IsClosed = false;
            LogService.Instance.AddLog("DemoProjectService",
                $"[演示项目] 内置模板已更新，「{tpl.Name}」自动刷新为最新版" +
                $"（{existing.Pages.Count} 页；旧副本备份于 ElectricalProjects/_backup_templateupgrade_*）", "success");
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DemoProjectService", $"[演示项目] 自动刷新失败: {ex.Message}", "warning");
            return false;
        }
    }

    /// <summary>刷新前把旧副本原件复印到 ElectricalProjects/_backup_templateupgrade_&lt;时间戳&gt;/（下划线开头，扫描跳过）。</summary>
    private static void BackupProjectBeforeUpgrade(ElectricalProjectModel project)
    {
        var src = project.ProjectFilePath;
        if (string.IsNullOrEmpty(src) || !File.Exists(src))
            src = ProjectWorkspaceService.ProjectFilePath(project.ProjectName);
        if (!File.Exists(src)) return;

        var root = Path.GetDirectoryName(ProjectWorkspaceService.TemplateDir)!;   // = ElectricalProjects
        var backupDir = Path.Combine(root, "_backup_templateupgrade_" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(backupDir);
        File.Copy(src, Path.Combine(backupDir, Path.GetFileName(src)), overwrite: true);
    }

    /// <summary>用最新模板的内容整体替换工作区副本（页 / 结构标识符 / 项目属性 / 设备库）。</summary>
    private static void ReplaceWithTemplate(ElectricalProjectModel existing, ElectricalProjectModel fresh)
    {
        existing.ProjectName = fresh.ProjectName;
        existing.Pages = fresh.Pages;   // ObservableCollection 有 setter（BindableBase）
        existing.StructureManager = fresh.StructureManager;

        existing.ProjectProperties.Clear();   // get-only 集合：清空重填
        foreach (var row in fresh.ProjectProperties) existing.ProjectProperties.Add(row);

        existing.DeviceDefinitions.Clear();
        foreach (var d in fresh.DeviceDefinitions) existing.DeviceDefinitions.Add(d);
    }

    /// <summary>
    /// 计算工程「内容指纹」SHA-256（十六进制）。语义 = 播种/刷新判据的基线：
    ///   · 覆盖：项目 Id / 名称、每页的图纸属性与 JsonContent（解析后规范化，格式差异不影响）、
    ///     结构标识符体系、项目属性行；
    ///   · 刻意排除：应用侧附加/易变字段（ProjectFilePath 绝对路径、IsDirty / IsClosed / IsExpanded、
    ///     FullPagePath 计算属性、Metadata 里的 createTime/updateTime、DeviceDefinitions 运行时水合、
    ///     每页 Id）—— 它们变化不代表"用户改了演示"。
    ///   · 用户画图 / 改名 / 增删页 / 改属性 → 指纹变化 → 自动刷新让位、保留用户版本。
    /// </summary>
    public static string ComputeContentHash(ElectricalProjectModel project)
    {
        var payload = new
        {
            project.Id,
            project.ProjectName,
            Pages = project.Pages.Select(pg => new
            {
                pg.Title,
                pg.SheetKind,
                Json = CanonicalizeJson(pg.JsonContent),
                pg.HigherLevel,
                pg.Location,
                pg.DocType,
                pg.PageIndex,
                pg.PageType,
                pg.PageDescription,
                pg.FrameName,
                pg.Scale,
                pg.GridSize,
                pg.Industry,
                pg.TableFormName,
                pg.TableFormFile
            }),
            Structure = project.StructureManager,
            Properties = project.ProjectProperties.Select(r => new
            {
                r.Name, r.Value, r.Options, r.IsReadOnly, r.EditorType
            })
        };
        var json = JsonSerializer.Serialize(payload);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    /// <summary>把图纸 JSON 文本规范化（键序排序 + 去格式）后再参与指纹计算；解析失败则原样参与。</summary>
    private static string CanonicalizeJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var sb = new StringBuilder();
            WriteCanonical(doc.RootElement, sb);
            return sb.ToString();
        }
        catch
        {
            return raw;
        }
    }

    /// <summary>递归写出规范化 JSON：对象键按序排列、数组保序、标点走 JSON 转义。</summary>
    private static void WriteCanonical(JsonElement e, StringBuilder sb)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var prop in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('"').Append(prop.Name).Append("\":");
                    WriteCanonical(prop.Value, sb);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var firstItem = true;
                foreach (var item in e.EnumerateArray())
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    WriteCanonical(item, sb);
                }
                sb.Append(']');
                break;
            case JsonValueKind.String:
                sb.Append(JsonSerializer.Serialize(e.GetString()));
                break;
            default:
                sb.Append(e.GetRawText());
                break;
        }
    }

    /// <summary>
    /// 在 ElectricalProjects 下寻找指定模板的「关闭快照」。
    ///   判据是内容里的固定 Id（内置项目允许改名，只认文件名会在改名后失联）；
    ///   旧数据没有该 Id 时退化到按项目名匹配。同名/多份时取最近写入的一份。
    ///   ★ 新布局（每项目独立文件夹）：扫 _closed 归档目录；兼容旧布局散在根下的 *.elecproj。
    /// </summary>
    private static ElectricalProjectModel? TryLoadArchivedCopy(DemoTemplate tpl)
    {
        try
        {
            var root = Path.GetDirectoryName(ProjectWorkspaceService.TemplateDir)!;   // = ElectricalProjects
            if (!Directory.Exists(root)) return null;

            // 根下散落文件（旧布局遗留）+ _closed 归档目录里的项目文件夹
            var candidates = new List<string>();
            candidates.AddRange(Directory.GetFiles(root, "*.elecproj"));
            var closedDir = ProjectWorkspaceService.ClosedDir;
            if (Directory.Exists(closedDir))
            {
                candidates.AddRange(Directory.GetFiles(closedDir, "*.elecproj", SearchOption.AllDirectories));
            }
            candidates = candidates.OrderByDescending(File.GetLastWriteTimeUtc).ToList();

            foreach (var f in candidates)
            {
                // 模板缓存本身不算"关闭快照"
                if (string.Equals(Path.GetFileName(f), tpl.CacheFileName, StringComparison.OrdinalIgnoreCase)) continue;
                // 跳过 _templates 目录内的任何文件
                if (f.StartsWith(ProjectWorkspaceService.TemplateDir, StringComparison.OrdinalIgnoreCase)) continue;
                ElectricalProjectModel? m;
                try { m = ProjectWorkspaceService.TryDeserializeProject(File.ReadAllText(f)); }
                catch { continue; }
                if (m == null || !m.IsBuiltIn) continue;
                var byId = string.Equals(m.Id, tpl.FixedId, StringComparison.OrdinalIgnoreCase);
                var byName = string.Equals(m.ProjectName, tpl.Name, StringComparison.Ordinal);
                if (!byId && !byName) continue;
                m.ProjectFilePath = f;
                LogService.Instance.AddLog("DemoProjectService",
                    $"[演示项目] 已从关闭快照恢复: {f}", "notice");
                return m;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DemoProjectService", $"[演示项目] 扫描关闭快照失败: {ex.Message}", "warning");
        }
        return null;
    }

    /// <summary>读取内置模板：优先读缓存文件（便于现场替换），否则读嵌入资源。</summary>
    private static ElectricalProjectModel? LoadTemplate(DemoTemplate tpl)
    {
        var cachePath = Path.Combine(TemplateDir, tpl.CacheFileName);
        try
        {
            if (File.Exists(cachePath))
            {
                var cached = ProjectWorkspaceService.TryDeserializeProject(File.ReadAllText(cachePath));
                if (cached != null) return cached;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DemoProjectService", $"[演示项目] 模板缓存读取失败: {ex.Message}", "warning");
        }

        try
        {
            var asm = typeof(DemoProjectService).Assembly;
            using var stream = asm.GetManifestResourceStream(tpl.ResourceName);
            if (stream == null)
            {
                LogService.Instance.AddLog("DemoProjectService",
                    $"[演示项目] 未找到嵌入资源 {tpl.ResourceName}", "warning");
                return null;
            }
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();

            // 顺手在 exe 旁缓存一份，方便用户查看/替换模板
            try
            {
                Directory.CreateDirectory(TemplateDir);
                File.WriteAllText(cachePath, json);
            }
            catch { /* 缓存失败不影响播种 */ }

            return ProjectWorkspaceService.TryDeserializeProject(json);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("DemoProjectService", $"[演示项目] 嵌入模板读取失败: {ex.Message}", "error");
            return null;
        }
    }
}
