using System.Text.Json.Nodes;

namespace WeComBot.Protocol;

/// <summary>
/// 一条用户消息（从 <c>aibot_msg_callback</c> 解析出来的强类型）。
///
/// <para><b>为什么单独建模而不是直接用 JsonNode</b>：网关要拿它做去重、路由、鉴权、配额，
/// 每一处都需要稳定字段名。官方字段名改一次，这里编译期就能发现（JsonNode 则要等运行时
/// 拿到 null 才炸）。</para>
/// </summary>
public sealed record MsgCallback(
    string MsgId,
    string ReqId,
    string? ChatId,
    string ChatType,
    string UserId,
    string MsgType,
    string Text,
    string? CompatSource)
{
    public bool IsGroup => string.Equals(ChatType, "group", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 普通用户消息。<c>compat_info</c> 存在表示来自智能助理调用 / 频道，
    /// 不是人在聊 —— 这类**默认不处理**，否则会出现"自己触发自己"的循环。
    /// </summary>
    public bool IsPlainUserMessage => CompatSource is null;

    /// <summary>能处理的消息类型（P0~P4 只做文本）。</summary>
    public bool IsText => string.Equals(MsgType, AibotMsgType.Text, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 从一帧解析。返回 null 表示"不是可处理的消息"（cmd 不对 / 缺 msgid / 缺发送者）。
    /// <para>缺 <c>msgid</c> 必须拒：它是幂等键，没有它就无法防止重复回复。</para>
    /// </summary>
    public static MsgCallback? TryParse(AibotFrame? frame)
    {
        if (frame is null) return null;
        if (!string.Equals(frame.Cmd, AibotCmd.MsgCallback, StringComparison.Ordinal)) return null;
        if (frame.Body is not JsonObject body) return null;

        var msgId = AibotFrame.GetString(body, "msgid");
        if (string.IsNullOrWhiteSpace(msgId)) return null;

        var userId = body["from"] is JsonObject from ? AibotFrame.GetString(from, "userid") : null;
        if (string.IsNullOrWhiteSpace(userId)) return null;

        var msgType = AibotFrame.GetString(body, "msgtype") ?? "";

        // text 结构体：{ content: "..." }。其它类型（image/file…）没有 text 字段，给空串。
        var text = body["text"] is JsonObject t ? AibotFrame.GetString(t, "content") ?? "" : "";

        var compat = body["compat_info"] is JsonObject ci ? AibotFrame.GetString(ci, "source") : null;

        return new MsgCallback(
            MsgId: msgId,
            ReqId: frame.ReqId ?? "",
            ChatId: AibotFrame.GetString(body, "chatid"),
            ChatType: AibotFrame.GetString(body, "chattype") ?? "single",
            UserId: userId,
            MsgType: msgType,
            Text: text,
            CompatSource: compat);
    }

    /// <summary>
    /// 剥掉群聊里的 <c>@机器人名</c> 前缀并去空白。
    ///
    /// <para><b>为什么必须剥</b>：群里 @ 之后 <c>content</c> 是 <c>"@RobotA hello"</c>。
    /// 不剥的话模型看到的是"有人 @ 了一个叫 RobotA 的人，然后说 hello"，回答会跑偏；
    /// 而"只 @ 不说内容"（剥完为空）应当忽略，否则会回一句"你想问什么"刷屏。</para>
    /// </summary>
    public static string StripMention(string content, string? botName = null)
    {
        if (string.IsNullOrEmpty(content)) return "";

        var text = content.TrimStart();

        // 只处理开头连续的 @xxx（用户可能 @ 多个）
        while (text.StartsWith('@'))
        {
            var sp = text.IndexOfAny([' ', '\u3000', '\n', '\r', '\t']);
            if (sp < 0) return "";              // 整条只有 @xxx ⇒ 没有实际内容
            text = text[(sp + 1)..].TrimStart();
        }

        return text.Trim();
    }
}
