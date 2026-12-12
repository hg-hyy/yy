using System.Text;

namespace Core.Services;

/// <summary>
/// 技能分发路径与判定口径（Tools 侧扫描与 Agent 侧加载共用，常量只在这里写一遍）。
///
/// <para>两棵根：<c>&lt;exe&gt;\TestStudio\DefaultSkills</c> = 随产品发布的<b>发行库</b>（只读引用，
/// 不再整包复制进工作区）；工作区 <c>Templates/SkillTemplates</c> = <b>overlay</b>（用户自建或本地改过的技能）。
/// 同名时 overlay 压住发行库，与 Qoder 的「用户级 + 项目级技能目录叠加」同构。</para>
/// </summary>
public static class SkillPaths
{
    /// <summary>
    /// 发行库目录名。**注意**：它在 <see cref="DataRoot.InstallRoot"/>（跟 exe 走），
    /// 不是可变数据根 <see cref="DataRoot.Resolve"/>（2026-11-30 起默认 <c>%USERPROFILE%\TestStudio</c>）。
    /// </summary>
    public const string ReleaseFolderName = "DefaultSkills";

    /// <summary>overlay 副本的基线戳：记录装载时的内置版本与每个文件的哈希，用于判定「用户改过」。</summary>
    public const string BaselineFileName = ".skill-baseline.json";

    /// <summary>被判定为「未改动的旧镜像」后，工作区整包副本挪到这里（可回滚，不删）。</summary>
    public const string LegacyFolderName = "_legacy";

    /// <summary>发行库根（随构建产物发布，产品升级即技能升级）。</summary>
    public static string ReleaseRoot
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", ReleaseFolderName);

    /// <summary>
    /// 用户级（个人）技能根目录名（2026-12-07）：<c>&lt;数据根&gt;\skills</c>。
    ///
    /// <para><b>为什么要有这一层</b>：工作区 overlay 是"某个项目专用"，发行库是"随产品走的只读内置"，
    /// 中间缺了一层"我这个人的技能/我自己装的 MCP 服务器" —— 换一个工作区就全看不见了。
    /// 用户级根补上这一层，语义与 Claude Code 的 <c>~/.claude/skills</c> 对齐：
    /// 跨工作区生效、可以被用户随手放（一个目录一个技能，或顶层直接丢 <c>*.json</c> / <c>*.md</c>）。</para>
    ///
    /// <para><b>默认落点</b>：数据根默认 <c>%USERPROFILE%\TestStudio</c> ⇒
    /// <c>%USERPROFILE%\TestStudio\skills\</c>。跟 <see cref="DataRoot.Resolve"/> 走（<c>--data-root</c>/
    /// 便携模式/环境变量都一致），别另算一份。</para>
    /// </summary>
    public const string UserFolderName = "skills";

    /// <summary>用户级技能根（个人技能 + 个人安装的 MCP 服务器）。</summary>
    public static string UserRoot => Path.Combine(DataRoot.Resolve(), UserFolderName);

    /// <summary>路径是否落在用户级技能根里（UI 写回/删除要据此判断"该写哪一份"）。</summary>
    public static bool IsInUserRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var root = UserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>目录是否落在发行库里（只读引用，写操作要拒绝）。</summary>
    public static bool IsInReleaseRoot(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        var root = ReleaseRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 电气/自控域判定。自控模式白名单 / 测试模式黑名单共用这一份关键词表
    /// （原先散在 SkillService、SkillLibraryContextProvider、AgentFactory 三处，改一处漏两处）。
    /// </summary>
    public static bool IsControlDomain(string? name, string? description)
    {
        var text = $"{name} {description}";
        return text.Contains("electrical", StringComparison.OrdinalIgnoreCase)
            || text.Contains("电气", StringComparison.Ordinal)
            || text.Contains("plc", StringComparison.OrdinalIgnoreCase)
            || text.Contains("自控", StringComparison.Ordinal);
    }

    /// <summary>稳定短哈希（sha256 前 16 位十六进制），用于基线比对。</summary>
    public static string HashFile(string filePath)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = sha.ComputeHash(fs);
        var sb = new StringBuilder(16);
        for (var i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }
}
