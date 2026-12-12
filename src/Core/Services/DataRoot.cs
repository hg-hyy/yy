using System.IO;

namespace Core.Services;

/// <summary>
/// 数据根的**唯一真源**（2026-11-22；2026-11-30 拆成「发行资产根 / 可变数据根」两个概念）。
///
/// <para><b>为什么需要统一</b>：数据根原先在至少两个地方各自算了一遍 ——
/// <c>StorageService.AppDataRoot</c> 和 <c>AgentService.AppDataRoot</c>，两份都写死
/// <c>&lt;exe&gt;\TestStudio</c>。给宿主加了 <c>--data-root</c> 之后只改了前者，
/// 结果配置/工作区搬到 D:\TestStudioData，**聊天历史库仍留在 exe 旁边** ——
/// 用户按文档去数据根下找不到历史，而程序一切正常（这类问题不会报错）。</para>
///
/// <para><b>为什么还要拆两个根</b>（2026-11-30）：可变数据和发行资产是两种东西 ——</para>
/// <list type="bullet">
/// <item><see cref="InstallRoot"/> = <c>&lt;exe&gt;\TestStudio</c>：随构建产物发布的**只读资产**
/// （DefaultSkills / DefaultAgents / DefaultTemplates / DefaultCase / AGENTS.md / SOP.md / web / Tools）。
/// 它必须跟 exe 走：删 bin 重编时由 csproj 重新拷贝，产品升级即资产升级。</item>
/// <item><see cref="Resolve"/> = 默认 <c>%USERPROFILE%\TestStudio</c>：**可变用户数据**
/// （config.json / chat_history.db / Workspaces / WebView2 登录态 / SosCaches / logs …）。
/// 它不该埋在 <c>bin\Debug\net10.0-windows…</c> 下面 —— 用户找不到、Rebuild 不保护、
/// 产品运行时还会锁住输出目录让后续构建报 MSB3027。</item>
/// </list>
///
/// <para>★★★ <b>两者的边界必须在代码里显式表达</b>。历史上种子资产是写在
/// <c>AppDataRoot</c> 下的（<c>StorageService.DefaultTemplatesRoot</c> 就是这么算的），
/// 数据根一搬家，「播种默认模板/默认用例」就会去一个空目录里找源，**一条日志都不报**，
/// 用户只会看到"新装机器模板全空"。所以改数据根必须同时把这些调用点切成
/// <see cref="InstallRoot"/>，见 <c>docs/data-root-2026-11-30.md</c>。</para>
///
/// <para><b>解析优先级</b>：<see cref="Override"/>（宿主 <c>--data-root</c>）
/// → 环境变量 <see cref="DataRootEnvVar"/> → 便携模式（<see cref="IsPortable"/>）
/// → <c>%USERPROFILE%\TestStudio</c>。</para>
/// </summary>
public static class DataRoot
{
    /// <summary>
    /// 覆盖数据根（宿主 <c>--data-root</c>）。为空 ＝ 走 <see cref="Resolve"/> 的默认链。
    /// <para>★ 必须在任何存储/Agent 服务构造之前设置：它们构造时就会读路径。</para>
    /// </summary>
    public static string? Override { get; set; }

    /// <summary>
    /// 数据根环境变量（与 <c>--data-root</c> 同义，优先级低一档）。
    /// <para>给不想改快捷方式的场景用：<c>set TESTSTUDIO_DATA_ROOT=D:\TSData</c> 后直接启动。</para>
    /// </summary>
    public const string DataRootEnvVar = "TESTSTUDIO_DATA_ROOT";

    /// <summary>便携标记文件名（放在 exe 旁边；存在 ⇒ 数据仍写在 exe 旁）。</summary>
    public const string PortableMarkerName = "portable.txt";

    /// <summary>便携标记的第二个位置（放在 <c>&lt;exe&gt;\TestStudio\.portable</c>）。</summary>
    public const string PortableMarkerInInstall = ".portable";

    /// <summary>
    /// 发行/种子资产根：<c>&lt;exe&gt;\TestStudio</c>。**只读**，永远跟 exe 走。
    /// <para>DefaultSkills / DefaultAgents / DefaultTemplates / DefaultCase / AGENTS.md /
    /// SOP.md / web / Tools 都在这里，由 csproj 在 Build 时拷进来。</para>
    /// </summary>
    public static string InstallRoot => Path.Combine(AppContext.BaseDirectory, "TestStudio");

    // ── ★ 2026-12-02：两个改名（用户裁决"3、4 改名"）──────────────────────────
    //
    // ① Screenshots → agent-screenshots：根级那份是 **Agent 失败取证/流程截图**，
    //    而版本目录里的 Screenshots/ 是**用例执行截图** —— 同名不同义，最容易被当成"重复目录"删错。
    // ② Docs → KnowledgeBase：它其实是 **RAG 知识库的源文档**（docx/pdf 被索引进 rag.db），
    //    名字像"文档产物"，而真正的产物在 Workspaces/<产品>/<版本>/ 下。
    //
    // 改名必须**代码 + 磁盘 + 迁移**三处一起动：只改代码 ⇒ 老目录被忽略、新目录凭空重建（用户以为数据丢了）；
    // 只改磁盘 ⇒ 程序按老名字又建一个空的。所以这里给出常量，启动时由
    // DataRootMigration.NormalizeLayout 一次性搬过去。

    /// <summary>Agent 截图目录名（根级，区别于版本级 <c>Screenshots/</c>）。</summary>
    public const string AgentScreenshotsDirName = "agent-screenshots";

    /// <summary>知识库源文档目录名（RAG 索引的输入）。</summary>
    public const string KnowledgeBaseDirName = "KnowledgeBase";

    /// <summary>根级 Agent 截图目录（失败取证 / 流程截图）。</summary>
    public static string AgentScreenshots => Path.Combine(Resolve(), AgentScreenshotsDirName);

    /// <summary>知识库源文档目录（<c>rag.db</c> 的输入）。</summary>
    public static string KnowledgeBase => Path.Combine(Resolve(), KnowledgeBaseDirName);

    /// <summary>
    /// 数据根一级条目的**改名表**（旧名 → 新名）。
    /// <para>启动时 <c>DataRootMigration.NormalizeLayout</c> 按它搬一次；迁移白名单也要两个名字都认
    /// （老机器的数据还在旧名下，认不出来就等于丢）。</para>
    /// </summary>
    public static IReadOnlyDictionary<string, string> RenamedEntries { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Screenshots"] = AgentScreenshotsDirName,
            ["Docs"] = KnowledgeBaseDirName,
        };

    /// <summary>
    /// 默认的可变数据根（不含 Override / 环境变量）：便携模式 = <see cref="InstallRoot"/>，
    /// 否则 = <c>%USERPROFILE%\TestStudio</c>。
    /// </summary>
    public static string DefaultHome
        => IsPortable ? InstallRoot : Path.Combine(UserProfile, "TestStudio");

    private static bool? _portable;

    /// <summary>
    /// 便携模式：exe 旁有 <c>portable.txt</c>，或 <c>&lt;exe&gt;\TestStudio\.portable</c>。
    ///
    /// <para>「把整个目录拷走就能迁移」的既有需求靠它保留 —— 放一个空文件即可，
    /// 不需要命令行参数。**只探测一次**（启动时文件状态就定了），避免每次写日志都打两次
    /// <c>File.Exists</c>。</para>
    /// </summary>
    public static bool IsPortable => _portable ??= ProbePortable();

    /// <summary>当前用户主目录（<c>C:\Users\Administrator</c> 之类）。取不到时退回 exe 目录。</summary>
    public static string UserProfile
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile)) return profile;

            profile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (!string.IsNullOrWhiteSpace(profile)) return profile;

            return AppContext.BaseDirectory;
        }
    }

    /// <summary>解析后的绝对路径（不带尾部分隔符）。</summary>
    public static string Resolve()
    {
        if (!string.IsNullOrWhiteSpace(Override) && TryFullPath(Override) is { } overridden)
            return overridden;

        var env = Environment.GetEnvironmentVariable(DataRootEnvVar);
        if (!string.IsNullOrWhiteSpace(env) && TryFullPath(env) is { } fromEnv)
            return fromEnv;

        return Path.GetFullPath(DefaultHome);
    }

    /// <summary>当前是否走的是「数据根 ≠ 发行根」的分离布局。</summary>
    public static bool IsSplitLayout
        => !string.Equals(
            Resolve().TrimEnd(Path.DirectorySeparatorChar),
            InstallRoot.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>路径是否落在当前数据根内（回归测试用：所有写入都必须在根内）。</summary>
    public static bool IsUnder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var root = Resolve().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full;
        try { full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return false; }

        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>测试用：清掉便携探测缓存与 Override，让下一次 <see cref="Resolve"/> 重新判定。</summary>
    public static void ResetForTests()
    {
        Override = null;
        _portable = null;
    }

    private static bool ProbePortable()
    {
        try
        {
            return File.Exists(Path.Combine(AppContext.BaseDirectory, PortableMarkerName))
                || File.Exists(Path.Combine(InstallRoot, PortableMarkerInInstall));
        }
        catch
        {
            return false;
        }
    }

    private static string? TryFullPath(string raw)
    {
        try { return Path.GetFullPath(raw); }
        catch { return null; }
    }
}
