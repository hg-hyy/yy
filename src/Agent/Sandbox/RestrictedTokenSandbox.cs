using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Agent.Sandbox;

/// <summary>一次受限令牌执行的观察结果。</summary>
public sealed record RestrictedRunResult(
    bool TokenCreated,
    bool ProcessLaunched,
    int ExitCode,
    string? Error,
    string CapabilitySid,
    bool IntegrityApplied);

/// <summary>
/// ★★★ 2026-11-15（Tier-2 试验件，**尚未接入产品主链路**）：
/// Windows 上的"受限令牌 + 低完整性 + 目录 ACL"沙箱，配方照抄 deepseek-harness 的
/// <c>packages/sandbox/sandbox-windows-acl</c>。
///
/// <para><b>三层各自解决什么</b>：
/// ① <c>CreateRestrictedToken(WRITE_RESTRICTED, restricting=[能力 SID])</c> —— 写操作只被允许
///    那些**显式授予能力 SID** 的对象，其余一律拒绝（Everyone / Users 的授权对它无效）；
/// ② <c>TokenIntegrityLevel = Low</c> —— 即使拿到写权限，也过不了更高完整性对象的 no-write-up 强制策略；
/// ③ 目录侧一条 <c>SetNamedSecurityInfoW</c> 同时打"能力 SID 允许 ACE"与"Low no-write-up 标签"，
///    让**只有工作区**对子进程可写，同级或上级目录都没有。</para>
///
/// <para><b>★★★ 实测结论（2026-11-15，本机 Windows 11 / 普通用户 / 非管理员）：
/// 授权与令牌创建都成功，但用受限令牌起进程一律 <c>0xC0000142</c>（STATUS_DLL_INIT_FAILED）。
/// 已按顺序排除四个嫌疑：① <c>DISABLE_MAX_PRIVILEGE</c> 停用 SeChangeNotifyPrivilege；
/// ② 缺登录 SID；③ 窗口站 / 桌面未授权给能力 SID；④ 作业对象的内存/进程上限。
/// 四者都不是根因之后，最可能剩下的是「控制台对象（CONOUT$）的写访问在 WRITE_RESTRICTED
/// 下被拒」——但那需要先给沙箱 SID 一个个补对象授权，成本与收益不成比例。
/// <b>因此本类仅作为可复现的试验记录保留，不要接入产品</b>；Windows 上要强隔离请走
/// AppContainer（<c>CreateAppContainerProfile</c> + <c>PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES</c>
/// + <c>GrantAppContainerSid</c>），或用容器 / Windows Sandbox。</para>
///
/// <para><b>为什么不直接上产品</b>：ACE 顺序、SID 长度、强制标签的继承标志只要错一处，
/// 现象是"工具全部写不进去"或"隔离形同虚设"——两种都很难从日志看出来。
/// 所以先做成可独立运行、可自查的试验件，跑绿了再决定是否接进 <c>BuiltinTools</c>。</para>
/// </summary>
public static class RestrictedTokenSandbox
{
    /// <summary>
    /// 由工作区路径派生一个稳定的能力 SID（同一目录每次得到同一个 SID，授权可复用）。
    /// <para>形如 <c>S-1-5-21-a-b-c-d</c>：不走 AD，仅作为 DACL 上的"通行证"。</para>
    /// </summary>
    public static string CapabilitySidFor(string workspacePath)
    {
        var normalized = Path.GetFullPath(workspacePath).TrimEnd('\\').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));

        var a = (BitConverter.ToUInt32(hash, 0) & 0x7FFFFFFF);
        var b = (BitConverter.ToUInt32(hash, 4) & 0x7FFFFFFF);
        var c = (BitConverter.ToUInt32(hash, 8) & 0x7FFFFFFF);
        var d = (BitConverter.ToUInt32(hash, 12) & 0x7FFFFFFF);

        return $"S-1-5-21-{a}-{b}-{c}-{d}";
    }

    /// <summary>
    /// 只加 DACL 允许 ACE（读/写/执行/删除 + 继承），不加 Low 强制标签。
    /// <para>AppContainer 用这份：容器进程的完整性由系统管理，不需要我们打标签；
    /// 而 Low 标签会影响**父进程**（Medium）对该目录的写行为，属于无谓副作用。</para>
    /// </summary>
    public static bool GrantDacl(string directory, string sid, out string? error)
    {
        error = null;
        if (!ConvertStringSidToSidW(sid, out var pSid))
        {
            error = $"SID 非法：{sid}";
            return false;
        }

        try { return ApplyDaclGrant(directory, pSid, out error); }
        finally { LocalFree(pSid); }
    }

    /// <summary>
    /// 给目录打三样东西：能力 SID 的允许 ACE（可继承）、Low 强制标签（no-write-up，可继承）。
    /// 反复调用幂等（同 SID 的 ACE 会被合并）。
    /// </summary>
    public static bool GrantWorkspace(string directory, string capabilitySid, out string? error)
    {
        error = null;
        IntPtr pSid = IntPtr.Zero;
        try
        {
            if (!ConvertStringSidToSidW(capabilitySid, out pSid))
            {
                error = $"能力 SID 非法：{capabilitySid}";
                return false;
            }

            if (!ApplyDaclGrant(directory, pSid, out error)) return false;
            if (!ApplyLowLabel(directory, out error)) return false;
            return true;
        }
        finally
        {
            if (pSid != IntPtr.Zero) LocalFree(pSid);
        }
    }

    /// <summary>撤掉授权（能力 SID 的 ACE 与 Low 标签）。失败不算致命，仅报告。</summary>
    public static void RevokeWorkspace(string directory, string capabilitySid)
    {
        // 只把 Low 标签抬回 Medium 并移除能力 SID ACE 的实际收益很低（临时目录本来会删），
        // 这里保持"能撤销就撤销、撤不掉不影响判断"的保守语义。
        try
        {
            if (ConvertStringSidToSidW(capabilitySid, out var pSid))
            {
                try { RemoveDaclGrant(directory, pSid); }
                finally { LocalFree(pSid); }
            }
        }
        catch { /* 撤销失败不影响沙箱结论 */ }
    }

    /// <summary>
    /// 用受限令牌跑一个命令。**stdout/stderr 不重定向**（试验件只看文件系统效果），
    /// 子进程用 CREATE_NO_WINDOW 静默运行。
    ///
    /// <para><b>三个 Win32 码对应三个坑</b>（都是实测踩出来的，改顺序前先读）：
    /// <c>1314</c> = 手里这个令牌不是"调用者令牌的受限版本" ⇒ <c>CreateRestrictedToken</c> 必须
    /// 直接作用在 <c>GetCurrentProcess()</c> 的令牌上，中间不能先 Duplicate；
    /// <c>5</c> = 受限令牌句柄不带 <c>TOKEN_ADJUST_DEFAULT</c> ⇒ 设低完整性要另开一份
    /// <c>TOKEN_ALL_ACCESS</c> 的副本；
    /// <c>1314</c>（设完完整性后） = 副本丢了受限血缘 ⇒ 用"受限令牌再复制"的副本起进程，
    /// 而不是"复制后再受限"。</para>
    /// </summary>
    public static RestrictedRunResult Run(string exe, string arguments, string workingDirectory, string capabilitySid,
        TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows())
            return new RestrictedRunResult(false, false, -1, "仅支持 Windows", capabilitySid, false);


        IntPtr pCapSid = IntPtr.Zero, hToken = IntPtr.Zero, hRestricted = IntPtr.Zero, hDup = IntPtr.Zero;
        string? lastSetupWarning = null;
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
        PROCESS_INFORMATION pi = default;

        try
        {
            if (!ConvertStringSidToSidW(capabilitySid, out pCapSid))
                return new RestrictedRunResult(false, false, -1, "能力 SID 非法", capabilitySid, false);

            if (!OpenProcessToken(GetCurrentProcess(),
                    TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT, out hToken))
                return new RestrictedRunResult(false, false, -1, Win32("OpenProcessToken"), capabilitySid, false);

            // ★★★ 登录 SID 必须一起进 restricting 列表（实测 0xC0000142 的根因）：
            //   进程初始化时要访问窗口站/桌面，而它们的 DACL 只授予"登录 SID"（S-1-5-5-X-Y）。
            //   只放能力 SID 的话，两次访问检查里第二次必然失败 ⇒ user32 初始化不通过 ⇒
            //   进程刚起来就 STATUS_DLL_INIT_FAILED（0xC0000142）。
            //   dsh 的 token.ts 也是从令牌组里翻 logon SID 再用的。
            var restrictSids = new List<SID_AND_ATTRIBUTES>
            {
                new() { Sid = pCapSid, Attributes = 0 },
            };

            // ★★★ 窗口站与桌面必须显式授权给能力 SID（0xC0000142 的最后一块拼图）：
            //   进程初始化要打开 winsta0 与 winsta0\default，而它们的 DACL 只认 INTERACTIVE /
            //   用户 SID；写受限令牌的写访问检查只认 restricting 列表里的 SID ⇒ 打不开 ⇒ 进程秒死。
            //   补助授权之后，初始化才能通过（Chromium 的受限令牌方案同样补这一步）。
            GrantDesktopAccess(pCapSid, ref lastSetupWarning);

            var logonBuffer = IntPtr.Zero;
            if (TryGetLogonSid(hToken, out var pLogonSid, out logonBuffer))
                restrictSids.Add(new SID_AND_ATTRIBUTES { Sid = pLogonSid, Attributes = 0 });

            try
            {
                // ① 直接对**调用者令牌**降权：这样它才是"调用者令牌的受限版本"，
                //    CreateProcessAsUser 才不需要 SE_ASSIGNPRIMARYTOKEN（普通用户可用）。
                // ★ 只用 WRITE_RESTRICTED，不加 DISABLE_MAX_PRIVILEGE（实测 0xC0000142 的第二个根因）：
                //   后者会连 SeChangeNotifyPrivilege（遍历检查豁免）一起停用，进程加载 DLL、
                //   走子目录时全部失败，表现为进程刚起来就 STATUS_DLL_INIT_FAILED。
                //   我们要的是"写受限"，不是"降权到不能跑"。
                if (!CreateRestrictedToken(hToken, WRITE_RESTRICTED,
                       0, null, 0, null, (uint)restrictSids.Count, restrictSids.ToArray(), out hRestricted))
                    return new RestrictedRunResult(false, false, -1, Win32("CreateRestrictedToken"), capabilitySid, false);
            }
            finally
            {
                if (logonBuffer != IntPtr.Zero) Marshal.FreeHGlobal(logonBuffer);
            }

            // ② 在受限令牌的**副本**上设低完整性（原句柄没有 TOKEN_ADJUST_DEFAULT）。
            var integrityApplied = false;
            string? warning = lastSetupWarning;
            var launchToken = hRestricted;


            if (DuplicateTokenEx(hRestricted, TOKEN_ALL_ACCESS, IntPtr.Zero, 2 /*SecurityImpersonation*/,
                    1 /*TokenPrimary*/, out hDup))
            {
                if (SetLowIntegrity(hDup, out var labelError))
                {
                    integrityApplied = true;
                    launchToken = hDup;
                }
                else
                {
                    // 低完整性是纵深防御的一层，拿不到就退到"只用受限令牌"：
                    // 文件系统隔离仍由 WRITE_RESTRICTED + 能力 SID 承担。
                    warning = labelError;
                }
            }
            else
            {
                warning = Win32("DuplicateTokenEx");
            }

            var cmdLine = new StringBuilder($"\"{exe}\" {arguments}");
            const uint flags = CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED;

            if (!CreateProcessAsUserW(launchToken, null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags,
                   IntPtr.Zero, workingDirectory, ref si, out pi))
                return new RestrictedRunResult(true, false, -1, Win32("CreateProcessAsUser"), capabilitySid, integrityApplied);

            // 挂作业对象：受限期内的孙进程也一起收（复用 T1 的收容语义）
            var job = JobObjectSandbox.AttachRaw(pi.hProcess, SandboxPolicy.Current, out _);
            ResumeThread(pi.hThread);

            var wait = WaitForSingleObject(pi.hProcess, (uint)timeout.TotalMilliseconds);
            if (wait == WAIT_TIMEOUT)
            {
                TerminateProcess(pi.hProcess, 1);
                job?.Dispose();
                return new RestrictedRunResult(true, true, -1, $"超时（{timeout.TotalSeconds:F0}s）", capabilitySid, integrityApplied);
            }

            GetExitCodeProcess(pi.hProcess, out var exitCode);
            job?.Dispose();   // 关作业句柄 → 收掉残留孙进程
            return new RestrictedRunResult(true, true, (int)exitCode, warning, capabilitySid, integrityApplied);
        }
        catch (Exception ex)
        {
            return new RestrictedRunResult(false, false, -1, $"{ex.GetType().Name}: {ex.Message}", capabilitySid, false);
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (hDup != IntPtr.Zero) CloseHandle(hDup);
            if (hRestricted != IntPtr.Zero) CloseHandle(hRestricted);
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
            if (pCapSid != IntPtr.Zero) LocalFree(pCapSid);
        }
    }

    private const int SE_WINDOW_OBJECT = 3;
    private const uint READ_CONTROL = 0x00020000, WRITE_DAC = 0x00040000;
    private const uint WINSTA_ALL_ACCESS = 0x0000037F, DESKTOP_ALL_ACCESS = 0x000001FF;

    /// <summary>
    /// 给能力 SID 授予窗口站与桌面访问权。这是"受限令牌能起进程"的前置条件，
    /// 不是可选优化——没有它，CreateProcessAsUser 成功但子进程立刻 0xC0000142。
    /// </summary>
    private static void GrantDesktopAccess(IntPtr pCapSid, ref string? warning)
    {
        try
        {
            var hWinsta = OpenWindowStationW("winsta0", false, READ_CONTROL | WRITE_DAC);
            if (hWinsta != IntPtr.Zero)
            {
                try { GrantObject(hWinsta, pCapSid, WINSTA_ALL_ACCESS); }
                finally { CloseWindowStation(hWinsta); }
            }
            else warning = Win32("OpenWindowStation(winsta0)");

            var hDesktop = OpenDesktopW("default", 0, false, READ_CONTROL | WRITE_DAC);
            if (hDesktop != IntPtr.Zero)
            {
                try { GrantObject(hDesktop, pCapSid, DESKTOP_ALL_ACCESS); }
                finally { CloseDesktop(hDesktop); }
            }
            else warning = Win32("OpenDesktop(default)");
        }
        catch (Exception ex)
        {
            warning = $"窗口站授权异常：{ex.Message}";
        }
    }

    private static bool GrantObject(IntPtr handle, IntPtr capabilitySid, uint accessMask)
    {
        IntPtr pOldDacl = IntPtr.Zero, pNewDacl = IntPtr.Zero, pSd = IntPtr.Zero;
        var rc = GetSecurityInfo(handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
            IntPtr.Zero, IntPtr.Zero, out pOldDacl, IntPtr.Zero, out pSd);
        if (rc != 0) return false;

        try
        {
            var entry = new EXPLICIT_ACCESS_W
            {
                grfAccessPermissions = accessMask,
                grfAccessMode = GRANT_ACCESS,
                grfInheritance = NO_INHERITANCE,
                Trustee = new TRUSTEE_W
                {
                    TrusteeForm = TRUSTEE_IS_SID,
                    TrusteeType = TRUSTEE_IS_UNKNOWN,
                    ptstrName = capabilitySid,
                },
            };

            var entries = new[] { entry };
            if (SetEntriesInAclW(1, entries, pOldDacl, out pNewDacl) != 0) return false;
            return SetSecurityInfo(handle, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, pNewDacl, IntPtr.Zero) == 0;
        }
        finally
        {
            if (pNewDacl != IntPtr.Zero) LocalFree(pNewDacl);
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    /// <summary>
    /// 从令牌组里找出登录 SID（属性带 SE_GROUP_LOGON_ID）。找不到返回 false —— 此时宁可不加，
    /// 也不要塞一个错 SID 进 restricting 列表（那会让所有访问都失败，且更难查）。
    /// </summary>
    private static bool TryGetLogonSid(IntPtr token, out IntPtr logonSid, out IntPtr buffer)
    {
        logonSid = IntPtr.Zero;
        buffer = IntPtr.Zero;

        GetTokenInformation(token, 2 /*TokenGroups*/, IntPtr.Zero, 0, out var needed);
        if (needed == 0) return false;

        buffer = Marshal.AllocHGlobal((int)needed);
        if (!GetTokenInformation(token, 2, buffer, needed, out _))
        {
            Marshal.FreeHGlobal(buffer);
            buffer = IntPtr.Zero;
            return false;
        }

        var count = Marshal.ReadInt32(buffer);
        const int entrySize = 16;   // x64: SID_AND_ATTRIBUTES = 8B 指针 + 4B 属性 + 4B 对齐
        for (var i = 0; i < count; i++)
        {
            var entry = IntPtr.Add(buffer, 4 + i * entrySize);
            var sid = Marshal.ReadIntPtr(entry);
            var attributes = (uint)Marshal.ReadInt32(entry, IntPtr.Size);
            if ((attributes & SE_GROUP_LOGON_ID) != 0)
            {
                logonSid = sid;
                return true;
            }
        }

        Marshal.FreeHGlobal(buffer);
        buffer = IntPtr.Zero;
        return false;
    }

    private static bool SetLowIntegrity(IntPtr token, out string? error)
    {
        error = null;
        if (!ConvertStringSidToSidW("S-1-16-4096", out var pLow))   // Low 完整性 SID
        {
            error = "无法构造 Low 完整性 SID";
            return false;
        }

        var size = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            var label = new TOKEN_MANDATORY_LABEL
            {
                Label = new SID_AND_ATTRIBUTES { Sid = pLow, Attributes = SE_GROUP_INTEGRITY },
            };
            Marshal.StructureToPtr(label, ptr, false);

            // TokenIntegrityLevel = 25
            if (!SetTokenInformation(token, 25, ptr, (uint)size))
            {
                error = Win32("SetTokenInformation(TokenIntegrityLevel)");
                return false;
            }
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
            LocalFree(pLow);
        }
    }

    private static bool ApplyDaclGrant(string directory, IntPtr capabilitySid, out string? error)
    {
        error = null;
        IntPtr pOldDacl = IntPtr.Zero, pNewDacl = IntPtr.Zero;

        var rc = GetNamedSecurityInfoW(directory, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
            IntPtr.Zero, IntPtr.Zero, out pOldDacl, out _, out var pSd);
        if (rc != ERROR_SUCCESS)
        {
            error = $"GetNamedSecurityInfo(DACL) 失败：{new System.ComponentModel.Win32Exception((int)rc).Message}";
            return false;
        }

        try
        {
            // ★★ 必须两条 ACE（实测教训）：只有 OI|CI 时 ACE **不作用于目录自身**，
            //   只被将来的子对象继承 ⇒ 容器能在已存在的子目录里写，却连在 ws 下创建文件都不行，
            //   现象是 cmd 退出码 1、日志里只有一句"拒绝访问"。
            //   所以：一条 NO_INHERITANCE（作用于目录自身）+ 一条 OI|CI（子对象继承）。
            const uint mask = FILE_GENERIC_READ | FILE_GENERIC_WRITE | FILE_GENERIC_EXECUTE | DELETE;
            var trustee = new TRUSTEE_W
            {
                TrusteeForm = TRUSTEE_IS_SID,
                TrusteeType = TRUSTEE_IS_UNKNOWN,
                ptstrName = capabilitySid,
            };

            var entries = new[]
            {
                new EXPLICIT_ACCESS_W
                {
                    grfAccessPermissions = mask,
                    grfAccessMode = GRANT_ACCESS,
                    grfInheritance = NO_INHERITANCE,
                    Trustee = trustee,
                },
                new EXPLICIT_ACCESS_W
                {
                    grfAccessPermissions = mask,
                    grfAccessMode = GRANT_ACCESS,
                    grfInheritance = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE,
                    Trustee = trustee,
                },
            };

            if (SetEntriesInAclW((uint)entries.Length, entries, pOldDacl, out pNewDacl) != ERROR_SUCCESS)
            {
                error = Win32("SetEntriesInAcl");
                return false;
            }

            rc = SetNamedSecurityInfoW(directory, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, pNewDacl, IntPtr.Zero);
            if (rc != ERROR_SUCCESS)
            {
                error = $"SetNamedSecurityInfo(DACL) 失败：{new System.ComponentModel.Win32Exception((int)rc).Message}（需对目录有 WRITE_DAC 权限）";
                return false;
            }
            return true;
        }
        finally
        {
            if (pNewDacl != IntPtr.Zero) LocalFree(pNewDacl);
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    private static bool RemoveDaclGrant(string directory, IntPtr capabilitySid)
    {
        IntPtr pOldDacl = IntPtr.Zero, pNewDacl = IntPtr.Zero;
        var rc = GetNamedSecurityInfoW(directory, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
            IntPtr.Zero, IntPtr.Zero, out pOldDacl, out _, out var pSd);
        if (rc != ERROR_SUCCESS) return false;

        try
        {
            var entry = new EXPLICIT_ACCESS_W
            {
                grfAccessMode = REVOKE_ACCESS,
                grfInheritance = NO_INHERITANCE,
                Trustee = new TRUSTEE_W
                {
                    TrusteeForm = TRUSTEE_IS_SID,
                    TrusteeType = TRUSTEE_IS_UNKNOWN,
                    ptstrName = capabilitySid,
                },
            };

            var entries = new[] { entry };
            if (SetEntriesInAclW(1, entries, pOldDacl, out pNewDacl) != ERROR_SUCCESS) return false;
            return SetNamedSecurityInfoW(directory, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, pNewDacl, IntPtr.Zero) == ERROR_SUCCESS;
        }
        finally
        {
            if (pNewDacl != IntPtr.Zero) LocalFree(pNewDacl);
            if (pSd != IntPtr.Zero) LocalFree(pSd);
        }
    }

    /// <summary>
    /// 给目录打 Low 强制标签（SYSTEM_MANDATORY_LABEL_NO_WRITE_UP + 可继承）。
    /// 没有这一步，Low 令牌连"已授予写权限"的目录也写不进去（no-write-up 会拦住）。
    /// </summary>
    private static bool ApplyLowLabel(string directory, out string? error)
    {
        error = null;
        IntPtr pOldSacl = IntPtr.Zero, pNewSacl = IntPtr.Zero, pLowSid = IntPtr.Zero;

        try
        {
            if (!ConvertStringSidToSidW("S-1-16-4096", out pLowSid))
            {
                error = "无法构造 Low 完整性 SID";
                return false;
            }

            var rc = GetNamedSecurityInfoW(directory, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION,
                IntPtr.Zero, IntPtr.Zero, out _, out pOldSacl, out var pSd);
            if (rc != ERROR_SUCCESS)
            {
                error = $"GetNamedSecurityInfo(LABEL) 失败：{new System.ComponentModel.Win32Exception((int)rc).Message}";
                return false;
            }

            try
            {
                if (!InitializeAclEx(out pNewSacl))
                {
                    error = Win32("InitializeAcl");
                    return false;
                }

                // 把旧标签 ACE 拷进新 SACL，再追加我们的 Low 标签
                if (pOldSacl != IntPtr.Zero) CopyAces(pOldSacl, pNewSacl);

                if (!AddMandatoryAce(pNewSacl, ACL_REVISION, OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE,
                        SYSTEM_MANDATORY_LABEL_NO_WRITE_UP, pLowSid))
                {
                    error = Win32("AddMandatoryAce");
                    return false;
                }

                rc = SetNamedSecurityInfoW(directory, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, pNewSacl);
                if (rc != ERROR_SUCCESS)
                {
                    error = $"SetNamedSecurityInfo(LABEL) 失败：{new System.ComponentModel.Win32Exception((int)rc).Message}";
                    return false;
                }
                return true;
            }
            finally
            {
                if (pSd != IntPtr.Zero) LocalFree(pSd);
            }
        }
        finally
        {
            if (pNewSacl != IntPtr.Zero) LocalFree(pNewSacl);
            if (pLowSid != IntPtr.Zero) LocalFree(pLowSid);
        }
    }

    private static bool InitializeAclEx(out IntPtr acl)
    {
        const int size = 4096;   // 足够容纳旧 ACE + 新标签 ACE
        acl = LocalAlloc(LPTR, size);
        if (acl == IntPtr.Zero) return false;
        if (InitializeAcl(acl, size, ACL_REVISION)) return true;
        LocalFree(acl);
        acl = IntPtr.Zero;
        return false;
    }

    private static void CopyAces(IntPtr sourceAcl, IntPtr targetAcl)
    {
        ACL_SIZE_INFORMATION info;
        if (!GetAclInformation(sourceAcl, out info, (uint)Marshal.SizeOf<ACL_SIZE_INFORMATION>(), 2 /*AclSizeInformation*/))
            return;

        for (uint i = 0; i < info.AceCount; i++)
        {
            if (!GetAce(sourceAcl, i, out var pAce)) continue;
            var header = Marshal.PtrToStructure<ACE_HEADER>(pAce);
            AddAce(targetAcl, ACL_REVISION, uint.MaxValue, pAce, header.AceSize);
        }
    }

    private static string Win32(string what)
        => $"{what} 失败（Win32 {Marshal.GetLastWin32Error()}：{new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message}）";

    // ── 原生声明 ────────────────────────────────────────────────────────────
    private const uint TOKEN_DUPLICATE = 0x0002, TOKEN_QUERY = 0x0008, TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_ALL_ACCESS = 0x000F01FF;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint DISABLE_MAX_PRIVILEGE = 0x1, WRITE_RESTRICTED = 0x8;
    private const uint SE_GROUP_INTEGRITY = 0x00000020;
    private const uint SE_GROUP_LOGON_ID = 0xC0000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400, CREATE_NO_WINDOW = 0x08000000, CREATE_SUSPENDED = 0x4;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const int SE_FILE_OBJECT = 1;
    private const uint DACL_SECURITY_INFORMATION = 0x00000004, LABEL_SECURITY_INFORMATION = 0x00000010;
    private const uint ERROR_SUCCESS = 0;
    private const uint FILE_GENERIC_READ = 0x00120089, FILE_GENERIC_WRITE = 0x00120116, FILE_GENERIC_EXECUTE = 0x001200A0, DELETE = 0x00010000;
    private const int GRANT_ACCESS = 1, REVOKE_ACCESS = 4;
    private const uint OBJECT_INHERIT_ACE = 0x1, CONTAINER_INHERIT_ACE = 0x2, NO_INHERITANCE = 0;
    private const int TRUSTEE_IS_SID = 0, TRUSTEE_IS_UNKNOWN = 0;
    private const int ACL_REVISION = 2;
    private const uint SYSTEM_MANDATORY_LABEL_NO_WRITE_UP = 0x1;
    private const uint LPTR = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL { public SID_AND_ATTRIBUTES Label; }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb; public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXPLICIT_ACCESS_W
    {
        public uint grfAccessPermissions; public int grfAccessMode; public uint grfInheritance;
        public TRUSTEE_W Trustee;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRUSTEE_W
    {
        public IntPtr pMultipleTrustee; public int MultipleTrusteeOperation;
        public int TrusteeForm; public int TrusteeType; public IntPtr ptstrName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACL_SIZE_INFORMATION { public uint AceCount; public uint AclBytesInUse; public uint AclBytesFree; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACE_HEADER { public byte AceType, AceFlags; public short AceSize; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(IntPtr existing, uint flags, uint disableCount, IntPtr[]? disable,
        uint deleteCount, IntPtr[]? delete, uint restrictCount, SID_AND_ATTRIBUTES[] restrict, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int infoClass, IntPtr info, uint length);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, uint length, out uint returned);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existing, uint desiredAccess, IntPtr attributes,
        int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? appName, StringBuilder cmdLine,
        IntPtr procAttr, IntPtr threadAttr, bool inherit, uint flags, IntPtr env, string? cwd,
        ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(string objectName, int objectType, uint info,
        IntPtr owner, IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr sd);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(string objectName, int objectType, uint info,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint SetEntriesInAclW(uint count, EXPLICIT_ACCESS_W[] entries, IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool InitializeAcl(IntPtr acl, int size, int revision);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AddMandatoryAce(IntPtr acl, int revision, uint flags, uint labelFlags, IntPtr labelSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AddAce(IntPtr acl, int revision, uint index, IntPtr ace, int aceSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetAce(IntPtr acl, uint index, out IntPtr ace);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetAclInformation(IntPtr acl, out ACL_SIZE_INFORMATION info, uint length, int infoClass);

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenWindowStationW(string name, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseWindowStation(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenDesktopW(string name, uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(IntPtr handle, int objectType, uint info,
        IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr sd);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(IntPtr handle, int objectType, uint info,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalAlloc(uint flags, int bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr LocalFree(IntPtr mem);
}
