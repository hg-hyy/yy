using System.Runtime.InteropServices;
using SQLitePCL;

namespace Core.Helpers;

/// <summary>
/// SQLite 原生库引导（2026-12-09，麒麟 V10 / glibc 2.31 适配）。
///
/// <para><b>要解决的问题</b>：`SQLitePCLRaw.lib.e_sqlite3` 自带的 <c>libe_sqlite3.so</c>
/// 需要 <c>GLIBC_2.33</c> / <c>GLIBC_2.34</c> 符号，而银河麒麟 V10 SP1 是 glibc **2.31**
/// （实测 <c>ldd libe_sqlite3.so</c> 直接报两个 version not found）。
/// 结果是进程一碰 SQLite 就崩 —— 会话库、向量库、FTS 全废，属于"启动即不可用"。</para>
///
/// <para><b>为什么不是"换 provider"</b>（原计划 <c>SQLite3Provider_sqlite3</c>）：
/// <c>Microsoft.Data.Sqlite.SqliteConnection</c> 的**静态构造函数**会反射调用
/// <c>Batteries_V2.Init()</c>，它把 provider 换回 e_sqlite3 并冻结。
/// 也就是说无论我们先设了什么，第一次 new SqliteConnection 就会被改回去 ——
/// 实测报 <c>The type initializer for 'SqliteConnection' threw</c>，内层就是
/// <c>SetProvider → libe_sqlite3.so not found</c>。冻结也救不了：冻结之后 Init() 自己抛。</para>
///
/// <para><b>实际做法</b>：保留 e_sqlite3 这个 provider（框架只认它），
/// 用 <see cref="NativeLibrary.SetDllImportResolver"/> 把它的 <c>DllImport("e_sqlite3")</c>
/// **重定向到系统的 <c>libsqlite3.so.0</c>**。provider 的托管代码一行不改，
/// 底下换的只是"哪一份 SQLite 实现"。</para>
///
/// <para><b>只在必须时才动手</b>：先试着加载应用目录里的 <c>libe_sqlite3.so</c>；
/// 能加载就什么都不做（Windows/macOS/openEuler 2.34 等现有环境行为完全不变），
/// 加载不了才切系统库。这样"为了修一台机器"不会悄悄改掉其它所有机器的 SQLite 版本。</para>
///
/// <para><b>开关</b>：<c>TESTSTUDIO_SQLITE</c> = <c>auto</c>（默认，见上）｜
/// <c>system</c>（强制系统库，用于验证）｜<c>bundled</c>（强制内置）。</para>
/// </summary>
public static class SqliteBootstrap
{
    private static readonly object Gate = new();
    private static bool _done;

    /// <summary><c>bundled</c>（内置 e_sqlite3）/ <c>system</c>（重定向到系统库）。</summary>
    public static string Provider { get; private set; } = "未初始化";

    /// <summary>原生 SQLite 版本（取不到为空）。</summary>
    public static string Version { get; private set; } = "";

    /// <summary>切换原因（诊断用；走内置库时为空）。</summary>
    public static string? Note { get; private set; }

    /// <summary>幂等初始化。任何会碰 SQLite 的入口都可以先调，重复调用零成本。</summary>
    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_done) return;
            _done = true;

            try
            {
                var mode = (Environment.GetEnvironmentVariable("TESTSTUDIO_SQLITE") ?? "auto")
                    .Trim().ToLowerInvariant();

                if (mode is "bundled")
                {
                    Provider = "bundled";
                    return;
                }

                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    // Windows/macOS 的内置库一直可用，没有 glibc 门槛这回事
                    Provider = "bundled";
                    return;
                }

                var bundledOk = CanLoadBundled();
                if (bundledOk && mode != "system")
                {
                    Provider = "bundled";
                    return;
                }

                if (TryRedirectToSystem(bundledOk)) return;

                Provider = "bundled";
            }
            catch (Exception ex)
            {
                // 引导绝不抛：失败就让默认路径去报真实错误（错误信息里才带得上"哪个功能要 SQLite"）
                Provider = "bundled";
                Note = $"引导失败（{ex.GetType().Name}: {ex.Message}），沿用内置库";
            }
        }
    }

    /// <summary>应用目录里的内置 <c>libe_sqlite3.so</c> 能不能真的加载（glibc 太旧时加载失败）。</summary>
    private static bool CanLoadBundled()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "libe_sqlite3.so");
            if (!File.Exists(path)) return true;   // 没有内置副本（框架依赖部署）⇒ 不该由我们判死

            if (!NativeLibrary.TryLoad(path, out var handle)) return false;

            NativeLibrary.Free(handle);
            return true;
        }
        catch { return true; }
    }

    /// <summary>
    /// 把 provider 的原生库名重定向到系统 SQLite。成功返回 true。
    /// <para>顺序很重要：先验证系统库真能加载并读出版本，再装解析器 ——
    /// 解析器装上就回不去了，不能"先装了再试"。</para>
    /// </summary>
    private static bool TryRedirectToSystem(bool bundledOk)
    {
        var systemLib = FindSystemLibrary();
        if (systemLib is null)
        {
            Note = "找不到系统 libsqlite3.so.0，沿用内置库";
            return false;
        }

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(SQLite3Provider_e_sqlite3).Assembly, (name, _, _) =>
            {
                // provider 里所有 P/Invoke 的库名都是 e_sqlite3；只接这一个，别的一律交回默认
                if (!string.Equals(name, "e_sqlite3", StringComparison.Ordinal)) return IntPtr.Zero;
                return NativeLibrary.TryLoad(systemLib, out var handle) ? handle : IntPtr.Zero;
            });

            Version = ReadVersion(systemLib);
            Provider = "system";
            Note = bundledOk
                ? "按 TESTSTUDIO_SQLITE=system 强制使用系统 SQLite"
                : $"内置 libe_sqlite3.so 无法加载（glibc 过旧），改用系统 SQLite {Version}";
            return true;
        }
        catch (Exception ex)
        {
            Note = $"重定向系统 SQLite 失败（{ex.GetType().Name}: {ex.Message}），沿用内置库";
            return false;
        }
    }

    /// <summary>找系统 SQLite：优先 SONAME（运行时包只带 <c>.so.0</c>，没有 -dev 的 <c>.so</c> 软链）。</summary>
    private static string? FindSystemLibrary()
    {
        foreach (var candidate in new[]
                 {
                     "libsqlite3.so.0", "libsqlite3.so",
                     "/usr/lib/x86_64-linux-gnu/libsqlite3.so.0",
                     "/usr/lib64/libsqlite3.so.0",
                     "/lib/x86_64-linux-gnu/libsqlite3.so.0",
                 })
        {
            try
            {
                if (NativeLibrary.TryLoad(candidate, out var handle))
                {
                    NativeLibrary.Free(handle);
                    return candidate;
                }
            }
            catch { /* 继续找下一个 */ }
        }

        return null;
    }

    /// <summary>直接对原生库调一次 <c>sqlite3_libversion()</c>（不经 provider，避免污染状态）。</summary>
    private static string ReadVersion(string library)
    {
        try
        {
            var handle = NativeLibrary.Load(library);
            var export = NativeLibrary.GetExport(handle, "sqlite3_libversion");
            var fn = Marshal.GetDelegateForFunctionPointer<LibVersionFn>(export);
            var ptr = fn();
            return ptr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(ptr) ?? "";
        }
        catch { return ""; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr LibVersionFn();
}
