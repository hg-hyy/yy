using Newtonsoft.Json;

namespace Core.Models;

/// <summary>
/// ★ 被测系统适配配置（2026-10-29）。
///
/// 为什么需要：
///   本次为跑通两套形态完全不同的被测系统（网关：iframe 承载 + postMessage 跳菜单；
///   管控平台：顶层路由 + 只认真实点击），不得不**改产品源码 6 处**。
///   接一套新系统本应是"配一下"，而不是"改代码"——这些差异本质上是**站点形态**。
///
/// 落地：SiteProfile 由设置页/配置文件给出，LoginService、菜单扫描、quick_navigate 三处消费。
/// </summary>
public class SiteProfile
{
    /// <summary>站点标识（仅用于日志与报告）。</summary>
    [JsonProperty("name")]
    public string Name { get; set; } = "默认站点";

    /// <summary>登录页地址。</summary>
    [JsonProperty("loginUrl")]
    public string LoginUrl { get; set; } = "";

    /// <summary>登录名输入框选择器（默认用产品内置 placeholder）。</summary>
    [JsonProperty("userSelector")]
    public string UserSelector { get; set; } = "input[placeholder='请输入登录名']";

    /// <summary>登录密码输入框选择器。</summary>
    [JsonProperty("passwordSelector")]
    public string PasswordSelector { get; set; } = "input[placeholder='请输入密码']";

    /// <summary>登录按钮选择器（默认按文本）。</summary>
    [JsonProperty("loginButtonSelector")]
    public string LoginButtonSelector { get; set; } = "button:has-text('登录')";

    /// <summary>菜单跳转方式。</summary>
    [JsonProperty("menuJumpMode")]
    public MenuJumpMode JumpMode { get; set; } = MenuJumpMode.Auto;

    /// <summary>业务页承载方式。</summary>
    [JsonProperty("pageCarrier")]
    public PageCarrierMode Carrier { get; set; } = PageCarrierMode.Auto;

    /// <summary>菜单树缓存键正则（前端把菜单写进 localStorage 的键）。</summary>
    [JsonProperty("menuCacheKeyPattern")]
    public string MenuCacheKeyPattern { get; set; } = @"_LOCAL_MENU_LIST$";

    /// <summary>菜单扫描等待秒数（要覆盖登录耗时）。</summary>
    [JsonProperty("menuWaitSeconds")]
    public int MenuWaitSeconds { get; set; } = 60;

    /// <summary>菜单跳转用的 postMessage 名（radp 框架默认 radp::jumpMenu）。</summary>
    [JsonProperty("jumpMessageName")]
    public string JumpMessageName { get; set; } = "radp::jumpMenu";

    /// <summary>登录后判定"已登录"的 URL 路径片段（留空用产品默认）。</summary>
    [JsonProperty("loggedInPathSegments")]
    public List<string> LoggedInPathSegments { get; set; } = new();

    /// <summary>
    /// 站点界面语言（如 <c>zh-CN</c>）。留空或 <c>auto</c> = 不干预，跟随浏览器。
    ///
    /// <para><b>为什么需要这个字段</b>（2026-11-18 实测）：同一个 SUT 在 moli 上
    /// <c>navigator.language</c> 是 <c>en-US</c>，在真 Chromium 上是 <c>zh-CN</c>；
    /// 按 <c>navigator.language</c> 做 i18n 的页面会**整体换语言**（实测登录页
    /// 从「请输入登录名」变成「Please enter your username」）。按文案写的选择器和断言
    /// 会全线失效，而失败信息长得像「SUT 文案不对」——比跑不动更难查。</para>
    ///
    /// <para><b>关键</b>：光改 <c>navigator.language</c> 往往无效，因为站点会把首次
    /// 探测到的语言缓存进 localStorage（实测 SUT 存的是 <c>lang=en-US</c>）。
    /// 两个源头都要改，见 <see cref="LanguageStorageKey"/>。</para>
    /// </summary>
    [JsonProperty("language")]
    public string Language { get; set; } = "";

    /// <summary>
    /// 站点缓存语言的 localStorage 键名（默认 <c>lang</c>）。
    /// 与 <see cref="Language"/> 配合：登录前写入该键，值为 <see cref="Language"/>。
    /// </summary>
    [JsonProperty("languageStorageKey")]
    public string LanguageStorageKey { get; set; } = "lang";

    /// <summary>跨站点判定：scheme+host+port 是否必须一致（默认是，防串站）。</summary>
    [JsonProperty("enforceSameSite")]
    public bool EnforceSameSite { get; set; } = true;

    /// <summary>当前生效的站点配置。</summary>
    public static SiteProfile Current { get; set; } = new SiteProfile();
}

/// <summary>菜单跳转方式。</summary>
public enum MenuJumpMode
{
    /// <summary>自动：先 postMessage，不生效再真实点击（推荐，兼容两种壳）。</summary>
    Auto = 0,
    /// <summary>只用 postMessage（radp 壳）。</summary>
    PostMessage = 1,
    /// <summary>只用真实点击（不认 postMessage 的壳）。</summary>
    Click = 2
}

/// <summary>业务页承载方式。</summary>
public enum PageCarrierMode
{
    /// <summary>自动：按"主框架 URL == 菜单 URL"判定顶层页，否则当 iframe 页。</summary>
    Auto = 0,
    /// <summary>一律 iframe 页。</summary>
    Iframe = 1,
    /// <summary>一律顶层路由页。</summary>
    Top = 2
}
