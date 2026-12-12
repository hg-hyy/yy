using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;

namespace Tools.Services;

public class ConPtyTerminal : IDisposable
{
    #region Win32 API

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CreatePipe(out SafeFileHandle hRead, out SafeFileHandle hWrite,
        IntPtr lpAttr, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string app, string cmd,
        IntPtr procAttr, IntPtr threadAttr, bool inheritHandles,
        int flags, IntPtr env, string dir,
        ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool InitializeProcThreadAttributeList(
        IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UpdateProcThreadAttribute(
        IntPtr list, uint flags, IntPtr attr,
        IntPtr val, IntPtr size, IntPtr prev, IntPtr ret);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int CreatePseudoConsole(
        COORD size, SafeFileHandle hIn, SafeFileHandle hOut,
        uint flags, out IntPtr hPc);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern int ResizePseudoConsole(IntPtr hPc, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern void ClosePseudoConsole(IntPtr hPc);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [StructLayout(LayoutKind.Sequential)]
    struct COORD { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb, _1; // _1 = lpReserved padding
        public IntPtr _2, _3, _4; // lpReserved, lpDesktop, lpTitle
        public int dwX, dwY, dwXSize, dwYSize;
        public int dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    const int EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    const int CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    // ConPTY 尺寸下限：宽 0 会让子进程控制台的启动横幅算出负的 PadRight 宽度
    // （System.ArgumentOutOfRangeException: totalWidth '-17'），必须夹紧。
    const short MinCols = 20;
    const short MinRows = 5;
    const short MaxCols = 500;
    const short MaxRows = 200;
    const IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = (IntPtr)0x00020016;

    #endregion

    private IntPtr _hPc;
    private SafeFileHandle _inputRead, _inputWrite;
    private SafeFileHandle _outputRead, _outputWrite;
    private PROCESS_INFORMATION _pi;
    private Stream _inputStream;
    private Stream _outputStream;
    private CancellationTokenSource _cts = new();

    public event Action<string> OutputReceived;

    public void Start(short cols = 80, short rows = 24,
                      string shell = "powershell.exe",
                      string workDir = null)
    {
        // 1. 创建两对管道
        CreatePipe(out _inputRead, out _inputWrite, IntPtr.Zero, 0);
        CreatePipe(out _outputRead, out _outputWrite, IntPtr.Zero, 0);

        // 2. 创建 ConPTY（尺寸夹紧：0 或负宽会让子进程控制台宽度非法）
        _lastCols = Clamp(cols, MinCols, MaxCols);
        _lastRows = Clamp(rows, MinRows, MaxRows);
        var size = new COORD { X = _lastCols, Y = _lastRows };
        int hr = CreatePseudoConsole(size, _inputRead, _outputWrite, 0, out _hPc);
        if (hr != 0)
            throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{hr:X}");

        // 3. 构建 STARTUPINFOEX
        var si = new STARTUPINFOEX();
        si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();

        IntPtr attrSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
        si.lpAttributeList = Marshal.AllocHGlobal(attrSize);
        InitializeProcThreadAttributeList(si.lpAttributeList, 1, 0, ref attrSize);

        IntPtr pcValue = _hPc;
        UpdateProcThreadAttribute(
            si.lpAttributeList, 0,
            PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
            pcValue, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero);

        // 4. 启动进程（带环境块：关闭 shell 的更新提示，避免横幅在窄终端里崩溃）
        var envBlock = BuildEnvironmentBlock();

        bool ok;
        try
        {
            ok = CreateProcess(null, shell,
                IntPtr.Zero, IntPtr.Zero, false,
                EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, envBlock,
                workDir ?? AppDomain.CurrentDomain.BaseDirectory,
                ref si, out _pi);
        }
        finally
        {
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
        }

        DeleteProcThreadAttributeList(si.lpAttributeList);
        Marshal.FreeHGlobal(si.lpAttributeList);

        if (!ok)
            throw new InvalidOperationException($"CreateProcess failed: {Marshal.GetLastWin32Error()}");

        // 5. 关闭子进程侧的管道端（父进程不需要）
        _inputRead.Close();
        _outputWrite.Close();

        // 6. 建立读写流
        _inputStream = new FileStream(_inputWrite, FileAccess.Write);
        _outputStream = new FileStream(_outputRead, FileAccess.Read);

        // 7. 异步读输出
        Task.Run(() => ReadLoop(_cts.Token));
    }

    private async Task ReadLoop(CancellationToken ct)
    {
        var buf = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _outputStream.ReadAsync(buf, 0, buf.Length, ct);
                if (n == 0) break;
                // ConPTY 输出已是 UTF-8 + ANSI 序列，直接透传给 xterm
                var text = Encoding.UTF8.GetString(buf, 0, n);
                OutputReceived?.Invoke(text);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public void Write(string input)
    {
        if (_inputStream == null) return;
        var bytes = Encoding.UTF8.GetBytes(input);
        _inputStream.Write(bytes, 0, bytes.Length);
        _inputStream.Flush();
    }

    public void Resize(short cols, short rows)
    {
        if (_hPc == IntPtr.Zero) return;

        var safeCols = Clamp(cols, MinCols, MaxCols);
        var safeRows = Clamp(rows, MinRows, MaxRows);
        if (safeCols == _lastCols && safeRows == _lastRows) return;

        _lastCols = safeCols;
        _lastRows = safeRows;
        ResizePseudoConsole(_hPc, new COORD { X = safeCols, Y = safeRows });
    }

    private short _lastCols = -1;
    private short _lastRows = -1;

    /// <summary>当前（夹紧后）的终端尺寸，供测试与诊断使用。</summary>
    public (short Cols, short Rows) Size => (_lastCols, _lastRows);

    /// <summary>子进程 Id；未启动或启动失败时为 0。</summary>
    public int ProcessId => _pi.dwProcessId;

    /// <summary>
    /// ★ 2026-11-15：子进程的原始句柄，供调用方附加约束（例如挂 Windows 作业对象，
    /// 让"关闭句柄即终止整棵进程树"对 ConPTY 子进程同样成立）。
    /// <para>句柄由本类持有并在 <see cref="Dispose"/> 中关闭，调用方**不要**自行 CloseHandle；
    /// 未启动时为 <see cref="IntPtr.Zero"/>。</para>
    /// </summary>
    public IntPtr ProcessHandle => _pi.hProcess;

    /// <summary>子进程是否已退出（未启动时返回 true，避免调用方把"没起来"当成"还在跑"）。</summary>
    public bool HasExited
    {
        get
        {
            if (_pi.hProcess == IntPtr.Zero) return true;
            return WaitForSingleObject(_pi.hProcess, 0) == 0;   // WAIT_OBJECT_0
        }
    }

    /// <summary>
    /// 强制结束子进程。ConPTY 的 ClosePseudoConsole 会向附着进程发关闭事件，
    /// 但对已经卡在原生代码里的进程不一定生效——需要硬停时调这里。
    /// </summary>
    public void Kill()
    {
        if (_pi.hProcess == IntPtr.Zero) return;
        try { TerminateProcess(_pi.hProcess, 1); } catch { }
    }

    private static short Clamp(short value, short min, short max) =>
        value < min ? min : value > max ? max : value;

    /// <summary>
    /// 构造子进程环境块：在当前环境上关闭 shell 的更新检查与遥测。
    /// 更新检查会在启动时按控制台宽度排版横幅，窄窗口下会抛
    /// ArgumentOutOfRangeException（totalWidth 为负），从源头禁掉。
    /// </summary>
    private static IntPtr BuildEnvironmentBlock()
    {
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key) vars[key] = entry.Value as string ?? string.Empty;
        }

        vars["POWERSHELL_UPDATECHECK"] = "Off";
        vars["POWERSHELL_TELEMETRY_OPTOUT"] = "1";

        var builder = new StringBuilder();
        foreach (var pair in vars) builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        builder.Append('\0');

        var bytes = Encoding.Unicode.GetBytes(builder.ToString());
        var block = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, block, bytes.Length);
        return block;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _inputStream?.Dispose();
        _outputStream?.Dispose();
        if (_pi.hProcess != IntPtr.Zero) CloseHandle(_pi.hProcess);
        if (_pi.hThread != IntPtr.Zero) CloseHandle(_pi.hThread);
        if (_hPc != IntPtr.Zero) ClosePseudoConsole(_hPc);
    }
}