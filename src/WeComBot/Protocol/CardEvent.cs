using System.Text.Json.Nodes;

namespace WeComBot.Protocol;

/// <summary>
/// 模板卡片的按钮点击事件（<c>aibot_event_callback</c> → <c>template_card_event</c>）。
///
/// <para><b>靠什么把"点了哪个按钮"对回"哪一次审批"</b>：官方规定发送时自定义的
/// <c>task_id</c> 会在回调里**原样带回**，按钮的 <c>key</c> 则变成 <c>event_key</c>。
/// 所以 <c>task_id</c> 是这次审批的主键，<c>event_key</c> 只是"允许/拒绝"。</para>
///
/// <para><b>为什么不用 event_key 做主键</b>：同一时刻可能有多个审批在等（两个群、或同群两条消息），
/// event_key 都是 "approve"，分不清是谁点的。</para>
/// </summary>
public sealed record CardEvent(
    string EventKey,
    string TaskId,
    string UserId,
    string? ChatId,
    string CardType)
{
    /// <summary>允许按钮的 key（发送时用同一个常量，避免两边写死不同字符串）。</summary>
    public const string ApproveKey = "approve";

    /// <summary>拒绝按钮的 key。</summary>
    public const string DenyKey = "deny";

    /// <summary>这个点击是"允许"吗（其它一律按拒绝处理 —— fail-closed）。</summary>
    public bool IsApprove => string.Equals(EventKey, ApproveKey, StringComparison.Ordinal);

    /// <summary>
    /// 从事件帧解析。返回 null 表示"不是卡片事件"（进入会话、用户反馈等）。
    /// </summary>
    public static CardEvent? TryParse(AibotFrame? frame)
    {
        if (frame is null) return null;
        if (!string.Equals(frame.Cmd, AibotCmd.EventCallback, StringComparison.Ordinal)) return null;
        if (frame.Body is not JsonObject body) return null;

        if (body["event"] is not JsonObject ev) return null;
        if (AibotFrame.GetString(ev, "eventtype") != "template_card_event") return null;

        if (ev["template_card_event"] is not JsonObject card) return null;

        var eventKey = AibotFrame.GetString(card, "event_key");
        var taskId = AibotFrame.GetString(card, "task_id");
        if (string.IsNullOrWhiteSpace(eventKey) || string.IsNullOrWhiteSpace(taskId)) return null;

        var userId = body["from"] is JsonObject from ? AibotFrame.GetString(from, "userid") : null;

        return new CardEvent(
            EventKey: eventKey,
            TaskId: taskId,
            UserId: userId ?? "",
            ChatId: AibotFrame.GetString(body, "chatid"),
            CardType: AibotFrame.GetString(card, "card_type") ?? "");
    }
}
