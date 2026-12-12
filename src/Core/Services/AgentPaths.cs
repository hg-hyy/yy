using System.Text;

namespace Core.Services;

/// <summary>
/// 子 Agent 定义的两棵根与判定口径（扫描侧与安装侧共用，常量只写一遍）。
///
/// <para>与 <see cref="SkillPaths"/> 同构：<c>&lt;exe&gt;\TestStudio\DefaultAgents</c>（发行资产根，不跟数据根走）
/// = 随产品发布的<b>发行库</b>（只读引用）；工作区 <c>Templates/AgentTemplates</c> =
/// <b>overlay</b>（用户自建或本地改过）。同名时 overlay 压住发行库。</para>
///
/// <para>一轮只解析一份定义：定义即权限清单（tools / shell），若允许两棵根各生效一份，
/// 同一轮对话里主 Agent 看到的工具集和子 Agent 实际拿到的会不是同一套。
/// 缓存按「两棵根的内容哈希」失效，<see cref="AgentRegistry"/> 在每个入口调用前刷新。</para>
/// </summary>
public static class AgentPaths
{
    /// <summary>发行库目录名（与 <see cref="SkillPaths.ReleaseFolderName"/> 同根）。</summary>
    public const string ReleaseFolderName = "DefaultAgents";

    /// <summary>overlay 副本的基线戳：记录装载时的内置版本与每个文件的哈希，用于判定「用户改过」。</summary>
    public const string BaselineFileName = ".agent-baseline.json";

    /// <summary>被判定为「未改动的旧镜像」后，工作区整包副本挪到这里（可回滚，不删）。</summary>
    public const string LegacyFolderName = "_legacy";

    /// <summary>发行库根（随构建产物发布，产品升级即 Agent 定义升级）。</summary>
    public static string ReleaseRoot
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", ReleaseFolderName);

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
    /// 目录内容指纹（相对路径 + 文件哈希，按路径排序后拼接）。
    /// 只取 <c>*.md</c>：Agent 定义就是 md，别的文件（临时导出、编辑器备份）不该让缓存失效。
    /// </summary>
    public static string ComputeContentHash(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return "empty";
        var full = Path.GetFullPath(dir);
        var sb = new StringBuilder();
        foreach (var file in Directory.GetFiles(full, "*.md", SearchOption.AllDirectories)
                     .Select(f => f.Substring(full.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(file).Append(':').Append(SkillPaths.HashFile(Path.Combine(full, file))).Append('\n');
        }
        return sb.Length == 0 ? "empty" : sb.ToString().TrimEnd('\n');
    }
}
