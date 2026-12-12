using System.IO;
using Core.Helpers;
using System.Text;
using System.Text.Json;

namespace Core.Services;

/// <summary>
/// 旧数据根 → 新数据根的**一次性迁移**（2026-11-30）。
///
/// <para><b>为什么必须有这一步</b>：数据根默认值从 <c>&lt;exe&gt;\TestStudio</c> 改为
/// <c>%USERPROFILE%\TestStudio</c> 之后，老用户 machine 上的 <c>config.json</c>、
/// <c>chat_history.db</c>、工作区、WebView2 登录态都留在 bin 下面。只改默认路径 =
/// 用户开机后看到「配置全没了、历史全没了」，而程序**一切正常、一条错误都不报**
/// （新目录是空的，程序就按空配置跑）。</para>
///
/// <para><b>迁移纪律</b>（<c>docs/data-root-2026-11-30.md</c> §3）：</para>
/// <list type="number">
/// <item><b>只复制，不移动、不删除</b>旧目录。失败/回退时用户现场必须还在。</item>
/// <item><b>只复制用户可变数据</b>（白名单）。DefaultSkills / DefaultAgents / DefaultTemplates /
/// DefaultCase / AGENTS.md / SOP.md / Tools / web 是随产品发布的只读资产，跟着 exe 走，
/// 复制过来反而会压住后续版本升级。</item>
/// <item><b>不覆盖</b>目标已存在的同名文件。用户可以先把新目录准备好再启动。</item>
/// <item><b>目标已有用户数据 ⇒ 整体跳过</b>（<c>config.json</c> 或 <c>chat_history.db</c> 存在）。
/// 二次启动不会反复搬，也不会把旧数据盖到用户新调过的配置上。</item>
/// <item>任何一个文件失败都不中断其余项；失败清单进报告，末尾写一行汇总日志。</item>
/// </list>
/// </summary>
public static class DataRootMigration
{
    /// <summary>迁移标记（写在新数据根下）：内容只是记录「从哪来、搬了多少」，不参与判定。</summary>
    public const string MarkerFileName = "data-root-migration.json";

    /// <summary>汇总日志（写在新数据根 <c>logs/</c> 下，用户排障第一眼能看到）。</summary>
    public const string LogFileName = "data-root-migration.log";

    /// <summary>
    /// 允许迁移的**目录**（相对数据根，大小写不敏感）。刻意逐个列举而不是「除发行资产外全搬」——
    /// 白名单误漏的后果是「某项没搬过来」，会在报告的 <see cref="DataRootMigrationReport.NotMigratedEntries"/>
    /// 里显式列出；黑名单误判的后果是「把发行资产复制成用户副本」，那是静默的能力回退。
    /// </summary>
    private static readonly string[] UserDataDirectories =
    [
        "workspaces",           // 工作区 + 产品 + 版本 + 用例/方案/报告
        "skills",               // ★ 2026-12-07：用户级技能根（个人技能 + 个人装的 MCP 服务器，跨工作区生效）
        "soscaches",            // SoS 数据库与缓存
        "electricalprojects",   // 电气工程
        "components",           // 电气元件库
        "diagrams",             // 电气图导出
        "dwg2dxf",              // CAD 转换临时目录
        "packagecache",         // 部署包缓存
        "sessions",             // 聊天会话
        "chatmemory",           // 会话长期记忆
        "chatattachments",      // 聊天附件
        "pastedimages",         // 粘贴图片
        "recordings",           // 录屏
        "screenshots",          // 截图（历史写法有大小写两种）
        // ★ 2026-12-02：根级截图改名（Agent 取证 ≠ 版本级用例截图），旧名保留用于迁移
        "agent-screenshots",
        // ★ 2026-12-02：知识库源文档（原 Docs）。旧名也留着：老机器的知识库还在旧名下
        "docs",
        "knowledgebase",
        "downloads",            // 浏览器下载导出（PlaywrightTools 的 exportFilePath）
        "pandoc",               // PandocService 的 pandoc.exe（丢了 Word 导出直接不可用）
        "eval",                 // 用户自备的评测用例（<数据根>/eval/cases，控制台 /eval 读它）
        "pending-queue",        // 待发送消息队列（PendingQueueStore）
        "workflow-checkpoints", // 工作流断点（GenerationWorkflow）
        "logs",                 // 运行日志 / 审批配置 / 笔记 / 任务状态
        ".teststudio",          // ★ 2026-12-10：TUI 项目级审批白名单（approvals.json）
        "toolcalllogs",         // 工具调用日志
        "monitor",              // 监控历史
        "perf",                 // 性能基线
        "securityreports",      // 安全报告
        "story_analysis",       // 需求分析缓存
        // ★ 2026-12-08（G9）：文件历史（每次覆盖写前的自动留底）。
        //   漏登记的表现是"升级/换数据根后，AI 改坏的文件再也回退不了"——不报错，只是历史没了。
        "file-history",
        "docs",                 // 用户/产品文档产物
        "diagnostics",          // 诊断包
        "webview2_default_data",
        "webview2_playwright_data",
        "webview2_editor_data",
        // ★ 2026-12-10：企微机器人的幂等/配额/观测（wecom/seen.json、quota.json、turns.jsonl）。
        //   漏登记的后果：换数据根后幂等窗口丢失（重投的消息会被二次执行）。
        "wecom",
    ];

    /// <summary>
    /// 允许迁移的**文件**（相对数据根，大小写不敏感）。
    /// <para>★★★ 这份清单是**手写白名单**，必须与代码里实际写进数据根的条目保持同步 ——
    /// 漏一项的表现是"该功能配置/记录在升级后凭空消失"，且不报错。新增数据根文件时
    /// 请同时加到这里，并跑 <c>StudioTest.DataRootMigrationTests</c> 的清单一致性用例。</para>
    /// </summary>
    private static readonly string[] UserDataFiles =
    [
        "config.json",
        "treeconfig.json",
        "toolconfig.json",
        "promoptconfig.json",
        "activityconfig.json",
        "settings.json",
        "scheduled_tasks.json",
        "ssh-known-hosts.json",
        "chat_history.db",
        "quota.db",
        "a2a_tasks.db",                  // A2A 任务表（SqliteA2ATaskStore）
        "rag.db",
        "rag-index.json",
        "mcp_state.json",
        "automation-preferences.json",
        "autotest-memory.json",
        "agent-hooks.json",             // AgentHookEngine：hooks 规则
        "wecom.json",                   // ★ 2026-12-10：企微机器人凭证（BotID/Secret，敏感，不进 git）
        "agent-console-session.json",   // Agent 控制台：当前会话
        "agent-console-sessions.json",  // Agent 控制台：会话索引（与上一个不是同一个文件）
        "quick_phrases.json",           // 聊天快捷短语
        "session_state.json",           // 聊天会话状态（草稿/滚动锚点）
        "subagent-tasks.json",          // 子 Agent 任务快照
        "userinfo-memory.json",         // 用户长期记忆（丢了等于 Agent 忘了用户）
        "teststudio.md",
    ];

    /// <summary>
    /// 复制时必须跳过的文件名：WebView2 的进程锁由下一个进程重建，复制过去只会让新进程
    /// 以为「已有实例在跑」而直接失败。
    /// </summary>
    private static readonly string[] LockFileNames =
    [
        "singletonlock", "singletoncookie", "lockfile", "devtoolsactiveport",
    ];

    /// <summary>
    /// 白名单全量（目录 + 文件，都是数据根下的一级条目）。
    ///
    /// <para>开放出来是为了让回归测试能做「代码里出现的数据根条目 vs 白名单」的一致性比对 ——
    /// 这份清单是手工维护的，漏项的后果是升级后某个功能的配置/记录静默消失，
    /// 只能靠这种比对提前发现。</para>
    /// </summary>
    public static IReadOnlyCollection<string> KnownUserDataEntries
        => [.. UserDataDirectories, .. UserDataFiles];


    /// <summary>
    /// 早年写在**根目录**的诊断日志（2026-12-02 起两者都经 <c>AppLogFiles</c> 写进 <c>logs/</c>）。
    /// <para>根下若还有同名文件，那是旧版残留：推进 <c>logs/</c>（已在就归档），
    /// 否则"根目录只放 json/db"这条规则过一夜就会被日志破功。</para>
    /// </summary>
    private static readonly string[] LegacyRootLogNames =
    [
        "electrical_diag.log",
        "plc_comm_diag.log",
    ];

    /// <summary>
    /// 数据根**布局归一**（2026-12-02，永不抛）：把历史名字搬到现在的名字上。
    ///
    /// <para><b>为什么必须做</b>：改名只改代码是半截活 —— 老目录还在原地，程序按新名字
    /// 建一个空目录，用户看到的是"我的截图/知识库全没了"。所以启动时按
    /// <see cref="DataRoot.RenamedEntries"/> 搬一次，另外把根级 <c>ToolCallLogs</c>
    /// 并进 <c>logs/ToolCallLogs</c>（"日志全部放 logs"）。</para>
    ///
    /// <para><b>两个都在时不动</b>：那是用户自己建过同名目录，自动合并会吃掉其中一份。
    /// 只在返回的说明里点出来，让人工决定。</para>
    /// </summary>
    /// <returns>做了哪些事（给日志/排障用；空列表 = 无事可做）。</returns>
    public static IReadOnlyList<string> NormalizeLayout(string? root = null, Action<string>? log = null)
    {
        var notes = new List<string>();

        try
        {
            var target = Normalize(root ?? DataRoot.Resolve());
            if (!Directory.Exists(target)) return notes;

            // ① 改名（Screenshots → agent-screenshots / Docs → KnowledgeBase）
            foreach (var (oldName, newName) in DataRoot.RenamedEntries)
            {
                var oldDir = Path.Combine(target, oldName);
                var newDir = Path.Combine(target, newName);

                if (!Directory.Exists(oldDir)) continue;

                if (Directory.Exists(newDir))
                {
                    notes.Add($"{oldName} 与 {newName} 同时存在：未动（需人工合并）");
                    continue;
                }

                try
                {
                    Directory.Move(oldDir, newDir);
                    notes.Add($"{oldName} → {newName}");
                }
                catch (Exception ex)
                {
                    notes.Add($"{oldName} → {newName} 失败：{ex.Message}");
                }
            }

            // ② 根级 ToolCallLogs → logs/ToolCallLogs（同名不覆盖，搬空后删目录）
            var legacyToolLogs = Path.Combine(target, "ToolCallLogs");
            if (Directory.Exists(legacyToolLogs))
            {
                try
                {
                    var dest = Path.Combine(target, "logs", "ToolCallLogs");
                    Directory.CreateDirectory(dest);

                    int moved = 0, kept = 0;
                    foreach (var file in Directory.EnumerateFiles(legacyToolLogs).ToList())
                    {
                        var to = Path.Combine(dest, Path.GetFileName(file));
                        if (File.Exists(to)) { kept++; continue; }   // 同名不覆盖：logs 下那份更新

                        File.Move(file, to);
                        moved++;
                    }

                    if (!Directory.EnumerateFileSystemEntries(legacyToolLogs).Any())
                        Directory.Delete(legacyToolLogs);

                    notes.Add($"根级 ToolCallLogs 并入 logs/ToolCallLogs：搬 {moved} 个"
                              + (kept > 0 ? $"，{kept} 个同名保留在 logs 下" : ""));
                }
                catch (Exception ex)
                {
                    notes.Add($"ToolCallLogs 合并失败：{ex.Message}");
                }
            }

            // ③ 根级诊断日志收进 logs（这两个早已改写到 logs/，根下的是旧版残留）
            foreach (var name in LegacyRootLogNames)
            {
                var stray = Path.Combine(target, name);
                if (!File.Exists(stray)) continue;

                var live = Path.Combine(target, "logs", name);
                var archive = Path.Combine(target, "logs", "archive", "legacy-root", name);

                try
                {
                    if (File.Exists(live))
                    {
                        // logs 下已有现行版本 ⇒ 根下这份是旧版，归档而不是覆盖（可能内容更全）
                        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                        if (File.Exists(archive)) File.Delete(archive);
                        File.Move(stray, archive);
                        notes.Add($"根级 {name} 归档到 logs/archive/legacy-root（logs 下已有现行版本）");
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.Combine(target, "logs"));
                        File.Move(stray, live);
                        notes.Add($"根级 {name} 移入 logs/");
                    }
                }
                catch (Exception ex)
                {
                    notes.Add($"根级 {name} 归位失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            notes.Add($"布局归一失败：{ex.Message}");
        }

        foreach (var note in notes)
        {
            try { log?.Invoke(note); } catch { /* 日志不可用不影响归一 */ }
        }

        return notes;
    }

    /// <summary>
    /// 执行迁移。返回报告（永不抛：迁移是启动旁路，坏一个文件不该让产品起不来）。
    ///
    /// <para><paramref name="legacyRoot"/> 默认 = <see cref="DataRoot.InstallRoot"/>（老位置），
    /// <paramref name="targetRoot"/> 默认 = <see cref="DataRoot.Resolve"/>；
    /// <paramref name="fallbackRoot"/> 默认 = <c>%USERPROFILE%\TestStudio</c>，只在
    /// 「便携/自定义根还是空的」时作为反向补齐的来源（见方法内的同根分支）。</para>
    /// </summary>
    public static DataRootMigrationReport TryMigrate(
        string? legacyRoot = null,
        string? targetRoot = null,
        Action<string>? log = null,
        string? fallbackRoot = null)
    {
        string legacy = Normalize(legacyRoot ?? DataRoot.InstallRoot);
        string target = Normalize(targetRoot ?? DataRoot.Resolve());

        // ★ 2026-12-02：先归一布局（改名 + 根级日志并进 logs），再谈"搬数据"。
        //   顺序反了会把老名字的目录一起搬过来，搬完再改名等于白搬一遍。
        NormalizeLayout(target, log);

        var copied = new List<string>();
        var skipped = new List<string>();
        var failures = new List<string>();
        var notMigrated = new List<string>();
        int files = 0;
        long bytes = 0;

        try
        {
            // ★★★ 同根分支（便携模式：legacy == target == InstallRoot）。
            //   以前这里直接返回「无需迁移」，于是有一个静默丢数据的场景：
            //   用户原先用普通模式（数据在 %USERPROFILE%\TestStudio），后来在 exe 旁放了
            //   portable.txt ⇒ 数据根变成 exe 旁的空目录 ⇒ 配置/历史/工作区全部"消失"，
            //   而程序按空配置正常启动、一条错误都不报。
            //   现在：同根但本根没有用户数据时，反向把默认用户目录那份补过来（仍是只复制、不覆盖）。
            if (string.Equals(legacy, target, StringComparison.OrdinalIgnoreCase))
            {
                var home = Normalize(fallbackRoot ?? Path.Combine(DataRoot.UserProfile, "TestStudio"));
                var canPullBack = !string.Equals(home, target, StringComparison.OrdinalIgnoreCase)
                                  && !HasUserData(target)
                                  && Directory.Exists(home)
                                  && HasUserData(home);

                if (!canPullBack)
                    return Report(legacy, target, "旧位置与新数据根相同，无需迁移", false,
                        copied, skipped, failures, notMigrated, 0, 0, log);

                legacy = home; // 反向补齐：默认用户目录 → 便携/自定义根
            }

            if (!Directory.Exists(legacy))
                return Report(legacy, target, "旧位置不存在（全新安装）", false,
                    copied, skipped, failures, notMigrated, 0, 0, log);

            if (HasUserData(target))
                return Report(legacy, target, "新数据根已有用户数据，跳过迁移", false,
                    copied, skipped, failures, notMigrated, 0, 0, log);

            Directory.CreateDirectory(target);

            foreach (var entry in Directory.EnumerateFileSystemEntries(legacy))
            {
                var name = Path.GetFileName(entry);
                bool isDir = Directory.Exists(entry);

                if (!IsUserDataEntry(name, isDir))
                {
                    notMigrated.Add(name + (isDir ? "/" : ""));
                    continue;
                }

                if (isDir)
                {
                    var (f, b, failed) = CopyDirectory(entry, Path.Combine(target, name), skipped);
                    files += f; bytes += b;
                    failures.AddRange(failed);
                    copied.Add(name + "/");
                }
                else
                {
                    var dest = Path.Combine(target, name);
                    if (CopyFile(entry, dest, out var size, out var error))
                    {
                        if (size == 0 && File.Exists(dest) && IsSameLength(entry, dest)) skipped.Add(name);
                        else { files++; bytes += size; copied.Add(name); }
                    }
                    else if (error is null) skipped.Add(name);       // 目标已存在
                    else failures.Add($"{name} — {error}");
                }
            }

            WriteMarker(target, legacy, files, bytes);
        }
        catch (Exception ex)
        {
            failures.Add($"迁移过程异常：{ex.Message}");
        }

        return Report(legacy, target, null, files > 0, copied, skipped, failures, notMigrated, files, bytes, log);
    }

    private static DataRootMigrationReport Report(
        string legacy, string target, string? skipReason, bool migrated,
        List<string> copied, List<string> skipped, List<string> failures, List<string> notMigrated,
        int files, long bytes, Action<string>? log)
    {
        var report = new DataRootMigrationReport(
            legacy, target, migrated, skipReason, files, bytes,
            copied, skipped, notMigrated, failures);

        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {report.Summary}";
        log?.Invoke(line);

        // 只有"真的搬了"或"有失败"才落盘 —— 正常启动（旧位置不存在 / 已迁移过）不该每次
        // 都往日志里追加一行噪音，否则这个文件会变成"人人忽略"的东西。
        if (!migrated && failures.Count == 0) return report;

        // 迁移日志落在**新数据根**下：用户按文档去新目录看，第一眼就能确认"搬没搬、搬了多少"。
        try
        {
            var logDir = Path.Combine(target, "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, LogFileName), line + Environment.NewLine, new UTF8Encoding(false));
            foreach (var item in failures.Take(50))
                File.AppendAllText(Path.Combine(logDir, LogFileName),
                    $"    失败：{item}{Environment.NewLine}", new UTF8Encoding(false));
            if (notMigrated.Count > 0)
                File.AppendAllText(Path.Combine(logDir, LogFileName),
                    $"    未迁移（发行资产，按设计不搬）：{string.Join(", ", notMigrated.Take(30))}{Environment.NewLine}",
                    new UTF8Encoding(false));
        }
        catch
        {
            // 日志写不下去也不影响迁移结果本身
        }

        return report;
    }

    private static bool IsUserDataEntry(string name, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        if (isDirectory)
            return UserDataDirectories.Contains(name, StringComparer.OrdinalIgnoreCase);

        if (LockFileNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return false;
        if (UserDataFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;

        // 配置备份（config.json.bak-20261126）与 SQLite 旁路文件（-wal / -shm）跟着主文件走
        if (name.StartsWith("config.json.bak", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase)) return true;

        // Agent 控制台按会话落盘：agent-console-session-<id>.json（基名已在白名单里，
        // 但每个会话一个文件，不能逐个列举）
        if (name.StartsWith("agent-console-session-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    /// <summary>目标是否已经是"有用户数据的数据根"——有就整体不搬，避免盖掉用户新调过的配置。</summary>
    private static bool HasUserData(string target)
    {
        try
        {
            if (File.Exists(Path.Combine(target, "config.json"))) return true;
            if (File.Exists(Path.Combine(target, "chat_history.db"))) return true;
            return false;
        }
        catch
        {
            return true; // 判定不了就当成"有数据"，宁可不搬也不要盖
        }
    }

    private static (int Files, long Bytes, List<string> Failures) CopyDirectory(
        string source, string destination, List<string> skipped)
    {
        var failures = new List<string>();
        int files = 0;
        long bytes = 0;

        IEnumerable<string> all;
        try
        {
            all = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex)
        {
            failures.Add($"{Path.GetFileName(source)}/ — 枚举失败：{ex.Message}");
            return (0, 0, failures);
        }

        foreach (var file in all)
        {
            var rel = Path.GetRelativePath(source, file);
            if (LockFileNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase))
            {
                skipped.Add(rel);
                continue;
            }

            var dest = Path.Combine(destination, rel);
            if (CopyFile(file, dest, out var size, out var error))
            {
                if (size == 0 && File.Exists(dest) && IsSameLength(file, dest)) skipped.Add(rel);
                else { files++; bytes += size; }
            }
            else if (error is null) skipped.Add(rel);
            else failures.Add($"{Path.GetFileName(source)}/{rel} — {error}");
        }

        return (files, bytes, failures);
    }

    /// <summary>
    /// 复制单个文件。返回 true 表示写了（<paramref name="bytes"/> &gt; 0）；
    /// 目标已存在时返回 false 且 <paramref name="error"/> 为 null（＝跳过，不是失败）。
    /// </summary>
    private static bool CopyFile(string source, string destination, out long bytes, out string? error)
    {
        bytes = 0;
        error = null;

        try
        {
            if (File.Exists(destination)) return false;

            var dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var info = new FileInfo(source);
            File.Copy(source, destination, overwrite: false);
            try { File.SetLastWriteTimeUtc(destination, info.LastWriteTimeUtc); } catch { /* 时间戳失败无所谓 */ }

            bytes = info.Length;
            return true;
        }
        catch (IOException ex)
        {
            // 目标在这期间被别人建了＝跳过（正常并发）；否则是**源文件被占用/磁盘问题**，
            // 必须记为失败。
            // ★ 2026-11-30 审计：原来这里一律当"跳过"，于是 WebView2 正锁着的 Cookies、
            //   正在写的 chat_history.db-wal 被静默丢下 —— 报告里既不算失败也不提示，
            //   而第二次启动目标已有 config.json ⇒ 整体跳过 ⇒ 这些文件永远补不上。
            if (File.Exists(destination)) return false;
            error = ex.Message;
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsSameLength(string a, string b)
    {
        try { return new FileInfo(a).Length == new FileInfo(b).Length; }
        catch { return false; }
    }

    private static void WriteMarker(string target, string legacy, int files, long bytes)
    {
        try
        {
            var payload = new
            {
                migratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                legacyRoot = legacy,
                targetRoot = target,
                filesCopied = files,
                bytesCopied = bytes,
                note = "仅复制用户数据；旧目录原样保留，可随时回退（删除新目录即可）",
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            var path = Path.Combine(target, MarkerFileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // marker 只是记录，写不进去不影响迁移结果
        }
    }

    private static string Normalize(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

/// <summary>一次迁移的结果。见 <see cref="DataRootMigration.TryMigrate"/>。</summary>
public sealed record DataRootMigrationReport(
    string LegacyRoot,
    string TargetRoot,
    bool Migrated,
    string? SkipReason,
    int FilesCopied,
    long BytesCopied,
    IReadOnlyList<string> CopiedEntries,
    IReadOnlyList<string> SkippedEntries,
    IReadOnlyList<string> NotMigratedEntries,
    IReadOnlyList<string> Failures)
{
    public string Summary
    {
        get
        {
            if (SkipReason is not null)
                return $"数据根未迁移：{SkipReason}（旧 {LegacyRoot} → 新 {TargetRoot}）";

            return $"数据根已迁移 {FilesCopied} 个文件 / {BytesCopied / 1024.0 / 1024.0:F1} MB："
                 + $"{LegacyRoot} → {TargetRoot}"
                 + (Failures.Count > 0 ? $"；{Failures.Count} 项失败（旧目录仍完整，可手工补拷）" : "");
        }
    }
}
