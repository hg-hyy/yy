using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeComBot.Protocol;

/// <summary>
/// 长连接上的一帧（企微的帧形状统一是 <c>{cmd, headers:{req_id}, body, errcode, errmsg}</c>）。
///
/// <para><b>为什么解析要容错</b>：官方会在 body 里加字段（2026 一年就加过 <c>compat_info</c>、
/// <c>feedback</c>）。用强类型 <c>JsonSerializer.Deserialize&lt;T&gt;</c> 遇到未知字段虽然默认忽略，
/// 但**缺字段时会给 null 而不报错**，等到用的时候才 NRE。这里显式取字段、缺了给默认值，
/// 让"帧不完整"在解析处就可见。</para>
/// </summary>
public sealed class AibotFrame
{
    public string? Cmd { get; init; }
    public string? ReqId { get; init; }
    public int? ErrCode { get; init; }
    public string? ErrMsg { get; init; }
    public JsonNode? Body { get; init; }

    /// <summary>errcode 缺省视为成功（响应帧才带，回调帧没有这个字段）。</summary>
    public bool IsOk => ErrCode is null or 0;

    /// <summary>
    /// 解析一帧。返回 null 表示"不是 JSON 对象"——调用方应当记日志并丢弃，
    /// 而不是抛异常把整条连接打断（一帧坏不该杀死会话）。
    /// </summary>
    public static AibotFrame? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return null;

            return new AibotFrame
            {
                Cmd = GetString(root, "cmd"),
                ReqId = root["headers"] is JsonObject h ? GetString(h, "req_id") : null,
                ErrCode = root["errcode"] is JsonValue ev && ev.TryGetValue<int>(out var code) ? code : null,
                ErrMsg = GetString(root, "errmsg"),
                Body = root["body"],
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? GetString(JsonObject obj, string name)
        => obj[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>
/// 出站帧的构造（订阅 / 流式回复 / 主动推送）。
///
/// <para><b>全部返回 JSON 字符串而不是对象</b>：Transport 只管把字符串丢进 WebSocket，
/// 不需要认识协议；而字符串可以直接在单测里断言（比反序列化回来断言更贴近实际发送内容）。</para>
/// </summary>
public static class AibotFrames
{
    /// <summary>
    /// 订阅（身份校验）。<c>req_id</c> 由调用方生成，响应会透传回来。
    /// <para>★ 官方警告：该请求有频率保护，订阅成功后不要反复发。</para>
    /// </summary>
    public static string Subscribe(string botId, string secret, string reqId) => new JsonObject
    {
        ["cmd"] = AibotCmd.Subscribe,
        ["headers"] = new JsonObject { ["req_id"] = reqId },
        ["body"] = new JsonObject
        {
            ["bot_id"] = botId,
            ["secret"] = secret,
        },
    }.ToJsonString();

    /// <summary>
    /// 流式回复。
    ///
    /// <para><b>三个必须记住的约束</b>（官方文档原文）：</para>
    /// <list type="number">
    /// <item><c>content</c> 是**全量**，不是增量 —— 每次都要把整段文本带上；</item>
    /// <item><c>finish=true</c> 之后该 stream.id 不可再更新；</item>
    /// <item>同一次回调的**所有**回复必须复用回调里的 <c>req_id</c>（不是自己新生成的）。</item>
    /// </list>
    /// </summary>
    public static string RespondStream(string reqId, string streamId, string content, bool finish) => new JsonObject
    {
        ["cmd"] = AibotCmd.RespondMsg,
        ["headers"] = new JsonObject { ["req_id"] = reqId },
        ["body"] = new JsonObject
        {
            ["msgtype"] = AibotMsgType.Stream,
            ["stream"] = new JsonObject
            {
                ["id"] = streamId,
                ["finish"] = finish,
                // ★ 2026-12-11：中间帧降级纯文本，避免半截 Markdown 让手机端文字重叠。
                //   finish 帧发原文（围栏已闭合，可安全渲染）。
                ["content"] = StreamText.ForStream(content, finish),
            },
        },
    }.ToJsonString();

    /// <summary>一次性回复：语义上"说完就结束"，协议上仍是 <c>finish=true</c> 的流式帧。</summary>
    public static string ReplyOnce(string reqId, string streamId, string content)
        => RespondStream(reqId, streamId, content, finish: true);

    /// <summary>
    /// 审批卡片（<c>button_interaction</c> 模板卡片）。
    ///
    /// <para><b>三个关键字段</b>（官方 · 模板卡片类型）：</para>
    /// <list type="bullet">
    /// <item><c>task_id</c>：自定义主键，**回调会原样带回** —— 靠它把点击对回这次审批；
    ///   只能用数字/字母/<c>_-@</c>，≤128 字节。</item>
    /// <item><c>button_list[].key</c>：回调里变成 <c>event_key</c>。</item>
    /// <item><c>card_action.type = 0</c>：整卡不跳转，点击全部交给按钮
    ///   （这是 <c>button_interaction</c> 独有的取值）。</item>
    /// </list>
    ///
    /// <para><b>按钮不写 <c>type</c></b>：默认 0 = 回调按钮；写 <c>type: 1</c> 会变成跳转按钮，
    /// 点了不回调（这是个很隐蔽的坑）。</para>
    ///
    /// <para>⚠️ 走 <c>aibot_respond_msg</c>（复用回调 req_id）。若真机上企微拒绝同一 req_id
    /// 发两种 msgtype，改成 <c>aibot_send_msg</c> + chatid 定位 —— 只需改这一处。</para>
    /// </summary>
    public static string ApprovalCard(
        string reqId,
        string taskId,
        string title,
        string desc,
        IReadOnlyList<(string KeyName, string Value)>? details = null,
        string? warnText = null)
    {
        var buttons = new JsonArray
        {
            new JsonObject { ["text"] = "允许", ["style"] = 1, ["key"] = CardEvent.ApproveKey },
            new JsonObject { ["text"] = "拒绝", ["style"] = 2, ["key"] = CardEvent.DenyKey },
        };

        var card = new JsonObject
        {
            ["card_type"] = "button_interaction",
            ["source"] = new JsonObject { ["desc"] = "yy · TestStudio" },
            ["main_title"] = new JsonObject
            {
                ["title"] = title,
                ["desc"] = desc,
            },
            ["task_id"] = taskId,
            ["button_list"] = buttons,
            ["card_action"] = new JsonObject { ["type"] = 0 },
        };

        if (!string.IsNullOrWhiteSpace(warnText))
            card["sub_title_text"] = warnText;

        if (details is { Count: > 0 })
        {
            var list = new JsonArray();
            foreach (var (keyName, value) in details.Take(6))
            {
                list.Add(new JsonObject
                {
                    ["keyname"] = keyName,
                    ["value"] = value,
                });
            }
            card["horizontal_content_list"] = list;
        }

        return new JsonObject
        {
            ["cmd"] = AibotCmd.RespondMsg,
            ["headers"] = new JsonObject { ["req_id"] = reqId },
            ["body"] = new JsonObject
            {
                ["msgtype"] = "template_card",
                ["template_card"] = card,
            },
        }.ToJsonString();
    }

    /// <summary>
    /// 更新审批卡片为最终态（2026-12-11）：用户点完按钮后 5 秒内必须发，否则卡片
    /// 会一直保持"允许/拒绝"可点击状态留在聊天里。
    ///
    /// <para><b>req_id 必须用事件回调里的</b>，不是原消息回调的 —— 官方规定
    /// <c>aibot_respond_update_msg</c> 透传的是 <c>aibot_event_callback</c> 的 req_id。
    /// <c>task_id</c> 要与被更新的卡片一致。</para>
    ///
    /// <para><b>为什么同时给 replace_text 和改按钮文案</b>：官方 <c>replace_text</c>
    /// 的语义是"按钮替换文案，填写后变灰色不可点击"。把它设为结果、并把按钮文字也改成结果，
    /// 双保险 —— 即使某个客户端版本只认其中一个，用户看到的也是"已处理"而非待审批。</para>
    /// </summary>
    public static string UpdateApprovalCard(
        string eventReqId, string taskId, string decisionText)
    {
        var buttons = new JsonArray
        {
            new JsonObject { ["text"] = decisionText, ["style"] = 1, ["key"] = CardEvent.ApproveKey },
            new JsonObject { ["text"] = decisionText, ["style"] = 2, ["key"] = CardEvent.DenyKey },
        };

        var card = new JsonObject
        {
            ["card_type"] = "button_interaction",
            ["main_title"] = new JsonObject
            {
                ["title"] = "审批已处理",
                ["desc"] = decisionText,
            },
            ["task_id"] = taskId,
            ["button_list"] = buttons,
            ["card_action"] = new JsonObject { ["type"] = 0 },
            ["replace_text"] = decisionText,   // ★ 官方：填了就把按钮变灰、不可点击
        };

        return new JsonObject
        {
            ["cmd"] = AibotCmd.RespondUpdateMsg,
            ["headers"] = new JsonObject { ["req_id"] = eventReqId },
            ["body"] = new JsonObject
            {
                ["response_type"] = "update_template_card",
                ["template_card"] = card,
            },
        }.ToJsonString();
    }

    /// <summary>心跳。官方建议 30 秒一次；帧形状是纯文本 <c>ping</c>（不是 JSON）。</summary>
    public const string Ping = "ping";
}
