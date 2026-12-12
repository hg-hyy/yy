namespace WeComBot.Protocol;

/// <summary>
/// 企微智能机器人长连接的命令名（2026-12-10，官方文档 · 智能机器人长连接）。
///
/// <para><b>为什么集中成常量</b>：企微没有 C# SDK，协议只能手抄。命令名散落在各处时，
/// 官方改名（或拼错）只会在运行时报"未知 cmd"，排查成本极高。这里一处定义，
/// 帧构造与解析都引用它。</para>
/// </summary>
public static class AibotCmd
{
    /// <summary>身份校验（连接建立后第一帧）。</summary>
    public const string Subscribe = "aibot_subscribe";

    /// <summary>用户发消息（群聊 @机器人 / 单聊）。</summary>
    public const string MsgCallback = "aibot_msg_callback";

    /// <summary>事件回调（进入会话、卡片按钮点击、用户反馈）。</summary>
    public const string EventCallback = "aibot_event_callback";

    /// <summary>回复消息（流式就用它，<c>msgtype=stream</c>）。</summary>
    public const string RespondMsg = "aibot_respond_msg";

    /// <summary>回复欢迎语（进入单聊会话时）。</summary>
    public const string RespondWelcome = "aibot_respond_welcome_msg";

    /// <summary>更新模板卡片（用户点按钮之后）。</summary>
    public const string RespondUpdateMsg = "aibot_respond_update_msg";

    /// <summary>主动推送（无回调触发时）。</summary>
    public const string SendMsg = "aibot_send_msg";
}

/// <summary>消息类型（<c>body.msgtype</c>）。</summary>
public static class AibotMsgType
{
    public const string Text = "text";
    public const string Image = "image";
    public const string Mixed = "mixed";
    public const string Voice = "voice";
    public const string File = "file";
    public const string Video = "video";

    /// <summary>回复时用的流式类型（注意：**回复**的 msgtype 是 stream，不是 text）。</summary>
    public const string Stream = "stream";
}
