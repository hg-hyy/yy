using System.Text;
using System.Text.RegularExpressions;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Core.Services;

namespace Agent.Services;

/// <summary>
/// 子 Agent 注册表：扫描两棵根（工作区 overlay + 发行库）、解析 md frontmatter、产出可委派的目录。
///
/// <para>与技能库同构（<see cref="SkillPaths"/>）：<c>Templates/AgentTemplates</c> 压住
/// <c>{BaseDirectory}/TestStudio/DefaultAgents</c>，同名只生效 overlay 那一份。</para>
///
/// <para><b>一轮只认一份定义</b>：定义即权限清单（tools / shell）。缓存按两棵根的 md 内容哈希失效，
/// 所以用户改了 md 下一轮就生效，不必重启。</para>
///
/// <para><b>铁律：工具集必须显式声明。</b><c>tools</c> 缺失或为空 → 该定义<b>不加载</b>，
/// 原因进 <see cref="LoadIssues"/> 并写日志。绝不回退「最小可用集」：静默授权出事查不到是谁给的。</para>
/// </summary>
public sealed class AgentRegistry
{
    /// <summary>description 是委派触发依据；超长说明定义在含糊，进 prompt 也白烧 token。</summary>
    public const int MaxDescriptionChars = 200;

    /// <summary>
    /// 委派框架自带、不属于 <c>_alltools</c> 白名单的工具名。
    /// <para>目录判「本次不可用」与委派路由判「派了也做不了」都读这一份 —— 各写一份
    /// 迟早漂移成「路由说能派、目录却标不可用」。</para>
    /// </summary>
    public static readonly HashSet<string> SpecialTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "RunSubAgent", "ListSubAgents", "StartSubAgent", "CheckSubAgent", "CancelSubAgent",
        "ReadWorkspace", "PostWorkspace", "run_shell",
    };

    /// <summary>key 规范：kebab-case（同时防目录穿越）。</summary>
    private static readonly Regex KeyPattern = new(@"^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.Compiled);

    private static readonly Regex FrontmatterBlock = new(@"\A---\s*\r?\n(.*?)\r?\n---\s*(\r?\n|$)", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex PairLine = new(@"^\s*([A-Za-z][A-Za-z0-9_-]*)\s*:\s*(.*)$", RegexOptions.Compiled);

    private static readonly Regex ItemLine = new(@"^\s+-\s+(.*)$", RegexOptions.Compiled);

    private readonly IStorageService? _storage;
    private readonly object _lock = new();

    private IReadOnlyList<AgentDescriptor> _agents = Array.Empty<AgentDescriptor>();
    private IReadOnlyList<string> _issues = Array.Empty<string>();
    private string _fingerprint = "";
    private bool _scanned;

    public AgentRegistry() { }

    public AgentRegistry(IStorageService storage) => _storage = storage;

    /// <summary>生效的子 Agent 定义（overlay 优先）。读取时自动按内容哈希刷新。</summary>
    public IReadOnlyList<AgentDescriptor> Agents
    {
        get { EnsureFresh(); return Volatile.Read(ref _agents); }
    }

    /// <summary>本次刷新里被拒绝/被警告的条目（人话，带文件名与字段名）。UI 与日志都读它。</summary>
    public IReadOnlyList<string> LoadIssues
    {
        get { EnsureFresh(); return Volatile.Read(ref _issues); }
    }

    /// <summary>工作区 overlay 根；没有当前工作空间时返回 null（只认发行库）。</summary>
    public string? OverlayRoot
    {
        get
        {
            if (_storage == null) return null;
            try { return _storage.GetFolder("", "", FolderCategory.AgentTemplates); }
            catch { return null; }   // 未选中工作空间：定义只在发行库里，正常降级
        }
    }

    /// <summary>生效根（优先级顺序：overlay 在前，发行库在后）。目录不存在也列出，调用侧判空。</summary>
    public IReadOnlyList<string> ResolveRoots()
    {
        var roots = new List<string>();
        var ws = OverlayRoot;
        if (!string.IsNullOrWhiteSpace(ws)) roots.Add(ws!);
        var release = AgentPaths.ReleaseRoot;
        if (Directory.Exists(release)) roots.Add(release);
        return roots;
    }

    /// <summary>强制下次读取重新扫描（UI 上「重载」按钮 / harness 用）。</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _fingerprint = "";
            _scanned = false;
        }
    }

    /// <summary>按 key 或别名命中；大小写不敏感。找不到返回 null。</summary>
    public AgentDescriptor? Find(string? keyOrAlias)
    {
        if (string.IsNullOrWhiteSpace(keyOrAlias)) return null;
        var want = keyOrAlias.Trim();
        foreach (var a in Agents)
        {
            if (string.Equals(a.Key, want, StringComparison.OrdinalIgnoreCase)) return a;
            if (string.Equals(a.Name, want, StringComparison.OrdinalIgnoreCase)) return a;
            foreach (var alias in a.Aliases)
                if (string.Equals(alias, want, StringComparison.OrdinalIgnoreCase)) return a;
        }
        return null;
    }

    /// <summary>找不到时给用户的提示：把可用清单列出来，别让模型（或人）瞎猜 key。</summary>
    public string DescribeAvailable()
    {
        var agents = Agents;
        if (agents.Count == 0)
            return "当前没有可委派的子 Agent。可放定义的位置：工作区 Templates/AgentTemplates/<key>.md 与发行库 DefaultAgents/<key>.md。";
        return "可委派的子 Agent：" + string.Join("、", agents.Select(a => a.Key));
    }

    /// <summary>
    /// 注入主 Agent instructions 的委派目录。
    /// 每条带 description（委派依据）+ 工具集 + shell 归属，让主 Agent 不会派一件子 Agent 干不了的活。
    ///
    /// <para><b>availableTools</b>（2026-11-04）：父 Agent 本轮实际可用的工具名。子 Agent 的工具池
    /// 是从父白名单收窄的，所以定义里写了 ≠ 派得动。传了就逐条标出「本次不可用」，
    /// 让主 Agent 在派活前就发现（而不是派出去、子 Agent 再回一句「缺工具」）。
    /// 实测事故：聊天模式下 GenerateTestPlan 不在池里，子 Agent 拿不到生成链工具，
    /// 转而去 CreateFile 手写一份 json 冒充方案。</para>
    /// </summary>
    public string CatalogForPrompt(
        IEnumerable<string>? disabledKeys = null,
        IReadOnlyCollection<string>? availableTools = null)
    {
        // 用户在工具面板取消勾选的 key 直接不进目录：写了「不许派」还列出来，
        // 模型一定会去试，然后拿一条失败结果回来瞎编下一步。
        var denied = disabledKeys?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var agents = denied is not { Count: > 0 }
            ? Agents
            : Agents.Where(a => !denied.Contains(a.Key)).ToList();
        if (agents.Count == 0) return string.Empty;

        // 委派框架自带工具与黑板工具不在 _alltools 白名单里也能用，别误报（单一真源 SpecialTools）
        var special = SpecialTools;

        var available = availableTools?.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("可委派的子 Agent（用 RunSubAgent 派活，ListSubAgents 看详情）：");
        foreach (var a in agents)
        {
            var desc = a.Description.Length > MaxDescriptionChars
                ? a.Description[..MaxDescriptionChars] + "…"
                : a.Description;
            var aliases = a.Aliases.Count > 0 ? $"（别名：{string.Join("/", a.Aliases)}）" : "";
            var tools = a.Tools.Count == 0 ? "无" : string.Join(", ", a.Tools);

            List<string> missing = available == null
                ? new List<string>()
                : a.Tools.Where(t => !special.Contains(t) && !available.Contains(t)).ToList();
            // ★ P2：availableTools 传的是「子 Agent 自己的工具池」，不是父白名单。
            //   父 Agent 面板没勾不再是「不可用」的理由——定义即授权。
            var missingNote = missing.Count == 0
                ? ""
                : $" ⚠ 本次不可用=[{string.Join(", ", missing)}]（不在子 Agent 授权池：名字拼错、被 DisabledTools 否决或 strict 模式未启用，派了也做不了）";

            sb.AppendLine($"- {a.Key}{aliases}：{desc} 可用工具=[{tools}] shell={a.Shell.ToString().ToLowerInvariant()} 最多 {a.MaxTurns} 步{missingNote}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 校验声明的工具名是否真实存在（<paramref name="knownToolNames"/> 传主 Agent 的 <c>_alltools</c> 名单）。
    /// 返回不认识的名单；空 = 全部命中。装配子 Agent 时调用一次并写日志。
    /// </summary>
    public static IReadOnlyList<string> UnknownTools(AgentDescriptor d, IReadOnlyCollection<string> knownToolNames)
    {
        var set = new HashSet<string>(knownToolNames, StringComparer.OrdinalIgnoreCase);
        return d.Tools.Where(t => !set.Contains(t)).ToList();
    }

    private void EnsureFresh()
    {
        var roots = ResolveRoots();
        // 指纹 = 两棵根的 md 内容哈希：用户改了定义，下一轮委派就生效，不必重启。
        // 两棵根都为空时 fp 也是空串，所以另用一个 _scanned 位区分「没扫过」与「扫过但什么都没有」。
        var fp = string.Join("|", roots.Select(r => AgentPaths.ComputeContentHash(r)));
        if (_scanned && string.Equals(fp, _fingerprint, StringComparison.Ordinal)) return;

        lock (_lock)
        {
            if (_scanned && string.Equals(fp, _fingerprint, StringComparison.Ordinal)) return;
            var (agents, issues) = ScanRoots(roots);
            Volatile.Write(ref _agents, agents);
            Volatile.Write(ref _issues, issues);
            Volatile.Write(ref _fingerprint, fp);
            _scanned = true;
        }
    }

    private static (List<AgentDescriptor> Agents, List<string> Issues) ScanRoots(IReadOnlyList<string> roots)
    {
        var byKey = new Dictionary<string, AgentDescriptor>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<string>();

        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (!Directory.Exists(root)) continue;
            var origin = i == 0 ? AgentOrigin.Overlay : AgentOrigin.Release;

            foreach (var file in Directory.GetFiles(root, "*.md", SearchOption.TopDirectoryOnly))
            {
                var key = Path.GetFileNameWithoutExtension(file);
                // 下划线开头 = 内部目录/占位（如 _legacy），不当定义；比较不区分大小写，
                // 否则 Windows 上 _LEGACY.md 会被这条规则漏掉（NTFS 默认大小写不敏感）。
                if (key.StartsWith("_", StringComparison.OrdinalIgnoreCase)) continue;

                // 先到先得：overlay 已收的同名定义压住发行库那份
                if (byKey.TryGetValue(key, out var existing))
                {
                    issues.Add($"{Path.GetFileName(file)}：已由 {existing.Origin} 版本生效，本份不参与本轮委派。");
                    continue;
                }

                string? markdown;
                try { markdown = File.ReadAllText(file); }
                catch (Exception ex)
                {
                    issues.Add($"{Path.GetFileName(file)}：读不出来（{ex.Message}），已跳过。");
                    continue;
                }

                // overlay 副本压住发行库同名定义 = 删掉本地那份即可回落内置版本
                var shadows = origin == AgentOrigin.Overlay
                    && File.Exists(Path.Combine(AgentPaths.ReleaseRoot, key + ".md"));

                if (!TryBuild(key, file, origin, shadows, markdown, out var built, out var issue))
                {
                    issues.Add(issue ?? $"{Path.GetFileName(file)}：定义非法，已拒绝加载。");
                    LogService.Instance.AddLog("Agent", issues[^1], "warning");
                    continue;
                }
                if (issue != null) issues.Add(issue);   // 警告：照常加载，但要让人看见

                byKey[key] = built;
            }
        }

        return (byKey.Values.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase).ToList(), issues);
    }

    private static bool TryBuild(
        string key, string file, AgentOrigin origin, bool shadowsRelease, string markdown,
        out AgentDescriptor descriptor, out string? issue)
    {
        descriptor = null!;
        issue = null;
        var warnings = new List<string>();
        var name = Path.GetFileName(file);

        if (!KeyPattern.IsMatch(key))
        {
            issue = $"{name}：文件名 [{key}] 不合法，子 Agent 的 key 只能是小写字母/数字/连字符（kebab-case）。";
            return false;
        }

        var block = FrontmatterBlock.Match(markdown);
        if (!block.Success)
        {
            issue = $"{name}：缺 YAML frontmatter（文件必须以 --- 包裹的元数据开头）。";
            return false;
        }

        var fields = ParseFields(block.Groups[1].Value);
        var instructions = markdown[(block.Index + block.Length)..].Trim();

        // ---- 必填：description（委派触发依据）----
        var description = fields.GetValueOrDefault("description", "").Trim('"', ' ');
        if (string.IsNullOrWhiteSpace(description))
        {
            issue = $"{name}：frontmatter 缺 description，主 Agent 无从判断该把什么活派给你，已拒绝加载。";
            return false;
        }

        // ---- 必填：tools（铁律：显式声明，不给默认）----
        var tools = ReadList(fields, "tools");
        if (tools.Count == 0)
        {
            issue = $"{name}：frontmatter 缺 tools。子 Agent 的工具集必须显式声明，"
                  + "不给默认最小集（静默授权出事查不到来源），已拒绝加载。"
                  + "写法：tools: [ReadWorkspace, PostWorkspace] 或每行一个 \"  - 工具名\"。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(instructions))
            warnings.Add($"{name}：正文为空，子 Agent 没有职责说明，委派过去只能瞎跑（已照常加载）。");

        if (description.Length > MaxDescriptionChars)
            warnings.Add($"{name}：description 长 {description.Length} 字符（建议 ≤{MaxDescriptionChars}）。"
                  + "委派目录每轮都要进主 Agent 上下文，含糊又冗长的描述既贵又派不准（已照常加载）。");

        var shellRaw = fields.GetValueOrDefault("shell", "none").Trim().Trim('"').ToLowerInvariant();
        var shell = shellRaw switch
        {
            "" or "none" => AgentShellMode.None,
            "persistent" => AgentShellMode.Persistent,
            "ephemeral" => AgentShellMode.Ephemeral,
            _ => AgentShellMode.None,
        };
        if (shellRaw is not ("none" or "" or "persistent" or "ephemeral"))
            warnings.Add($"{name}：shell=[{shellRaw}] 不认识（只支持 none/persistent/ephemeral），按 none 处理。");

        issue = warnings.Count == 0 ? null : string.Join(" ", warnings);
        descriptor = new AgentDescriptor
        {
            Key = key,
            Name = FirstNonEmpty(fields.GetValueOrDefault("name"), key).Trim('"', ' '),
            Description = description,
            Aliases = ReadList(fields, "aliases"),
            Tools = tools,
            Model = FirstNonEmpty(fields.GetValueOrDefault("model"), "inherit").Trim('"', ' '),
            TaskType = ReadTaskType(fields.GetValueOrDefault("tasktype"), name, warnings),
            MaxTurns = ReadInt(fields.GetValueOrDefault("maxturns"), fallback: 12, min: 1, max: 40),
            TimeoutMins = ReadInt(fields.GetValueOrDefault("timeoutmins"), fallback: 10, min: 1, max: 60),
            Shell = shell,
            Skills = ReadList(fields, "skills"),
            Instructions = instructions,
            SourcePath = file,
            SourceDir = Path.GetDirectoryName(file) ?? "",
            Origin = origin,
            ShadowsRelease = shadowsRelease,
        };
        return true;
    }

    /// <summary>
    /// 极简 YAML 子集：标量 <c>k: v</c>、行内流 <c>[a, b]</c>、块序列（跟随其后的 <c>- item</c> 行）。
    /// 只认 frontmatter 用得上的这三样；引号里的冒号不拆（description 常含中文冒号与英文冒号）。
    /// </summary>
    private static Dictionary<string, string> ParseFields(string frontmatter)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentListKey = "";
        var listBody = new List<string>();

        void FlushList()
        {
            if (currentListKey.Length == 0) return;
            if (listBody.Count > 0)
                fields[currentListKey] = string.Join("\n", listBody);
            currentListKey = "";
            listBody.Clear();
        }

        foreach (var raw in frontmatter.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;

            var item = ItemLine.Match(line);
            if (item.Success)
            {
                // 块序列：属于上一个「值为空」的键
                if (currentListKey.Length == 0) continue;
                listBody.Add(item.Groups[1].Value.Trim().Trim('"', '\''));
                continue;
            }

            var pair = PairLine.Match(line);
            if (!pair.Success) continue;

            FlushList();
            var key = pair.Groups[1].Value.ToLowerInvariant();
            var value = pair.Groups[2].Value.Trim();
            if (value.Length == 0)
            {
                currentListKey = key;   // 可能后面跟一串 "- xxx"
                continue;
            }
            fields[key] = value;
        }
        FlushList();
        return fields;
    }

    /// <summary>读一个列表字段：支持 <c>[a, b]</c> 与换行分隔的块序列；逗号/分号都认。</summary>
    private static IReadOnlyList<string> ReadList(Dictionary<string, string> fields, string key)
    {
        if (!fields.TryGetValue(key, out var raw)) return Array.Empty<string>();
        var text = raw.Trim();
        if (text.Length >= 2 && text.StartsWith("[", StringComparison.Ordinal) && text.EndsWith("]", StringComparison.Ordinal))
            text = text[1..^1];

        return text
            .Split(new[] { ',', '，', ';', '；', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().Trim('"', '\''))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 解析 <c>taskType</c>：<c>inherit</c> / 留空 → null（跟主 Agent，实际落到 Chat）。
    /// <para>认不出的值<b>不静默忽略</b>——写错一个字母就等于永远回到 Chat，
    /// 而现象只是「配了 generate 却还在用对话模型」。加 warning，让它出现在定义加载提示里。</para>
    /// </summary>
    private static AiTaskType? ReadTaskType(string? raw, string name, List<string> warnings)
    {
        var v = (raw ?? "").Trim().Trim('"', '\'').ToLowerInvariant();
        if (v.Length == 0 || v == "inherit") return null;

        if (v == "chat") return AiTaskType.Chat;
        if (v == "test") return AiTaskType.Test;
        if (v == "generate") return AiTaskType.Generate;
        if (v == "general") return AiTaskType.General;
        if (v == "ocr") return AiTaskType.OCR;

        warnings.Add($"{name}：taskType=[{raw}] 不认识（只支持 inherit/chat/test/generate/general/ocr），按 inherit 处理。");
        return null;
    }

    private static int ReadInt(string? raw, int fallback, int min, int max)
    {
        if (!int.TryParse((raw ?? "").Trim().Trim('"', '\''), out var v)) return fallback;
        if (v < min || v > max) return fallback;
        return v;
    }

    private static string FirstNonEmpty(string? a, string b)
        => string.IsNullOrWhiteSpace(a) ? b : a!;
}
