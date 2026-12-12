using Core.Enums;
using Core.Interfaces;
using Core.Services;
using Newtonsoft.Json;
using System.Text.RegularExpressions;

namespace Agent.Providers;

/// <summary>
/// 技能库助手：两棵根的解析 / SKILL.md frontmatter 解析 / 安装校验 / overlay 基线判定。
/// 供 SkillLibraryContextProvider（告知Agent技能库在哪）、SkillService（启动迁移）与
/// BuiltinTools 的安装类工具共用，保证"Agent 看到的"和"安装器认的"是同一套口径。
/// </summary>
public static class SkillLibrary
{
    /// <summary>技能名规范：kebab-case（与 plc-program / schematic-audit 一致）。</summary>
    private static readonly Regex NamePattern = new(@"^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.Compiled);

    /// <summary>技能来自哪棵根。</summary>
    public enum Origin
    {
        /// <summary>工作区 overlay：用户自建或本地改过，同名时压住内置技能。</summary>
        Overlay,
        /// <summary>用户级（个人）：<c>&lt;数据根&gt;\skills</c>，跨工作区生效。</summary>
        User,
        /// <summary>发行库：随产品发布，只读引用，不复制进工作区。</summary>
        Builtin,
    }

    public sealed record InstalledSkill
    {
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public string Directory { get; init; } = "";
        public bool HasScripts { get; init; }
        /// <summary>frontmatter version（缺省空 = 未标注版本）。</summary>
        public string Version { get; init; } = "";
        public Origin Source { get; init; } = Origin.Overlay;
        /// <summary>overlay 副本压住了同名内置技能（UI/上下文值得提示）。</summary>
        public bool ShadowsBuiltin { get; init; }
    }

    /// <summary>overlay 副本相对内置版本的状态判定结果。</summary>
    public enum OverlayState
    {
        /// <summary>与内置内容一致（或基线显示用户没改过）→ 可以让发行库直接接管。</summary>
        PristineMirror,
        /// <summary>用户改过（或无法证明没改过）→ 保留本地生效，不覆盖。</summary>
        Modified,
    }

    /// <summary>技能库根目录（工作区 Templates/SkillTemplates = overlay 层）。</summary>
    public static string ResolveRoot(IStorageService storage)
        => storage.GetFolder("", "", FolderCategory.SkillTemplates);

    /// <summary>
    /// 生效根（优先级顺序：工作区 overlay → 用户级 → 发行库）。目录不存在也要列出，调用侧自行判空。
    ///
    /// <para>★ 2026-12-07：中间加入用户级 <c>&lt;数据根&gt;\skills</c>。三棵根同构，
    /// 同名时先到先得：工作区（项目专用）压住用户级（个人），用户级压住发行库（内置）。
    /// 用户级根不存在时不列出 —— 老机器/老工作区行为一个字不变。</para>
    /// </summary>
    public static IReadOnlyList<string> ResolveRoots(IStorageService storage)
    {
        var roots = new List<string>();

        // ★ 2026-12-07：没有工作区时也要能列（用户级/发行库与工作区无关）。
        //   storage.GetFolder(SkillTemplates) 在无工作区时会抛 InvalidOperationException，
        //   所以先看 TemplatesPath —— 否则"没选工作区"就直接炸，用户级根永远列不出来。
        if (storage.TemplatesPath != null)
        {
            var ws = storage.GetFolder("", "", FolderCategory.SkillTemplates);
            if (!string.IsNullOrWhiteSpace(ws)) roots.Add(ws);
        }

        var user = Core.Services.SkillPaths.UserRoot;
        if (Directory.Exists(user) && !roots.Any(r => PathsEqual(r, user))) roots.Add(user);

        var release = SkillPaths.ReleaseRoot;
        if (Directory.Exists(release) && !roots.Any(r => PathsEqual(r, release))) roots.Add(release);
        return roots;
    }

    /// <summary>按根判定来源（顺序即优先级，不能按索引硬编码 —— 用户级根可能不存在）。</summary>
    private static Origin OriginOf(string root)
    {
        if (PathsEqual(root, SkillPaths.ReleaseRoot)) return Origin.Builtin;
        if (PathsEqual(root, Core.Services.SkillPaths.UserRoot)) return Origin.User;
        return Origin.Overlay;
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析 SKILL.md frontmatter（<c>---</c> 包裹的 name/description[/version]）。
    /// 框架（AgentSkillsProvider）与产品安装侧都要求 name/description，缺一不可。
    /// </summary>
    public static bool TryParseFrontmatter(string markdown, out string name, out string description)
        => TryParseFrontmatter(markdown, out name, out description, out _);

    public static bool TryParseFrontmatter(
        string markdown, out string name, out string description, out string version)
    {
        name = "";
        description = "";
        version = "";
        if (string.IsNullOrWhiteSpace(markdown)) return false;

        var m = Regex.Match(markdown, @"\A---\s*\n(.*?)\n---", RegexOptions.Singleline);
        if (!m.Success) return false;

        foreach (var line in m.Groups[1].Value.Split('\n'))
        {
            var kv = Regex.Match(line, @"^(name|description|version)\s*:\s*(.+)$");
            if (!kv.Success) continue;
            var value = kv.Groups[2].Value.Trim().Trim('"');
            switch (kv.Groups[1].Value)
            {
                case "name": name = value; break;
                case "description": description = value; break;
                case "version": version = value; break;
            }
        }
        return name.Length > 0 && description.Length > 0;
    }

    /// <summary>名称规范校验（同时防目录穿越）。</summary>
    public static string? ValidateName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "技能名不能为空（kebab-case，如 my-skill）。";
        var name = raw.Trim();
        if (name.Contains('/') || name.Contains('\\') || name.Contains(".."))
            return "技能名非法：不允许路径分隔符与 '..'。";
        if (!NamePattern.IsMatch(name))
            return $"技能名 [{name}] 不符合规范：只能用小写字母/数字/连字符（kebab-case），且不能以连字符开头或结尾。";
        return null;
    }

    /// <summary>
    /// 扫描生效根：每个含 SKILL.md 的子目录 = 一个文件型技能。
    /// 按根顺序先到先得 —— 工作区 overlay 压住同名内置技能，并标记 ShadowsBuiltin。
    /// </summary>
    public static List<InstalledSkill> ScanInstalled(IStorageService storage)
    {
        var byDir = new Dictionary<string, InstalledSkill>(StringComparer.OrdinalIgnoreCase);

        var roots = ResolveRoots(storage);
        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (!Directory.Exists(root)) continue;
            var origin = OriginOf(root);

            foreach (var dir in Directory.GetDirectories(root))
            {
                var dirName = Path.GetFileName(dir);
                if (dirName.StartsWith("_", StringComparison.Ordinal)) continue; // _legacy 等内部目录
                if (byDir.ContainsKey(dirName)) continue;                        // 先到先得：前一棵根已收
                if (!File.Exists(Path.Combine(dir, "SKILL.md"))) continue;

                string name = dirName, desc = "", ver = "";
                try
                {
                    TryParseFrontmatter(File.ReadAllText(Path.Combine(dir, "SKILL.md")), out name, out desc, out ver);
                }
                catch { /* 读取失败：目录名兜底 */ }

                byDir[dirName] = new InstalledSkill
                {
                    Name = string.IsNullOrWhiteSpace(name) ? dirName : name,
                    Description = desc,
                    Directory = dir,
                    HasScripts = Directory.Exists(Path.Combine(dir, "scripts")),
                    Version = ver,
                    Source = origin,
                };
            }
        }

        // 标记「生效的那份压住了同名内置技能」= 卸载/删除它即可回落到内置版本
        var release = SkillPaths.ReleaseRoot;
        return byDir.Values
            .Select(s => s.Source != Origin.Builtin && File.Exists(Path.Combine(release, Path.GetFileName(s.Directory), "SKILL.md"))
                ? s with { ShadowsBuiltin = true }
                : s)
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>发行库里同名技能是否存在（存在 = 卸载 overlay 副本后能回落到内置版本）。</summary>
    public static bool HasBuiltinCounterpart(string skillName)
        => File.Exists(Path.Combine(SkillPaths.ReleaseRoot, skillName, "SKILL.md"));

    /// <summary>读 overlay 基线戳；不存在/损坏返回 null（老工作区首次遇到时就是 null）。</summary>
    public static SkillBaseline? ReadBaseline(string overlayDir)
    {
        var file = Path.Combine(overlayDir, SkillPaths.BaselineFileName);
        if (!File.Exists(file)) return null;
        try
        {
            return JsonConvert.DeserializeObject<SkillBaseline>(File.ReadAllText(file));
        }
        catch { return null; }
    }

    public static void WriteBaseline(string overlayDir, SkillBaseline baseline)
    {
        var file = Path.Combine(overlayDir, SkillPaths.BaselineFileName);
        File.WriteAllText(file,
            JsonConvert.SerializeObject(baseline, Formatting.Indented),
            new System.Text.UTF8Encoding(false));
    }

    /// <summary>当前目录内容指纹（相对路径 → 哈希），跳过基线戳自身。</summary>
    public static Dictionary<string, string> FingerprintDir(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return map;
        foreach (var file in Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir, file);
            if (string.Equals(Path.GetFileName(file), SkillPaths.BaselineFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            try { map[rel] = SkillPaths.HashFile(file); }
            catch { map[rel] = "unreadable"; }
        }
        return map;
    }

    /// <summary>
    /// 判定工作区整包副本能不能让位发行库。
    ///
    /// <para>**唯一放行条件**：本地内容与发行库当前内容逐文件一致 —— 此时让位不会丢掉任何用户写下的东西。
    /// 其余一律 <see cref="OverlayState.Modified"/>（保留本地），因为"本地与内置不同"有两种来历：
    /// 用户改过 / 内置升级后本地停留在旧版，**没有历史记录就分不清**，
    /// 判错一次的代价是把用户的私有约定静默还原 —— 不可接受。</para>
    ///
    /// <para>基线戳在这里只承担一件事：<c>Origin == "installed"</c>（用户用 InstallSkill/CreateSkill
    /// 主动装的同名技能）永远是本地生效，连"内容恰好等于内置"也不让位 ——
    /// 否则用户故意写的覆盖会在某次内置发布后被判成纯镜像而消失。</para>
    ///
    /// <para>基线的 <c>Version</c>/<c>Files</c> 另有用途：记录冻结时内置版本号，
    /// 供"内置已升级，卸载本地副本即可回落"这类提示使用（见 SkillService 的迁移日志）。</para>
    /// </summary>
    public static OverlayState ClassifyOverlay(string overlayDir, string? builtinDir)
    {
        var baseline = ReadBaseline(overlayDir);
        if (baseline != null && baseline.Origin == "installed")
            return OverlayState.Modified; // 用户主动装的：不参与让位判定

        if (string.IsNullOrWhiteSpace(builtinDir) || !Directory.Exists(builtinDir))
            return OverlayState.Modified; // 内置版本已不存在，本地是唯一副本，绝不能动

        var release = FingerprintDir(builtinDir);
        var current = FingerprintDir(overlayDir);
        if (release.Count != current.Count) return OverlayState.Modified;
        foreach (var kv in release)
            if (!current.TryGetValue(kv.Key, out var h) || h != kv.Value)
                return OverlayState.Modified;
        return OverlayState.PristineMirror;
    }

    /// <summary>供上下文注入用的指纹（技能集无变化时不重复注入）。</summary>
    public static string Fingerprint(List<InstalledSkill> skills)
        => string.Join(";", skills.Select(s => $"{s.Name}|{s.Version}|{s.Source}|{s.Description.Length}"));

    /// <summary>overlay 基线戳内容。</summary>
    public sealed record SkillBaseline
    {
        public string Name { get; init; } = "";
        /// <summary>写下基线时发行库的 frontmatter version。</summary>
        public string Version { get; init; } = "";
        public string Origin { get; init; } = "";
        public string WrittenAt { get; init; } = "";
        public Dictionary<string, string> Files { get; init; } = new();
    }
}
