using System.Diagnostics;
using System.Text;

namespace Agent.Services;

/// <summary>
/// 工作区快照（2026-12-11，借鉴 rstack agent-lead 的「派发前后快照比对」）。
///
/// <para><b>为什么需要</b>：子代理的工具白名单是"软约束" —— 它照样可能通过
/// <c>RunShellCommand</c>、脚本、或某个我们没想到的路径改文件。只靠"我给它的是只读工具"
/// 是祈祷，不是保证。rstack 的做法是：派发前记下 HEAD + status，派发后比对，
/// 有变化就把事实摆出来（而不是等用户某天发现文件被改了）。</para>
///
/// <para><b>为什么只支持 git 仓库</b>：非 git 工作区要判断"哪些文件变了"只能全盘扫 mtime，
/// 大目录上代价高、还容易被构建产物刷屏。非 git 时返回 <c>IsGit=false</c>，调用方跳过比对
/// —— 明确不做，好过做一个不准的。</para>
/// </summary>
public sealed record WorkspaceSnapshot(string? Head, IReadOnlyList<string> Status)
{
    /// <summary>是不是 git 工作区（false 时 <see cref="Status"/> 恒为空）。</summary>
    public bool IsGit => Head is not null;

    public static WorkspaceSnapshot Empty { get; } = new(null, Array.Empty<string>());
}

/// <summary>派发期间工作区的变化。</summary>
public sealed record WorkspaceChange(
    bool HeadChanged,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Modified,
    IReadOnlyList<string> Removed)
{
    public bool Any => HeadChanged || Added.Count + Modified.Count + Removed.Count > 0;

    /// <summary>一行摘要（附在派发结果后面，父 agent 与用户都能看懂）。</summary>
    public string Describe(int sampleCount = 4)
    {
        var parts = new List<string>();
        if (HeadChanged) parts.Add("HEAD 已移动（有提交）");
        if (Added.Count > 0) parts.Add($"+{Added.Count} 新增");
        if (Modified.Count > 0) parts.Add($"~{Modified.Count} 修改");
        if (Removed.Count > 0) parts.Add($"-{Removed.Count} 删除");

        if (parts.Count == 0) return "无变化";

        var summary = string.Join(" · ", parts);
        var samples = Added.Concat(Modified).Take(sampleCount)
            .Select(p => Path.GetFileName(p.TrimEnd('/')))
            .Where(n => !string.IsNullOrEmpty(n))
            .ToArray();

        return samples.Length == 0 ? summary : $"{summary}（{string.Join("、", samples)}）";
    }
}

/// <summary>采集与比对工作区快照。</summary>
public static class WorkspaceProbe
{
    /// <summary>git 命令超时。大仓库的 status 可能要 1~2 秒，给足但不无限等。</summary>
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 采集当前快照。<paramref name="root"/> 为空 / 不存在 / 不是 git 仓库 → <see cref="WorkspaceSnapshot.Empty"/>。
    /// </summary>
    public static WorkspaceSnapshot Capture(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return WorkspaceSnapshot.Empty;

        var head = RunGit(root, "rev-parse HEAD");
        if (string.IsNullOrWhiteSpace(head))
            return WorkspaceSnapshot.Empty;      // 不是 git 仓库（或 git 不可用）

        var status = RunGit(root, "status --porcelain");
        if (status is null) return WorkspaceSnapshot.Empty;

        var lines = status.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 3)
            .ToArray();

        return new WorkspaceSnapshot(head.Trim(), lines);
    }

    /// <summary>
    /// 比对两次快照。返回 null = 没有变化，或两边不是 git（无法比对）。
    /// </summary>
    public static WorkspaceChange? Diff(WorkspaceSnapshot before, WorkspaceSnapshot after)
    {
        if (!before.IsGit || !after.IsGit) return null;

        var b = Parse(before.Status);
        var a = Parse(after.Status);

        var added = a.Keys.Except(b.Keys, StringComparer.Ordinal).ToList();
        var removed = b.Keys.Except(a.Keys, StringComparer.Ordinal).ToList();
        var modified = a
            .Where(kv => b.TryGetValue(kv.Key, out var code) && !string.Equals(code, kv.Value, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList();

        var headChanged = !string.Equals(before.Head, after.Head, StringComparison.Ordinal);

        if (!headChanged && added.Count == 0 && removed.Count == 0 && modified.Count == 0)
            return null;

        return new WorkspaceChange(headChanged, added, modified, removed);
    }

    /// <summary>
    /// 把 <c>git status --porcelain</c> 的行解析成 <c>路径 → 状态码</c>。
    /// <para>改名行是 <c>R  old -&gt; new</c>：这里用整行（去掉状态码）当 key —— 改名本来就该算"变化"，
    /// 精确拆成删+增反而会漏掉"同一个文件被改名"这层信息。</para>
    /// </summary>
    private static Dictionary<string, string> Parse(IReadOnlyList<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.Length < 4) continue;
            var code = line[..2];
            var path = line[3..].Trim();
            if (path.Length == 0) continue;
            map[path] = code;
        }
        return map;
    }

    /// <summary>跑一条 git 命令；失败返回 null（不抛 —— 比对是辅助信息，不能把派发搞崩）。</summary>
    private static string? RunGit(string root, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("git");
            // 三条契约（stdin/编码/cwd）见 ProcessContract：WinExe 宿主下不重定向 stdin 会 exit 5
            Tools.ProcessContract.Apply(psi, root);
            psi.ArgumentList.Add(arguments.Split(' ')[0]);
            foreach (var arg in arguments.Split(' ').Skip(1)) psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null) return null;

            // ★ 2026-12-11：两个流必须**同时**开始读，否则长输出写满管道会死锁。
            //   更关键的是：不能用 OutputDataReceived + WaitForExit(timeout) 的组合 ——
            //   WaitForExit 带超时返回时，异步回调可能还没 flush 完，偶发读到空输出
            //   （全量并发下必现：status 空 → Diff 误判"没变化"，这是静默漏报）。
            //   ReadToEndAsync + 等待任务，退出码判断放在两者都完成之后。
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)GitTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            // 进程已退出，等两个读取任务收尾（正常情况瞬间完成，不会再阻塞）
            var output = stdoutTask.GetAwaiter().GetResult();
            stderrTask.GetAwaiter().GetResult();

            // 非 0 退出 = 不是仓库 / 没有提交（rev-parse 在空仓库会失败）
            if (process.ExitCode != 0) return null;

            return output;
        }
        catch
        {
            return null;   // git 不在 PATH、权限问题…都当"无法比对"
        }
    }
}
