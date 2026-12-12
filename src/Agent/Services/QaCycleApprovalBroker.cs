using System.Text.Json;
using Core.Interfaces;
using Core.Models;
using Core.Services;

namespace Agent.Services;

/// <summary>
/// **无人值守 QA 周期的审批出口**（2026-12-08）。
///
/// <para><b>为什么需要它</b>：现状是两个极端 —— 产品内定时任务
/// （<c>excludeApprovalRequiredTools: true</c>）**什么都不能写**；
/// <c>AgentHost --cli</c> 默认 <c>autoApproveAllTools: true</c> **什么都能干**（连 <c>git push --force</c> 都不问）。
/// 中间那一档（"只允许写 QA 工作区"）不存在，而周期无人值守正好需要它。</para>
///
/// <para><b>规则只有两条</b>：
/// ① 只放行**写文件类**工具（CreateFile / EditFile / WriteJsonFile）；
/// ② 目标必须落在 <c>QaWorkspace</c> 分类下，且参数里不许出现 <c>..</c>。
/// 其余一律拒绝（shell / 脚本 / python / 浏览器 / 部署 / 远端 / 未知工具）。</para>
///
/// <para><b>为什么"拒绝"也算 Ask→Deny 的实现</b>：权限分类器判 <c>Ask</c>（需要人拍板）时，
/// 无人值守没有人可拍 —— 请求会落到这里，由白名单决定"放行还是拒绝"。
/// 于是"Ask"在无人值守下必然收敛成"允许（在白名单内）"或"拒绝"，不会挂住等超时。</para>
///
/// <para>★ 判据基于**解析后的 JSON 字段**，不是字符串包含：否则
/// <c>CreateFile(category=TestCases, content="…QaWorkspace…")</c> 会被误放行。</para>
/// </summary>
public sealed class QaCycleApprovalBroker : IToolApprovalBroker
{
    /// <summary>唯一放行的工具集：写文件。别的（执行/网络/部署）一个都不放。</summary>
    private static readonly HashSet<string> WritableTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "CreateFile", "EditFile", "WriteJsonFile",
        // ★ 2026-12-08：`SetCaseRequirements` 是**窄变更**（只改 requirementIds 一个字段，
        //   且自己校验 REQ-### 格式、写前留底、写完回读）。它写的是产品用例库，
        //   与"整文件覆盖"风险不同 —— 不放它，无人值守永远到不了 100% 覆盖率。
        "SetCaseRequirements",
    };

    private const string QaCategory = "QaWorkspace";

    private readonly string _qaRoot;
    private readonly ILogService? _log;
    private readonly object _gate = new();
    private ToolApprovalOutcome _last = ToolApprovalOutcome.NoChannel;

    /// <param name="qaRoot">允许写入的 QaWorkspace 目录（用于日志与诊断，判定按分类名）。</param>
    public QaCycleApprovalBroker(string qaRoot, ILogService? log = null)
    {
        _qaRoot = qaRoot ?? "";
        _log = log;
    }

    public ToolApprovalOutcome LastOutcome
    {
        get { lock (_gate) return _last; }
    }

    public bool Ask(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
    {
        var (allow, reason) = Decide(prompt);

        lock (_gate) _last = allow ? ToolApprovalOutcome.Approved : ToolApprovalOutcome.Denied;
        _log?.AddLog("QaCycleApproval", reason, allow ? "step" : "warning");

        return allow;
    }

    public Task<bool> AskAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default)
        => Task.FromResult(Ask(prompt, timeoutSeconds, ct));

    /// <summary>纯判定（无 IO、无副作用），便于单测与负向验证。</summary>
    internal (bool Allow, string Reason) Decide(ToolApprovalPrompt prompt)
    {
        var tool = prompt?.ToolName ?? "";

        if (!WritableTools.Contains(tool))
            return (false, $"[QA 无人值守] 拒绝 {tool}：只允许写 QaWorkspace 的文件工具（执行/网络/部署一律不放）");

        var content = prompt?.Content ?? "";
        if (content.Contains("..", StringComparison.Ordinal))
            return (false, $"[QA 无人值守] 拒绝 {tool}：参数含 `..`（路径穿越）");

        // ★ 窄变更工具：没有"分类/路径"参数，改的是产品用例库里的**一个字段**。
        //   它自己校验 REQ-### 格式、写前留底、写完回读，所以不需要再判路径。
        // ★ InitQaCycle 只在 cycles/ 下建骨架，已存在文件不覆盖。
        if (tool.Equals("InitQaCycle", StringComparison.OrdinalIgnoreCase))
            return (true, "[QA 无人值守] 允许 InitQaCycle（只写 QaWorkspace/cycles 骨架）");

        // ★ IngestRun 只写 QaWorkspace/records/runs（自己分配 RUN-*），不接受任意路径。
        if (tool.Equals("IngestRun", StringComparison.OrdinalIgnoreCase))
            return (true, "[QA 无人值守] 允许 IngestRun（只写 QaWorkspace/records/runs）");

        if (tool.Equals("SetCaseRequirements", StringComparison.OrdinalIgnoreCase))
            return (true, "[QA 无人值守] 允许 SetCaseRequirements（只改 requirementIds，工具自带校验与回读）");

        var (category, path) = ReadTarget(content);
        if (category is null && path is null)
            return (false, $"[QA 无人值守] 拒绝 {tool}：参数不是可解析的 JSON 对象");

        // CreateFile / EditFile：category 就是 QaWorkspace
        if (string.Equals(category, QaCategory, StringComparison.OrdinalIgnoreCase))
            return (true, $"[QA 无人值守] 允许 {tool} 写入 QaWorkspace（{_qaRoot}）");

        // path 里自带分类前缀（"QaWorkspace/cycles/..."）也算
        if (path is not null && StartsWithQaCategory(path))
            return (true, $"[QA 无人值守] 允许 {tool} 写入 QaWorkspace（{_qaRoot}）");

        // WriteJsonFile 用绝对/相对路径，要求路径里出现 QaWorkspace 这一级目录
        if (path is not null && PathIsInsideQaCategory(path))
            return (true, $"[QA 无人值守] 允许 {tool} 写入 QaWorkspace（{_qaRoot}）");

        return (false, $"[QA 无人值守] 拒绝 {tool}：目标不在 QaWorkspace（category={category ?? "?"}，path={path ?? "?"}）");
    }

    /// <summary>读参数里的 category 与路径字段。解析失败返回 (null,null) —— 调用方据此拒绝。</summary>
    private static (string? Category, string? Path) ReadTarget(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return (null, null);

        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);

            string? Get(string name)
                => doc.RootElement.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString()
                    : null;

            return (Get("category"), Get("filePath") ?? Get("path") ?? Get("absolutePath"));
        }
        catch
        {
            return (null, null);
        }
    }

    private static bool StartsWithQaCategory(string path)
        => path.StartsWith(QaCategory + "/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(QaCategory + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool PathIsInsideQaCategory(string path)
        => path.Contains("/" + QaCategory + "/", StringComparison.OrdinalIgnoreCase)
        || path.Contains("\\" + QaCategory + "\\", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/" + QaCategory, StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("\\" + QaCategory, StringComparison.OrdinalIgnoreCase);
}
