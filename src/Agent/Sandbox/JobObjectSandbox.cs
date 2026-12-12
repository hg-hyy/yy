using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Agent.Sandbox;

/// <summary>
/// ★★★ 2026-11-15（借鉴 deepseek-harness 的 <c>sandbox-windows-acl</c> 的分层，但只先落第一层）：
/// **Windows 作业对象收容**。
///
/// <para><b>它解决什么</b>：Agent 起的进程常常带一串孙进程——python 拉起子解释器、
/// Playwright 拉起 chromium 全家桶、shell 脚本再起 cmd。超时后
/// <c>Process.Kill(entireProcessTree: true)</c> 只在父进程还活着时可靠；
/// 父进程自己崩了、或用户中途停止，孙进程就留在那儿占内存、占端口、锁文件。
/// 作业对象的 <c>KILL_ON_JOB_CLOSE</c> 让"关掉句柄"成为**收容整棵树**的原子动作，
/// 与谁先崩无关。</para>
///
/// <para><b>它不解决什么</b>：<b>不做文件系统隔离，不做网络限制</b>。
/// 真正的文件隔离在 Windows 上要「受限令牌 + 低完整性 + 能力 SID + ACL 三件套」
/// （见 dsh 的 <c>CreateRestrictedToken(DISABLE_MAX_PRIVILEGE|WRITE_RESTRICTED)</c> +
/// <c>SetTokenInformation(TokenIntegrityLevel=Low)</c> +
/// <c>SetEntriesInAclW/SetNamedSecurityInfoW</c>），那是下一层，不要用本类冒充。</para>
///
/// <para><b>失败语义</b>：<see cref="SandboxPolicy.FailClosed"/> 为真时，
/// 挂不上就抛 <see cref="SandboxUnavailableException"/>——调用方据此拒绝执行；
/// 为假时返回 null 并给出 warning，由调用方决定是否继续。</para>
/// </summary>
public sealed class JobObjectSandbox : IDisposable
{
    private IntPtr _job;
    private bool _disposed;

    private JobObjectSandbox(IntPtr job) => _job = job;

    /// <summary>是否真的挂上了（false 只在策略关闭 enforcement 时出现）。</summary>
    public bool Attached => _job != IntPtr.Zero;

    /// <summary>
    /// 把进程挂进一个新作业对象。返回的对象 Dispose 时会终止该作业内的**所有**进程。
    /// </summary>
    /// <param name="process">刚启动的进程。</param>
    /// <param name="policy">当前策略；为 null 时取 <see cref="SandboxPolicy.Current"/>。</param>
    /// <param name="warning">非致命问题（已降级继续执行时）的可读说明。</param>
    public static JobObjectSandbox? Attach(Process process, SandboxPolicy? policy, out string? warning)
    {
        warning = null;
        policy ??= SandboxPolicy.Current;

        if (!policy.Enforce) return null;
        if (!OperatingSystem.IsWindows())
        {
            // 产品只跑 Windows；非 Windows 环境（未来的 CI）不静默假装有沙箱。
            if (policy.FailClosed) throw new SandboxUnavailableException("当前平台没有可用的沙箱执行器。");
            warning = "非 Windows 平台，已跳过作业对象收容。";
            return null;
        }

        IntPtr job = IntPtr.Zero;
        try
        {
            job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return Fail(policy, out warning, "CreateJobObject", Marshal.GetLastWin32Error());

            if (!ApplyLimits(job, policy, out var limitError))
            {
                CloseHandle(job);
                return Fail(policy, out warning, $"SetInformationJobObject({limitError})", Marshal.GetLastWin32Error());
            }

            // 进程可能已经秒退：句柄无效属于正常竞态，不算沙箱故障。
            if (!AssignProcessToJobObject(job, process.Handle))
            {
                var err = Marshal.GetLastWin32Error();
                if (err is 6 /*ERROR_INVALID_HANDLE*/ or 1168 /*ERROR_NOT_FOUND*/)
                {
                    CloseHandle(job);
                    warning = "进程在挂载前已退出。";
                    return null;
                }

                // ★ 2026-12-03：Win32 5(拒绝访问) 在 CI/Jenkins 下是**合法场景**——
                //   bat 进程已被 Jenkins 的进程树管理放进一个作业对象，Windows 不允许一个
                //   进程同时属于两个 Job（除非父 Job 显式允许 breakaway）。
                //   此时"进程树收容"的目标已由外部 Job 达成（外部会杀整棵树），
                //   再建嵌套 Job 既无必要也不可能。降级为 warning 而非 fail-closed，
                //   否则每次 CI 构建都红在 S14，CI 失去意义。
                //   ★ 必须先用 IsProcessInJob 确认真的是"已在 Job 中"，不能把所有 5 都吞掉：
                //     真正的权限错误仍要 fail-closed。
                if (err == 5 && IsProcessInJob(process.Handle))
                {
                    CloseHandle(job);
                    warning = "进程已被外部作业对象收容（如 CI），继承其进程树终止语义；"
                            + "本层资源上限不生效。这是环境限制，不是执行失败。";
                    return null;
                }

                CloseHandle(job);
                return Fail(policy, out warning, "AssignProcessToJobObject", err);
            }

            return new JobObjectSandbox(job);
        }
        catch (SandboxUnavailableException) { throw; }
        catch (Exception ex)
        {
            if (job != IntPtr.Zero) CloseHandle(job);
            if (policy.FailClosed) throw new SandboxUnavailableException($"沙箱挂载异常：{ex.Message}");
            warning = $"沙箱挂载异常（已降级继续）：{ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// 用**原始进程句柄**挂作业对象（令牌路径下进程不是 <see cref="Process.Start"/> 起的，
    /// 拿不到 <see cref="Process"/> 实例）。语义与 <see cref="Attach"/> 完全一致。
    /// </summary>
    public static JobObjectSandbox? AttachRaw(IntPtr processHandle, SandboxPolicy? policy, out string? warning)
    {
        warning = null;
        policy ??= SandboxPolicy.Current;

        if (!policy.Enforce) return null;
        if (!OperatingSystem.IsWindows())
        {
            if (policy.FailClosed) throw new SandboxUnavailableException("当前平台没有可用的沙箱执行器。");
            warning = "非 Windows 平台，已跳过作业对象收容。";
            return null;
        }
        if (processHandle == IntPtr.Zero) return null;

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            return Fail(policy, out warning, "CreateJobObject", Marshal.GetLastWin32Error());

        if (!ApplyLimits(job, policy, out _))
        {
            CloseHandle(job);
            return Fail(policy, out warning, "SetInformationJobObject", Marshal.GetLastWin32Error());
        }

        if (!AssignProcessToJobObject(job, processHandle))
        {
            var err = Marshal.GetLastWin32Error();
            CloseHandle(job);
            if (err is 6 or 1168) { warning = "进程在挂载前已退出。"; return null; }
            // 同 Attach：CI 外层 Job 导致的 Win32 5 是合法降级，不是执行失败。
            if (err == 5 && IsProcessInJob(processHandle))
            {
                warning = "进程已被外部作业对象收容（如 CI），继承其进程树终止语义；本层资源上限不生效。";
                return null;
            }
            return Fail(policy, out warning, "AssignProcessToJobObject", err);
        }

        return new JobObjectSandbox(job);
    }

    /// <summary>Dispose = 关闭作业句柄 = 作业内全部进程被终止（KILL_ON_JOB_CLOSE）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var job = _job;
        _job = IntPtr.Zero;
        if (job != IntPtr.Zero) CloseHandle(job);
    }

    private static JobObjectSandbox? Fail(SandboxPolicy policy, out string? warning, string what, int error)
    {
        var message = $"{what} 失败（Win32 错误 {error}）：{new System.ComponentModel.Win32Exception(error).Message}";
        if (policy.FailClosed) throw new SandboxUnavailableException(message + " 已拒绝在无约束状态下执行。");

        warning = message + " 已降级继续（failclosed=off）。";
        return null;
    }

    private static bool ApplyLimits(IntPtr job, SandboxPolicy policy, out string applied)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        uint flags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var parts = new List<string> { "kill_on_close" };

        if (policy.MaxActiveProcesses > 0)
        {
            flags |= JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
            info.BasicLimitInformation.ActiveProcessLimit = (uint)policy.MaxActiveProcesses;
            parts.Add($"procs<={policy.MaxActiveProcesses}");
        }

        if (policy.MaxJobMemoryBytes > 0)
        {
            flags |= JOB_OBJECT_LIMIT_JOB_MEMORY;
            info.JobMemoryLimit = (UIntPtr)(ulong)policy.MaxJobMemoryBytes;
            parts.Add($"mem<={policy.MaxJobMemoryBytes / 1024 / 1024}MB");
        }

        info.BasicLimitInformation.LimitFlags = flags;
        applied = string.Join(",", parts);

        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            return SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;

    private const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008;
    private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x00000200;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// 进程是否已经在某个作业对象里（hJob=NULL 表示查任意 Job）。
    /// 用于区分「CI 外层 Job 嵌套受限」(合法降级) 与「真正的权限错误」(fail-closed)。
    /// 调用失败时返回 false —— 保守处理，不吞错误。
    /// </summary>
    private static bool IsProcessInJob(IntPtr processHandle)
    {
        try { return IsProcessInJob(processHandle, IntPtr.Zero, out var inJob) && inJob; }
        catch { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr processHandle, IntPtr hJob, out bool result);
}
