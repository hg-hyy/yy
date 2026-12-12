using Core.Services;
using Microsoft.Web.WebView2.Core;
using System.IO;

namespace Shared.Services;

/// <summary>
/// ★ 2026-10-28 路径铁律：WebView2 用户数据目录统一入口。
///
/// 背景（用户要求「删 bin 后拷回 TestStudio 即可 0 丢失还原现场」）：
///   旧实现里多数 WebView2 控件调 <c>EnsureCoreWebView2Async()</c> 不传 Environment，
///   WebView2 SDK 就会在 **bin 根**建 <c>&lt;exe&gt;.WebView2/</c>（约 100MB+），
///   里面有登录 Cookie / Local Storage / Session Storage（电气画布的
///   <c>_electrical_canvas_cache_</c> 就在 sessionStorage）—— 备份 TestStudio 根本带不走。
///
/// 统一规则：
///   · 用户数据根 = <see cref="Core.Services.DataRoot.Resolve"/>（默认 <c>%USERPROFILE%\TestStudio</c>，
///     2026-11-30 起不再埋在 exe 旁边；便携模式放 <c>portable.txt</c> 则仍跟随程序目录）；
///   · 三个 Environment（默认 / Playwright CDP / 编辑器）全在 TestStudio 下；
///   · 本类持有**全局单例缓存**：同一 UserDataFolder 绝不允许被两个 Environment 同时打开，
///     否则 WebView2 直接报错。所有模块（任何能引用 Shared 的项目）都必须走这里。
///   · 用字典缓存 + SemaphoreSlim 串行化创建（async 方法不能用 ref 参数，故不用字段槽位）。
/// </summary>
public static class WebView2EnvironmentProvider
{
    /// <summary>
    /// 用户数据根目录：跟随 <see cref="Core.Services.DataRoot.Resolve"/>。
    /// <para>★★★ 2026-11-30：这里原先是 <c>{BaseDirectory}/TestStudio</c>，绕开了
    /// <c>--data-root</c>——数据根搬家后登录态会留在旧位置，"备份数据根"带不走 Cookie。</para>
    /// </summary>
    public static string AppDataRoot =>
        Core.Services.DataRoot.Resolve();

    public static string DefaultUserDataFolder => Path.Combine(AppDataRoot, "WebView2_Default_Data");
    public static string PlaywrightUserDataFolder => Path.Combine(AppDataRoot, "WebView2_Playwright_Data");
    public static string EditorUserDataFolder => Path.Combine(AppDataRoot, "WebView2_Editor_Data");

    /// <summary>已创建的 Environment 缓存：key = UserDataFolder（同一目录只允许一个实例）。</summary>
    private static readonly Dictionary<string, CoreWebView2Environment> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>创建串行化闸门（CreateAsync 是异步的，必须防并发对同一目录重复创建）。</summary>
    private static readonly SemaphoreSlim InitLock = new(1, 1);

    /// <summary>默认环境：主界面 / 电气画布 / 思维导图 / HTML 预览等（不带调试端口）。</summary>
    public static Task<CoreWebView2Environment> GetDefaultAsync()
        => GetOrCreateAsync(DefaultUserDataFolder,
            "--ignore-certificate-errors --disable-gpu");

    /// <summary>Playwright CDP 专用环境，固定 9222。</summary>
    public static Task<CoreWebView2Environment> GetPlaywrightAsync()
        => GetOrCreateAsync(PlaywrightUserDataFolder,
            "--remote-debugging-port=9222 --ignore-certificate-errors --disable-gpu");

    /// <summary>编辑器 / PDF / Markdown 专用环境，不占调试端口。</summary>
    public static Task<CoreWebView2Environment> GetEditorAsync()
        => GetOrCreateAsync(EditorUserDataFolder,
            "--ignore-certificate-errors --disable-gpu");

    private static async Task<CoreWebView2Environment> GetOrCreateAsync(
        string userDataFolder, string browserArgs)
    {
        // ★★ 2026-11-29(结构性风险)：锁外读 Cache 已删除。Cache 是普通 Dictionary，
        //   锁内写(L73)会触发 resize，锁外 TryGetValue 与之并发 ⇒ 偶发 IndexOutOfRange/
        //   NullReference（被各调用点 catch 吞成"某区域空白/初始化失败"，根因难查）。
        //   现在所有读都在 InitLock 内做双检——三个 env 每进程只建一次，串行化正是期望行为。

        await InitLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // 双检：等锁期间别的线程可能已经建好
            if (Cache.TryGetValue(userDataFolder, out var cached)) return cached;

            Directory.CreateDirectory(userDataFolder);
            CleanLockFiles(userDataFolder);

            var options = new CoreWebView2EnvironmentOptions(browserArgs);
            var created = await CoreWebView2Environment
                .CreateAsync(null, userDataFolder, options)
                .ConfigureAwait(false);

            Cache[userDataFolder] = created;
            return created;
        }
        finally
        {
            InitLock.Release();
        }
    }

    /// <summary>清掉上次异常退出残留的 WebView2 单例锁（不清会让下次启动直接失败）。</summary>
    private static void CleanLockFiles(string folder)
    {
        try
        {
            foreach (var name in new[] { "SingletonLock", "SingletonCookie" })
            {
                var f = Path.Combine(folder, name);
                if (File.Exists(f)) File.Delete(f);
            }
        }
        catch { /* 被占用就跳过，交给 WebView2 自己处理 */ }
    }
}
