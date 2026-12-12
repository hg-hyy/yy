using System;
using System.Collections.Generic;
using System.Linq;

namespace Core.Models;

/// <summary>
/// GVM/GSA 扫描的**复用与清理**判据（2026-11-19）。
///
/// <para><b>它解决的现场问题</b>：旧实现每次起扫都 <c>create_task</c>，目标只按**名字**匹配 ——
/// 名字里带时间戳或用户换了名字，就每次都新建一份。结果 gvmd 里的任务越堆越多，
/// 任务队列被占满，后续扫描排队等位；同一个 IP 也被重复做成多个 target，
/// 报表里同一台机器出现好几行。</para>
///
/// <para><b>正确形态</b>：target 按 **hosts 集合**复用，task 按 <c>(target, config, scanner)</c> 复用，
/// 起扫只调 <c>start_task</c>（GVM 会为同一次运行生成新 report，不需要新 task）。
/// 已经有一个在跑的同配置任务时**直接复用它**，绝不再起第二个。</para>
///
/// <para>做成纯函数是为了可测：这些都是"看着对、实际错"的判断，
/// 出错后现场表现只是"任务列表越来越长"，没人会立刻联想到复用逻辑。</para>
/// </summary>
public static class GvmReusePolicy
{
    /// <summary>正在占用扫描位的状态（此时不该再起同配置任务）。</summary>
    public static bool IsBusy(GvmTaskStatus status)
        => status is GvmTaskStatus.Queued or GvmTaskStatus.Running or GvmTaskStatus.New;

    /// <summary>
    /// 归一化 hosts：按逗号/空白切分、去空、去重、排序。
    /// <para>GVM 里同一组地址可能写成 <c>1.1.1.1, 2.2.2.2</c> 或 <c>2.2.2.2,1.1.1.1</c>，
    /// 直接比字符串会判成不同目标。</para>
    /// </summary>
    public static string NormalizeHosts(string? hosts)
    {
        if (string.IsNullOrWhiteSpace(hosts)) return "";

        var parts = hosts
            .Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => p.Length > 0)
            .Distinct()
            .OrderBy(p => p, StringComparer.Ordinal);

        return string.Join(",", parts);
    }

    /// <summary>
    /// 按 **hosts 集合相等** 找已有目标（不是按名字、不是按包含）。
    /// <para>为什么不按包含：<c>/24</c> 目标"包含"单 IP，复用它会把单机扫描变成整段扫描 ——
    /// 那是把范围放大，比重复建目标危险得多。</para>
    /// </summary>
    public static GvmScanTarget? FindTarget(IEnumerable<GvmScanTarget>? targets, string? hosts)
    {
        if (targets is null) return null;

        string key = NormalizeHosts(hosts);
        if (key.Length == 0) return null;

        return targets.FirstOrDefault(t => NormalizeHosts(t.Hosts) == key);
    }

    /// <summary>
    /// 找可复用的任务：同 target + 同 config + 同 scanner。
    /// <para>优先返回**正在跑**的那个（调用方据此直接复用它、不再起扫）；
    /// 否则返回最近创建的那个（调用方对它 <c>start_task</c> 即可）。</para>
    /// </summary>
    public static GvmScanTask? FindReusableTask(
        IEnumerable<GvmScanTask>? tasks, string targetId, string configId, string scannerId)
    {
        if (tasks is null || string.IsNullOrWhiteSpace(targetId)) return null;

        var same = tasks.Where(t =>
                string.Equals(t.TargetId, targetId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.ScanConfigId, configId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.ScannerId, scannerId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (same.Count == 0) return null;

        var busy = same.Where(t => IsBusy(t.Status))
                       .OrderByDescending(t => t.CreatedAt)
                       .FirstOrDefault();
        if (busy is not null) return busy;

        return same.OrderByDescending(t => t.CreatedAt).First();
    }

    /// <summary>
    /// 挑出该清理的旧任务：同 target + 同 config，**已完成/已停止**，且
    /// <paramref name="keep"/> 之外、创建时间早于 <paramref name="minAge"/> 的那些。
    ///
    /// <para>只动"终态"任务：运行中的删了等于中断扫描；只动超过 <paramref name="minAge"/>
    /// 的：刚跑完的报告可能还没取走。</para>
    /// </summary>
    public static List<GvmScanTask> PickStaleTasks(
        IEnumerable<GvmScanTask>? tasks,
        string targetId,
        string configId,
        int keep,
        DateTime now,
        TimeSpan minAge)
    {
        if (tasks is null || string.IsNullOrWhiteSpace(targetId) || keep < 0) return [];

        var finished = tasks
            .Where(t => string.Equals(t.TargetId, targetId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(t.ScanConfigId, configId, StringComparison.OrdinalIgnoreCase)
                        && t.Status is GvmTaskStatus.Done or GvmTaskStatus.Stopped
                                     or GvmTaskStatus.Failed or GvmTaskStatus.Interrupted)
            .OrderByDescending(t => t.CreatedAt)
            .ToList();

        return finished
            .Skip(Math.Max(0, keep))
            .Where(t => now - t.CreatedAt >= minAge)
            .ToList();
    }
}
