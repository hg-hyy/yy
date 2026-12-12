namespace Core.Models;

/// <summary>
/// 工具调用失败的**统一分类**(2026-11-14,借鉴 Agent-Reach 的 error.code / FINAL_CODES).
///
/// <para><b>为什么要有它</b>:中间件原来只把异常拼成一句
/// <c>工具执行失败:{name}.错误原因:{ex.Message}</c> 丢回给模型,
/// 并靠 <c>msg.Contains("timeout")</c> 这类字符串猜要不要重试.后果:
/// ① 模型看不出"该换个选择器"还是"该停下来找人";
/// ② 参数错误,登录墙,限流都与网络抖动同样对待,一律重试一次 —— 既烧 token 又放大风控;
/// ③ 日志里没有稳定标识,事后无法按类型统计失败分布.</para>
///
/// <para><b>与 Agent-Reach 的差异(有意为之)</b>:它把 <c>NOT_FOUND</c> 列为终态
/// (搜不到就是没有,换后端无意义);我们的 <c>NotFound</c> 多来自"元素还没出现",
/// 属时序问题,允许重试一次.这个差异必须写在代码里,否则后人照抄会改坏.</para>
/// </summary>
public enum ToolErrorCode
{
    None,

    /// <summary>参数非法/格式错误:按说明改参数,不要原样重试.</summary>
    BadInput,

    /// <summary>目标不存在(选择器,路径,ID).DOM 场景下常是时序问题,允许重试一次.</summary>
    NotFound,

    /// <summary>缺少运行环境(可执行文件,依赖,浏览器).让用户处理,不要自行安装.</summary>
    NeedSetup,

    /// <summary>需要登录/鉴权(401,403,登录墙).让用户本人登录,绝不索要密码.</summary>
    NeedLogin,

    /// <summary>被限流(429,quota).等待后重试,不要换工具绕过.</summary>
    RateLimited,

    /// <summary>平台风控/验证码.停止自动化,交给用户在官方页面处理.</summary>
    PlatformBlocked,

    /// <summary>超时.</summary>
    Timeout,

    /// <summary>上游/网络/脚本异常(默认分类).</summary>
    UpstreamBroken,

    /// <summary>熔断:同一工具连续失败后被暂停,本轮不要再调它.</summary>
    Busy,

    /// <summary>
    /// **整轮不可继续**(2026-11-18,P1-1):浏览器进程退出,内存超限,工作流中止.
    /// <para>为什么必须是独立 Code 而不是"更严重的 UpstreamBroken":这两件事在统计与
    /// 后续指令上完全不同——UpstreamBroken 的处置是"换个方式再试",Fatal 的处置是
    /// "停下整轮";混在一起就会出现 2026-11-17 那次事故的形态:整轮中断被记成
    /// "16 个页面自己坏了",报告读起来像页面有问题.</para>
    /// </summary>
    Fatal,

    /// <summary>被拒(用户没批 / 规则拦下).不是故障,不要重试,也不该计入失败统计.</summary>
    Denied,
}

/// <summary>
/// 标记"这次失败让整轮跑不下去"的异常(2026-11-18).
/// <para>为什么用接口而不是让 <see cref="ToolError"/> 直接认类型:Core 不能反向依赖 Agent
/// (依赖方向是 Agent → Core).工具侧实现这个接口,分类器只认接口,两边都不用知道对方.</para>
/// </summary>
public interface IFatalToolError
{
    /// <summary>给模型与人看的中止原因(要说明"已测数据仍然有效"这类边界).</summary>
    string FatalReason { get; }
}

/// <summary>
/// 一次工具失败的描述.<see cref="Code"/> 用于分支与统计,<see cref="Hint"/> 是**给模型的行为指令**
/// (不是给用户的文案)——模型照着做,才不会进入"原样重试 → 再失败"的死循环.
/// </summary>
public sealed class ToolError
{
    public ToolErrorCode Code { get; init; } = ToolErrorCode.UpstreamBroken;

    /// <summary>原始消息(已截断),保留上游原话便于定位.</summary>
    public string Message { get; init; } = "";

    /// <summary>给模型的行为指令;为空时按 <see cref="Code"/> 取默认值.</summary>
    public string? Hint { get; init; }

    public string EffectiveHint => string.IsNullOrWhiteSpace(Hint) ? DefaultHint(Code) : Hint!;

    /// <summary>
    /// 是否值得**自动**重试一次.
    /// 只包含"换个时机可能成功"的类型;BadInput / NeedLogin / RateLimited / PlatformBlocked
    /// 重试只会放大问题(Agent-Reach 的 FINAL_CODES 同口径).
    /// </summary>
    public bool Retryable => Code is ToolErrorCode.Timeout
        or ToolErrorCode.UpstreamBroken
        or ToolErrorCode.NotFound;

    /// <summary>整轮级别的失败:不是"这一页出错",而是"再往下跑只会更糟".</summary>
    public bool IsFatal => Code == ToolErrorCode.Fatal;

    /// <summary>
    /// 是否计入"连续失败熔断".只对**非调用方过错**的瞬时故障计:
    /// 参数错,找不到元素都可能是模型自己在试,熔断掉它反而让它没法自救.
    /// </summary>
    public bool CountsTowardsBreaker => Code is ToolErrorCode.Timeout or ToolErrorCode.UpstreamBroken;

    /// <summary>回给模型的文本:稳定前缀 + 机器可读 code + 原话 + 行为指令.</summary>
    public string ToAgentText(string? toolName = null)
    {
        var head = string.IsNullOrWhiteSpace(toolName) ? "[tool-error]" : $"[tool-error] tool={toolName}";
        return $"{head} code={Code} retryable={(Retryable ? "yes" : "no")}\n"
               + $"message: {Message}\n"
               + $"hint: {EffectiveHint}";
    }

    public static ToolError Create(ToolErrorCode code, string message, string? hint = null)
        => new() { Code = code, Message = Truncate(message), Hint = hint };

    /// <summary>
    /// 工具返回的文本是不是"它在报错".
    ///
    /// <para><b>为什么要有唯一出处</b>:本仓工具的失败**大多不抛异常**,而是返回一句
    /// "错误:…".这个判断原先散在中间件(<c>LooksFailedText</c>)与各工具里,口径一旦不一致,
    /// 失败就会被算成成功——统计漏计,连续失败不熔断,死信自动销账,三处同时静默出错.</para>
    /// </summary>
    public static bool IsFailureText(string? text)
    {
        var value = (text ?? "").TrimStart();
        if (value.Length == 0) return false;

        return value.StartsWith("错误", StringComparison.Ordinal)
            || value.StartsWith("失败", StringComparison.Ordinal)
            || value.StartsWith("[错误", StringComparison.Ordinal)
            || value.StartsWith("[tool-error]", StringComparison.Ordinal)
            || value.StartsWith("[fatal]", StringComparison.Ordinal);
    }

    /// <summary>
    /// 把工具返回的失败文本归类(2026-11-18,P1-1:异常路径有码,文本路径没有码).
    ///
    /// <para>顺序**从重到轻**:整轮致命 → 被拒 → 限流 → 登录 → 超时 → 找不到 → 缺环境 →
    /// 参数 → 默认上游异常.反过来的话,一条"浏览器进程退出(内存超限)"会被后面的
    /// "超时"规则先吃掉.</para>
    /// </summary>
    public static ToolError FromText(string? text, string? toolName = null)
    {
        string raw = (text ?? "").Trim();
        var lower = raw.ToLowerInvariant();

        foreach (var marker in FatalMarkers)
            if (lower.Contains(marker, StringComparison.Ordinal))
                return Create(ToolErrorCode.Fatal, raw, FatalHint);

        if (Contains(lower, "已取消", "没有批准", "未获批准", "用户拒绝", "已被用户拒绝", "denied"))
            return Create(ToolErrorCode.Denied, raw);

        if (Contains(lower, "429", "rate limit", "too many requests", "限流"))
            return Create(ToolErrorCode.RateLimited, raw);
        if (Contains(lower, "验证码", "captcha", "风控", "cloudflare"))
            return Create(ToolErrorCode.PlatformBlocked, raw);
        if (Contains(lower, "401", "403", "unauthorized", "forbidden", "请登录", "未登录"))
            return Create(ToolErrorCode.NeedLogin, raw);
        if (Contains(lower, "超时", "timeout", "timed out"))
            return Create(ToolErrorCode.Timeout, raw);
        if (Contains(lower, "不存在", "未找到", "找不到", "not found", "404"))
            return Create(ToolErrorCode.NotFound, raw);
        if (Contains(lower, "未安装", "没有安装", "需要安装", "not installed", "缺少依赖", "no such file"))
            return Create(ToolErrorCode.NeedSetup, raw);
        if (Contains(lower, "参数", "格式", "无效", "invalid", "schema"))
            return Create(ToolErrorCode.BadInput, raw);

        return Create(ToolErrorCode.UpstreamBroken, raw);
    }

    /// <summary>
    /// 整轮中止的统一指令.**两条入口(异常 / 文本)必须共用这一份** —— 分两份写过一次,
    /// 结果是异常路径说了"不要重试",文本路径只说"已中止",模型照样逐页重跑.
    /// </summary>
    private const string FatalHint =
        "本轮已中止,**不要逐条重试**(重试只会重复同一个失败).已测到的数据仍然有效," +
        "如实汇报停在哪一步、为什么停,并明确列出**未测**的部分——不许把未测说成通过.";

    /// <summary>整轮致命的文本标记(与 <see cref="IFatalToolError"/> 同口径的两条入口之一).</summary>
    private static readonly string[] FatalMarkers =
    [
        "本轮已中止", "已中止整轮", "整轮中止", "aborted",
        "浏览器进程退出", "process exited", "target closed",
        "内存超限", "out of memory", "内存不足",
    ];

    /// <summary>
    /// 把任意异常归类.**顺序有意义**:先认显式 HTTP 语义(401/403/429/404),再认超时,
    /// 最后才是泛化网络/脚本错误——否则一条 "HTTP 403 (timeout after 30s)" 会被错判成超时.
    /// </summary>
    public static ToolError Classify(Exception ex, bool userCancelled = false)
    {
        // ★ 整轮中止优先于一切:它连"重试"这个选项都不该出现
        if (ex is IFatalToolError fatal)
        {
            return Create(ToolErrorCode.Fatal, fatal.FatalReason, FatalHint);
        }

        if (userCancelled || ex is OperationCanceledException)
        {
            // 用户点了停止:不是故障,也不该自动重试
            return Create(ToolErrorCode.Busy, "调用已被取消（用户停止或会话切换）。",
                "不要重试。当前步骤未完成，如实汇报「被用户中断」即可。");
        }

        var text = ex.Message ?? "";
        var lower = text.ToLowerInvariant();

        if (ex is TimeoutException) return Create(ToolErrorCode.Timeout, text);
        if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            return Create(ToolErrorCode.NeedSetup, text);
        if (ex is ArgumentException || ex is FormatException)
            return Create(ToolErrorCode.BadInput, text);

        if (Contains(lower, "429", "too many requests", "rate limit", "quota"))
            return Create(ToolErrorCode.RateLimited, text);
        if (Contains(lower, "captcha", "验证码", "cloudflare", "just a moment", "security verification"))
            return Create(ToolErrorCode.PlatformBlocked, text);
        if (Contains(lower, "401", "403", "unauthorized", "forbidden", "login required", "请登录", "未登录"))
            return Create(ToolErrorCode.NeedLogin, text);
        if (Contains(lower, "404", "not found", "未找到", "不存在"))
            return Create(ToolErrorCode.NotFound, text);
        if (Contains(lower, "timeout", "timed out", "超时"))
            return Create(ToolErrorCode.Timeout, text);

        return Create(ToolErrorCode.UpstreamBroken, $"{ex.GetType().Name}: {text}");
    }

    private static bool Contains(string lower, params string[] needles)
        => needles.Any(n => lower.Contains(n, StringComparison.Ordinal));

    private static string Truncate(string? text)
    {
        var value = (text ?? "").Trim();
        return value.Length <= 400 ? value : value[..400] + "…";
    }

    private static string DefaultHint(ToolErrorCode code) => code switch
    {
        ToolErrorCode.BadInput =>
            "参数非法。按工具说明修正参数后再试；不要用同样的参数重复调用，也不要绕道去改文件凑结果。",
        ToolErrorCode.NotFound =>
            "目标不存在。核对选择器/路径/ID 后再试一次；仍找不到就换定位方式（快照编号、按文本），不要原样重复。",
        ToolErrorCode.NeedSetup =>
            "缺少运行环境（可执行文件或依赖）。把缺什么如实告诉用户，不要自行安装或改系统配置。",
        ToolErrorCode.NeedLogin =>
            "目标需要登录或鉴权。请让用户本人登录；绝不索要密码，也不要把「需要登录」说成「平台坏了」。",
        ToolErrorCode.RateLimited =>
            "被限流。等一会儿再试，不要换工具绕过限制，也不要连续重试。",
        ToolErrorCode.PlatformBlocked =>
            "平台风控/验证码。停止自动化，请用户在官方页面处理；不要换账号或反复重试。",
        ToolErrorCode.Timeout =>
            "调用超时。先看这一步的页面状态，再决定是缩小范围重试一次还是换方法；不要循环重试。",
        ToolErrorCode.Busy =>
            "该操作当前不可用（已取消或被熔断）。停止重试，把已完成的部分和卡点如实汇报。",
        ToolErrorCode.Fatal =>
            "整轮已中止（进程/内存/工作流级别）。不要重试，如实汇报停点与未覆盖部分。",
        ToolErrorCode.Denied =>
            "用户没有批准（或规则不允许）。不要换个写法绕过去；把需要什么权限说明白，等用户处理。",
        _ =>
            "上游或脚本异常。可以换一种方式重试一次；连续失败就停下来说明卡点，不要用半成品冒充完成。",
    };
}
