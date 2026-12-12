using System.Runtime.InteropServices;
using System.Text;

namespace Agent.Sandbox;

/// <summary>
/// ★★★ 2026-11-15（Tier-2b 试验件，**未接入产品主链路**）：AppContainer 沙箱。
///
/// <para><b>为什么换这条路</b>：受限令牌（<see cref="RestrictedTokenSandbox"/>）在本机实测
/// 一律 <c>0xC0000142</c>，四个假设逐条排除后仍无解——因为那套方案要你手工把窗口站、桌面、
/// 控制台、注册表逐个授权给沙箱 SID，漏一个进程就起不来，而错误码不指向真因。
/// AppContainer 是微软的**能力模型**：进程初始化由系统负责，默认就几乎什么都碰不到，
/// 只额外拿到你显式授予的目录/能力——Edge、Chrome 现在用的是这个，不是裸 restricted token。</para>
///
/// <para><b>机制</b>：<c>CreateAppContainerProfile</c> 得到一个容器 SID（per-user，无需管理员），
/// 用 <c>SetEntriesInAclW</c>/<c>SetNamedSecurityInfoW</c> 把工作区授予它，
/// 再用 <c>PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES</c> 起进程。
/// 容器内进程：① 默认无写权限（除自己的容器存储）；② 拿不到用户令牌里的普通 SID；
/// ③ 令牌不带管理员组（即使父进程是管理员也不继承）。</para>
///
/// <para><b>★★★ 实测结论（2026-11-15，本机 Windows 11 / 普通用户）：
/// profile 创建、SID 派生、目录授权（DACL 两条 ACE + Low 标签）全部成功，进程也能起；
/// 但 <c>cmd.exe</c> 一律 <b>exit=1 且命令未执行</b>——连 <c>/c exit 7</c> 都返回 1。
/// 已排除：工作目录在沙箱内/外、<c>STARTF_USESTDHANDLES</c>（置了更糟）、只加 OI|CI 的 ACE
/// （那会导致连目录自身都不可写，已修成"自身 + 继承"两条）。剩下最可能是
/// <b>控制台对象的创建在 AppContainer 下被拒</b>——而 agent 的 shell / python / 脚本工具
/// 全是控制台程序，这条路因此对**本项目**不可用。</para>
///
/// <para><b>要真正走通需要</b>：用 ConPTY 显式建伪控制台并传句柄，或给容器补控制台对象授权。
/// 这不是"再调几个参数"，是几天的活，且收益只到"文件写隔离"。当前判断：不值得。</para>
///
/// <para><b>保留价值</b>：目录授权那半（DACL + Low 标签）是通用的，将来若用容器方案
/// 或把工具改成非控制台形态，可以直接复用。**不要接入产品主链路。**</para>
/// </summary>
public static class AppContainerSandbox
{
    /// <summary>容器名。固定值让同一台机器上多次运行复用同一个 profile。</summary>
    public const string ProfileName = "TestStudio.Agent.Sandbox";

    /// <summary>一次 AppContainer 执行结果。</summary>
    public sealed record RunResult(bool Launched, int ExitCode, string? Error, string ContainerSid);

    /// <summary>
    /// 确保 profile 存在并返回容器 SID（字符串形式）。已存在时不是错误，改走派生 API。
    /// </summary>
    public static bool TryEnsureProfile(out string sid, out string? error)
    {
        sid = "";
        error = null;
        IntPtr pSid = IntPtr.Zero;

        try
        {
            // HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)
            const int AlreadyExists = unchecked((int)0x800700B7);

            var hr = CreateAppContainerProfile(ProfileName, "TestStudio Agent Sandbox",
                "Isolated execution for agent tools", IntPtr.Zero, 0, out pSid);

            if (hr == AlreadyExists || pSid == IntPtr.Zero)
            {
                hr = DeriveAppContainerSidFromAppContainerName(ProfileName, out pSid);
                if (hr < 0 || pSid == IntPtr.Zero)
                {
                    error = $"派生 AppContainer SID 失败：HRESULT 0x{hr:X8}";
                    return false;
                }
            }
            else if (hr < 0)
            {
                error = $"创建 AppContainer profile 失败：HRESULT 0x{hr:X8}";
                return false;
            }

            if (!ConvertSidToStringSidW(pSid, out var strPtr))
            {
                error = "SID 转字符串失败";
                return false;
            }

            try { sid = Marshal.PtrToStringUni(strPtr) ?? ""; }
            finally { LocalFree(strPtr); }

            return sid.Length > 0;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            if (pSid != IntPtr.Zero) LocalFree(pSid);
        }
    }

    /// <summary>
    /// 把目录授予容器 SID：**DACL 允许 ACE + Low 强制标签**，两步缺一不可。
    /// <para>★ 实测教训：只加 DACL 时容器写不进去（cmd 退出码 1）。因为 AppContainer 进程
    /// 本身跑在**低完整性**上，而用户临时目录是 Medium —— 强制策略的 no-write-up 会在
    /// DACL 之后再把写拦掉。必须给目录打 Low 标签，两边才对齐。</para>
    /// <para>父进程（Medium）往 Low 目录写是允许的（只能向下写，不能向上写），所以不影响产品侧。</para>
    /// </summary>
    public static bool GrantDirectory(string directory, string containerSid, out string? error)
        => RestrictedTokenSandbox.GrantWorkspace(directory, containerSid, out error);

    /// <summary>
    /// 在 AppContainer 内跑一个命令。**不重定向 stdio**（试验件只看文件系统效果）。
    /// </summary>
    public static RunResult Run(string exe, string arguments, string workingDirectory, string containerSid, TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows())
            return new RunResult(false, -1, "仅支持 Windows", containerSid);

        IntPtr pContainerSid = IntPtr.Zero;
        IntPtr attrList = IntPtr.Zero;
        var pi = default(PROCESS_INFORMATION);

        try
        {
            if (!ConvertStringSidToSidW(containerSid, out pContainerSid))
                return new RunResult(false, -1, "容器 SID 非法", containerSid);

            // ① 属性列表：只放一个 SECURITY_CAPABILITIES
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            if (size == IntPtr.Zero)
                return new RunResult(false, -1, Win32("InitializeProcThreadAttributeList(size)"), containerSid);

            attrList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref size))
                return new RunResult(false, -1, Win32("InitializeProcThreadAttributeList"), containerSid);

            var capabilities = new SECURITY_CAPABILITIES
            {
                AppContainerSid = pContainerSid,
                Capabilities = IntPtr.Zero,
                CapabilityCount = 0,
                Reserved = 0,
            };

            // PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES = 0x00020009
            if (!UpdateProcThreadAttribute(attrList, 0, 0x00020009,
                    ref capabilities, (IntPtr)Marshal.SizeOf<SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero))
                return new RunResult(false, -1, Win32("UpdateProcThreadAttribute"), containerSid);

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            si.lpAttributeList = attrList;
            // ★ 不要置 STARTF_USESTDHANDLES（实测：置了且句柄为 NULL，cmd 会立刻 exit=1）。
            //   句柄继承本来就没开（bInheritHandles=false），容器进程也看不到父进程的句柄。

            var cmdLine = new StringBuilder($"\"{exe}\" {arguments}");
            const uint flags = EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW
                               | CREATE_SUSPENDED;

            if (!CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags,
                    IntPtr.Zero, workingDirectory, ref si, out pi))
                return new RunResult(false, -1, Win32("CreateProcess(AppContainer)"), containerSid);

            var job = JobObjectSandbox.AttachRaw(pi.hProcess, SandboxPolicy.Current, out _);
            ResumeThread(pi.hThread);

            var wait = WaitForSingleObject(pi.hProcess, (uint)timeout.TotalMilliseconds);
            if (wait == WAIT_TIMEOUT)
            {
                TerminateProcess(pi.hProcess, 1);
                job?.Dispose();
                return new RunResult(true, -1, $"超时（{timeout.TotalSeconds:F0}s）", containerSid);
            }

            GetExitCodeProcess(pi.hProcess, out var exit);
            job?.Dispose();
            return new RunResult(true, (int)exit, null, containerSid);
        }
        catch (Exception ex)
        {
            return new RunResult(false, -1, $"{ex.GetType().Name}: {ex.Message}", containerSid);
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
            if (pContainerSid != IntPtr.Zero) LocalFree(pContainerSid);
        }
    }

    /// <summary>带伪控制台的 AppContainer 执行结果（含子进程输出，便于诊断）。</summary>
    public sealed record ConPtyRunResult(bool Launched, int ExitCode, string Output, string? Error, string ContainerSid);

    /// <summary>
    /// ★★★ 2026-11-15：**AppContainer + ConPTY** 启动路径。
    ///
    /// <para><b>为什么这条可能成</b>：前面两条路都死在"控制台对象创建被拒"——
    /// 经典控制台要求子进程自己打开 CONOUT$ 等对象授权；而 ConPTY 下子进程拿到的是
    /// 父进程预先建好的**伪控制台句柄**（<c>PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE</c>），
    /// 不需要再去创建/打开控制台对象，于是绕开了那一步。</para>
    ///
    /// <para><b>做法</b>：与 <c>Tools/Services/ConPtyTerminal</c> 同一套属性列表，只是把
    /// 条目数从 1 改成 2，多挂一条 <c>PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES</c>。
    /// 顺序无关，但两条都要在 <c>CreateProcess</c> 之前挂上。</para>
    /// </summary>
    public static ConPtyRunResult RunWithPseudoConsole(string exe, string arguments, string workingDirectory,
        string containerSid, TimeSpan timeout, short cols = 120, short rows = 30)
    {
        if (!OperatingSystem.IsWindows())
            return new ConPtyRunResult(false, -1, "", "仅支持 Windows", containerSid);

        IntPtr pSid = IntPtr.Zero, attr = IntPtr.Zero, hPc = IntPtr.Zero;
        Microsoft.Win32.SafeHandles.SafeFileHandle? inRead = null, inWrite = null, outRead = null, outWrite = null;
        var pi = default(PROCESS_INFORMATION);
        var output = new StringBuilder();

        try
        {
            var useContainer = !string.IsNullOrWhiteSpace(containerSid);
            if (useContainer && !ConvertStringSidToSidW(containerSid, out pSid))
                return new ConPtyRunResult(false, -1, "", "容器 SID 非法", containerSid);

            CreatePipe(out inRead, out inWrite, IntPtr.Zero, 0);
            CreatePipe(out outRead, out outWrite, IntPtr.Zero, 0);

            var hr = CreatePseudoConsole(new COORD { X = cols, Y = rows }, inRead, outWrite, 0, out hPc);
            if (hr != 0)
                return new ConPtyRunResult(false, -1, "", $"CreatePseudoConsole 失败：0x{hr:X}", containerSid);

            // ★ 条目数：2 = 伪控制台 + 安全能力；1 = 只伪控制台（对照用）
            var attrCount = useContainer ? 2 : 1;
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, attrCount, 0, ref size);
            attr = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attr, attrCount, 0, ref size))
                return new ConPtyRunResult(false, -1, "", Win32("InitializeProcThreadAttributeList"), containerSid);

            if (!UpdateProcThreadAttribute(attr, 0, 0x00020016 /*PSEUDOCONSOLE*/,
                    hPc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                return new ConPtyRunResult(false, -1, "", Win32("UpdateProcThreadAttribute(PSEUDOCONSOLE)"), containerSid);

            if (useContainer)
            {
                var caps = new SECURITY_CAPABILITIES { AppContainerSid = pSid };
                if (!UpdateProcThreadAttribute(attr, 0, 0x00020009 /*SECURITY_CAPABILITIES*/,
                        ref caps, (IntPtr)Marshal.SizeOf<SECURITY_CAPABILITIES>(), IntPtr.Zero, IntPtr.Zero))
                    return new ConPtyRunResult(false, -1, "", Win32("UpdateProcThreadAttribute(SECURITY_CAPABILITIES)"), containerSid);
            }

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            si.lpAttributeList = attr;

            var cmdLine = new StringBuilder($"\"{exe}\" {arguments}");
            const uint flags = EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT
                               | CREATE_SUSPENDED;

            if (!CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags,
                    IntPtr.Zero, workingDirectory, ref si, out pi))
                return new ConPtyRunResult(false, -1, "", Win32("CreateProcess(ConPTY+AppContainer)"), containerSid);

            // 父进程不再需要子进程侧的两端
            inRead.Dispose(); inRead = null;
            outWrite.Dispose(); outWrite = null;

            var job = JobObjectSandbox.AttachRaw(pi.hProcess, SandboxPolicy.Current, out _);
            ResumeThread(pi.hThread);

            // 后台读输出：不读会把管道写满，子进程会卡住（与 ConPtyTerminal 同一理由）
            var reader = Task.Run(() =>
            {
                try
                {
                    using var fs = new FileStream(outRead, FileAccess.Read, 4096, false);
                    var buf = new byte[4096];
                    int n;
                    while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        lock (output) output.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
                catch { }
            });

            var wait = WaitForSingleObject(pi.hProcess, (uint)timeout.TotalMilliseconds);
            if (wait == WAIT_TIMEOUT)
            {
                TerminateProcess(pi.hProcess, 1);
                job?.Dispose();
                return new ConPtyRunResult(true, -1, Snapshot(output), $"超时（{timeout.TotalSeconds:F0}s）", containerSid);
            }

            GetExitCodeProcess(pi.hProcess, out var exit);
            job?.Dispose();
            reader.Wait(TimeSpan.FromSeconds(3));

            return new ConPtyRunResult(true, (int)exit, Snapshot(output), null, containerSid);
        }
        catch (Exception ex)
        {
            return new ConPtyRunResult(false, -1, Snapshot(output), $"{ex.GetType().Name}: {ex.Message}", containerSid);
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            inRead?.Dispose(); inWrite?.Dispose(); outRead?.Dispose(); outWrite?.Dispose();
            if (hPc != IntPtr.Zero) ClosePseudoConsole(hPc);
            if (attr != IntPtr.Zero) { DeleteProcThreadAttributeList(attr); Marshal.FreeHGlobal(attr); }
            if (pSid != IntPtr.Zero) LocalFree(pSid);
        }
    }

    private static string Snapshot(StringBuilder sb)
    {
        lock (sb) return sb.ToString();
    }

    /// <summary>删除 profile（清理用；失败不致命）。</summary>
    public static void TryDeleteProfile()
    {
        try { DeleteAppContainerProfile(ProfileName); } catch { }
    }

    private static string Win32(string what)
        => $"{what} 失败（Win32 {Marshal.GetLastWin32Error()}：{new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message}）";

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000, CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000, CREATE_SUSPENDED = 0x4;
    private const uint WAIT_TIMEOUT = 0x00000102;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_CAPABILITIES
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb; public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId;
    }

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        IntPtr capabilities, uint capabilityCount, out IntPtr sid);

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("userenv.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr str);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSidToSidW(string str, out IntPtr sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute,
        ref SECURITY_CAPABILITIES value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out Microsoft.Win32.SafeHandles.SafeFileHandle read,
        out Microsoft.Win32.SafeHandles.SafeFileHandle write, IntPtr attributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, Microsoft.Win32.SafeHandles.SafeFileHandle input,
        Microsoft.Win32.SafeHandles.SafeFileHandle output, uint flags, out IntPtr pseudoConsole);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ClosePseudoConsole(IntPtr pseudoConsole);

    // 同一导出、两种值形态：HPCON 走句柄、SECURITY_CAPABILITIES 走结构体
    [DllImport("kernel32.dll", EntryPoint = "UpdateProcThreadAttribute", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute,
        IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? appName, StringBuilder cmdLine, IntPtr procAttr,
        IntPtr threadAttr, bool inherit, uint flags, IntPtr env, string? cwd,
        ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr p, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr p, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalFree(IntPtr mem);
}
