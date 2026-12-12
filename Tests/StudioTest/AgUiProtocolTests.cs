using System.Text.Json;
using Agent.Web;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// AG-UI 通道的协议契约（2026-11-30 深度审计）。
///
/// <para>两条被审计修复的判据：</para>
/// <list type="number">
/// <item><b>标准 body 必须能用</b>：AG-UI 规范（和 CopilotKit / 官方 SDK）发的是
/// <c>messages:[{role:"user",content:"…"}]</c>，而不是我们自定义的 <c>text</c>。
/// 只认 <c>text</c> 的结果是"对外宣称支持 AG-UI，但标准客户端一个都连不上"（400）。</item>
/// <item><b>同名工具两次调用不能共用一个 callId</b>：否则前端按 <c>toolCallId</c> 归并，
/// 两次调用被合并成一条，参数/结果互相覆盖。</item>
/// </list>
/// </summary>
public class AgUiProtocolTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // ★ 2026-12-01：入参已改由官方 RunAgentInput 承载（messages 是多态，只有 SDK 的
    //   resolver 认得出），所以不能再 JsonSerializer.Deserialize 到 AgUiRequest —— 走同一个入口。
    private static AgentWebHost.AgUiRequest Parse(string json)
        => AgentWebHost.AgUiRequest.Parse(JsonDocument.Parse(json).RootElement);

    private static string CallIdOf(object frame)
    {
        using var doc = JsonDocument.Parse(AgUi.Serialize(frame));
        return doc.RootElement.TryGetProperty("toolCallId", out var v) ? v.GetString() ?? "" : "";
    }

    [Fact]
    public void StandardMessagesArray_IsAccepted()
    {
        var req = Parse("""{"threadId":"t1","runId":"r1","messages":[{"id":"m1","role":"user","content":"你好"}]}""");
        var chat = req.ToChatRequest();

        chat.Text.Should().Be("你好", "AG-UI 标准客户端只发 messages，不发 text");
        chat.Key.Should().Be("t1", "threadId 就是会话 key（多轮靠它保持）");
    }

    [Fact]
    public void PartsArray_ConcatenatesTextParts()
    {
        var req = Parse("""
            {"threadId":"t2","messages":[{"role":"user","content":[
                {"type":"text","text":"甲"},{"type":"text","text":"乙"}]}]}
            """);

        req.ToChatRequest().Text.Should().Be("甲乙");
    }

    [Fact]
    public void SingleTextObject_IsAccepted()
    {
        var req = Parse("""
            {"threadId":"t3","messages":[{"role":"user","content":{"type":"text","text":"单段"}}]}
            """);

        req.ToChatRequest().Text.Should().Be("单段");
    }

    [Fact]
    public void LastUserMessageWins_AssistantTurnsIgnored()
    {
        var req = Parse("""
            {"threadId":"t4","messages":[
                {"role":"user","content":"问一"},
                {"role":"assistant","content":"答一"},
                {"role":"user","content":"问二"}]}
            """);

        req.ToChatRequest().Text.Should().Be("问二", "本轮输入是最后一条 user 消息，不能把历史 assistant 回复当输入");
    }

    [Fact]
    public void LegacyTextField_StillWorks()
    {
        var req = Parse("""{"threadId":"t5","text":"老格式"}""");
        req.ToChatRequest().Text.Should().Be("老格式", "既有前端还在用自定义 text 字段，不能破");
    }

    [Fact]
    public void NoText_StaysEmpty_SoEndpointReturns400()
    {
        Parse("""{"threadId":"t6","messages":[]}""").ToChatRequest().Text.Should().BeEmpty();
        Parse("""{"threadId":"t7"}""").ToChatRequest().Text.Should().BeEmpty();
    }

    [Fact]
    public void ToolTraceWithoutCallId_GetsDistinctIdsPerCall()
    {
        var first = AgUi.FromToolTrace(new AgentToolCallTrace
        {
            ToolName = "run_case",
            Phase = AgentToolCallPhase.Call,
        });
        var second = AgUi.FromToolTrace(new AgentToolCallTrace
        {
            ToolName = "run_case",
            Phase = AgentToolCallPhase.Call,
        });

        first.Should().NotBeEmpty();
        second.Should().NotBeEmpty();

        string a = CallIdOf(first[0]);
        string b = CallIdOf(second[0]);
        a.Should().NotBeNullOrEmpty();
        b.Should().NotBeNullOrEmpty();
        a.Should().NotBe(b, "同名工具两次调用必须各自配对，不能合并成一条");
    }

    [Fact]
    public void ToolTraceResult_EndsBeforeResult()
    {
        var frames = AgUi.FromToolTrace(new AgentToolCallTrace
        {
            ToolName = "run_case",
            CallId = "call-1",
            Phase = AgentToolCallPhase.Result,
            ResultSummary = "ok",
        });

        frames.Should().HaveCount(2);
        AgUi.Serialize(frames[0]).Should().Contain("TOOL_CALL_END");
        AgUi.Serialize(frames[1]).Should().Contain("TOOL_CALL_RESULT");
        CallIdOf(frames[0]).Should().Be("call-1");
        CallIdOf(frames[1]).Should().Be("call-1");
    }

    // ── 前端工具闭环：客户端回传 role:"tool" 的结果注入本轮输入（2026-12-01）──

    [Fact]
    public void ToolResultMessage_IsParsed()
    {
        var req = Parse("""
            {"threadId":"t1","messages":[
              {"id":"m1","role":"user","content":"调用 show_toast"},
              {"id":"m2","role":"tool","toolCallId":"call-1","content":"{\"ok\":true}"}]}
            """);

        req.HasToolResults().Should().BeTrue();

        var results = req.ParseToolResults();
        results.Should().HaveCount(1);
        results[0].CallId.Should().Be("call-1");
        results[0].Content.Should().Be("{\"ok\":true}");
        results[0].Error.Should().BeNull();
    }

    [Fact]
    public void ToolResultContentParts_AreConcatenated()
    {
        var req = Parse("""
            {"threadId":"t1","messages":[
              {"id":"m2","role":"tool","toolCallId":"call-2",
               "content":[{"type":"text","text":"第一段"},{"type":"text","text":"第二段"}]}]}
            """);

        var results = req.ParseToolResults();
        results.Should().HaveCount(1);
        results[0].Content.Should().Be("第一段第二段");
    }

    [Fact]
    public void ToolResultError_IsKeptAlongsideContent()
    {
        var req = Parse("""
            {"threadId":"t1","messages":[
              {"id":"m2","role":"tool","toolCallId":"call-3","content":"部分结果","error":"超时"}]}
            """);

        var results = req.ParseToolResults();
        results[0].Content.Should().Be("部分结果");
        results[0].Error.Should().Be("超时", "规范要求 error 与 content 并存，失败也要保留部分结果");
    }

    [Fact]
    public void PendingMatch_TakesPriorityOverHistory()
    {
        // 客户端整段重发历史：老结果（call-old）与新结果（call-new）都在
        var req = Parse("""
            {"threadId":"t1","messages":[
              {"id":"m1","role":"assistant","content":""},
              {"id":"m2","role":"tool","toolCallId":"call-old","content":"旧的"},
              {"id":"m3","role":"assistant","content":""},
              {"id":"m4","role":"tool","toolCallId":"call-new","content":"新的"},
              {"id":"m5","role":"user","content":"继续"}]}
            """);

        var results = req.ParseToolResults(id => id == "call-new");
        results.Should().HaveCount(1, "只认上一轮登记过、还没消费的 id，不能把历史结果全塞一遍");
        results[0].Content.Should().Be("新的");
    }

    [Fact]
    public void Fallback_TakesOnlyResultsAfterLastAssistant()
    {
        // 服务端重启过 ⇒ 没有 pending 可匹配，退回"最后一条 assistant 之后的新增结果"
        var req = Parse("""
            {"threadId":"t1","messages":[
              {"id":"m1","role":"tool","toolCallId":"call-old","content":"旧的"},
              {"id":"m2","role":"assistant","content":""},
              {"id":"m3","role":"tool","toolCallId":"call-new","content":"新的"}]}
            """);

        var results = req.ParseToolResults(_ => false);
        results.Should().HaveCount(1);
        results[0].CallId.Should().Be("call-new");
    }

    [Fact]
    public void Block_DeclaresBoundaryAndSupersedesPlaceholder()
    {
        var block = AgentWebHost.AgUiRequest.BuildToolResultBlock(
            [new AgUiToolResult("call-9", "{\"ok\":true}", null)]);

        block.Should().Contain("【客户端工具执行结果");
        block.Should().Contain("【结果结束】");
        block.Should().Contain("call-9");
        block.Should().Contain("以此为准",
            "上一轮模型看到的是「已登记、由客户端执行」的占位结果，必须声明真实结果覆盖它");
        block.Should().Contain("不要重复请求执行同一个工具");
    }

    [Fact]
    public void NoToolMessages_MeansNothingToInject()
    {
        var req = Parse("""{"threadId":"t1","messages":[{"id":"m1","role":"user","content":"你好"}]}""");
        req.HasToolResults().Should().BeFalse();
        req.ParseToolResults().Should().BeEmpty();
    }

    // ── 多模态 part → AIContent（2026-12-01：Agent 侧真的"吃"图，不再只是一句"已忽略"）──
    //
    // 判据：① 图片/音频/文档 part 变成模型能吃的 DataContent / UriContent / TextContent；
    //      ② 送不进去的东西（视频 / provider 句柄 / 模型不吃非文本）必须逐条说明，
    //         静默丢弃＝调用方以为模型看见了图，回答牛头不对马嘴。

    /// <summary>1×1 透明 PNG 的 base64（魔数 89 50 4E 47，用来验证"没被二次编码"）。</summary>
    private const string Png1x1 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    // 用拼接而不是内插原始字符串：正文里满是 `}}]}]}`，`$$"""` 遇到连续两个 `}` 会报 CS9007
    private static string TextPart(string text) => "{\"type\":\"text\",\"text\":\"" + text + "\"}";

    private static string DataSource(string value, string mime)
        => "{\"type\":\"data\",\"value\":\"" + value + "\",\"mimeType\":\"" + mime + "\"}";

    private static string UrlSource(string url) => "{\"type\":\"url\",\"value\":\"" + url + "\"}";

    private static string FileSource(string handle, string provider)
        => "{\"type\":\"file\",\"value\":\"" + handle + "\",\"provider\":\"" + provider + "\"}";

    private static string MediaPart(string kind, string sourceJson)
        => "{\"type\":\"" + kind + "\",\"source\":" + sourceJson + "}";

    private static AgentWebHost.AgUiRequest WithParts(params string[] parts)
        => Parse("{\"threadId\":\"t-parts\",\"messages\":[{\"role\":\"user\",\"content\":["
                 + string.Join(",", parts) + "]}]}");

    private static AgentWebHost.AgUiRequest WithImagePart(string sourceJson)
        => WithParts(TextPart("看图"), MediaPart("image", sourceJson));

    [Fact]
    public void Base64Image_BecomesDataContent()
    {
        var req = WithImagePart(DataSource(Png1x1, "image/png"));
        var media = req.ExtractMedia();

        media.Contents.Should().HaveCount(1);
        var data = media.Contents[0].Should().BeOfType<DataContent>().Subject;
        data.MediaType.Should().Be("image/png");
        // 必须是原始 PNG 魔数，不能被 WPF 那条老路（ImageHelper 统一转 JPEG）压过
        data.Data.Span[..4].ToArray().Should().Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 });

        media.Notes.Should().BeEmpty("图片已经送进模型，就不该再说「已忽略」");
        req.ToChatRequest().Text.Should().Be("看图", "文本 part 与媒体 part 各走各的路");
    }

    [Fact]
    public void DataUriForm_IsAccepted()
    {
        // 浏览器 FileReader.readAsDataURL 直接给整条 data URI，不是裸 base64
        var req = WithImagePart(DataSource("data:image/png;base64," + Png1x1, "image/png"));

        var media = req.ExtractMedia();
        media.Contents.Should().HaveCount(1, "data URI 前缀要先剥掉再解码");
        media.Notes.Should().BeEmpty();
    }

    [Fact]
    public void BrokenBase64_IsReportedNotDropped()
    {
        var req = WithImagePart(DataSource("AAA", "image/png"));
        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle().Which.Should().Contain("无法解码",
            "解不开也要说清楚，不能让调用方以为图发出去了");
    }

    [Fact]
    public void UrlImage_BecomesUriContent()
    {
        var req = WithImagePart(UrlSource("https://example.com/shot.png"));
        var media = req.ExtractMedia();

        var uri = media.Contents[0].Should().BeOfType<UriContent>().Subject;
        uri.Uri.ToString().Should().Be("https://example.com/shot.png");
        uri.MediaType.Should().Be("image/png", "mimeType 缺省时按扩展名补");
    }

    [Fact]
    public void LocalFileUrl_IsRefused()
    {
        var req = WithImagePart(UrlSource("file:///C:/Windows/win.ini"));
        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty("file:// 等于让模型端点去读服务端本地文件");
        media.Notes.Should().ContainSingle().Which.Should().Contain("http/https");
    }

    [Fact]
    public void ProviderHandle_IsExplainedNotFetched()
    {
        // 规范明写：file source 的句柄只有签发它的 provider 能解，其他方 MUST NOT fetch
        var req = WithImagePart(FileSource("file-abc", "openai"));
        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle().Which.Should().Contain("provider").And.Contain("openai");
    }

    [Fact]
    public void TextDocument_IsInlinedEvenWhenModelRejectsMedia()
    {
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("# 需求\n登录要能免密"));
        var req = WithParts(TextPart("看文档"), MediaPart("document", DataSource(b64, "text/markdown")));

        var media = req.ExtractMedia(acceptsMedia: false);
        var text = media.Contents.Should().ContainSingle().Subject.Should().BeOfType<TextContent>().Subject;
        text.Text.Should().Contain("登录要能免密", "纯文本文档内联成文本，只吃文本的模型也能用");
        media.Notes.Should().BeEmpty();
    }

    [Fact]
    public void Video_IsNotSentAndSaysSo()
    {
        var b64 = Convert.ToBase64String([0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70]);
        var req = WithParts(MediaPart("video", DataSource(b64, "video/mp4")));

        var media = req.ExtractMedia();
        media.Contents.Should().BeEmpty("当前链路没有视频入口，硬塞只会换来一个 400");
        media.Notes.Should().ContainSingle().Which.Should().Contain("视频");
    }

    [Fact]
    public void Audio_IsPassedThrough()
    {
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("fake-mp3"));
        var req = WithParts(MediaPart("audio", DataSource(b64, "audio/mpeg")));

        req.ExtractMedia().Contents.Should().ContainSingle()
            .Which.Should().BeOfType<DataContent>()
            .Which.MediaType.Should().Be("audio/mpeg");
    }

    [Fact]
    public void TextOnlyModel_GetsNoBinaryButIsTold()
    {
        // GLM coding 端点：content 只接受 type=text（400 code 1210，curl 实测）
        var req = WithImagePart(DataSource(Png1x1, "image/png"));

        var media = req.ExtractMedia(acceptsMedia: false);
        media.Contents.Should().BeEmpty();
        media.PartCount.Should().Be(1, "附件确实发了，只是模型不吃 —— 不能因此判成「什么都没发」而 400");
        media.Notes.Should().ContainSingle().Which.Should().Contain("已跳过");

        req.BuildContextPrefix(acceptsMedia: false).Should().Contain("没有送进模型");
    }

    [Fact]
    public void ImageOnlyRequest_IsLegal()
    {
        // "只发一张图、一个字不打"是合法请求：ChatCore 的 400 判定要看 Contents 而不是只看 Text
        var req = WithParts(MediaPart("image", DataSource(Png1x1, "image/png")));

        req.ToChatRequest().Text.Should().BeEmpty();
        req.ExtractMedia().Contents.Should().ContainSingle("没有文字但有图，仍然要送进模型");
    }

    [Fact]
    public void HistoryImages_AreNotResent()
    {
        // 客户端每轮把整段历史重发一遍；历史里的图片再转一次＝每轮重传同一批图
        var req = Parse("{\"threadId\":\"t-h\",\"messages\":["
            + "{\"role\":\"user\",\"content\":[" + MediaPart("image", DataSource(Png1x1, "image/png")) + "]},"
            + "{\"role\":\"assistant\",\"content\":\"看到了\"},"
            + "{\"role\":\"user\",\"content\":\"再说一次\"}]}");

        req.ToChatRequest().Text.Should().Be("再说一次");
        req.ExtractMedia().Contents.Should().BeEmpty("只取最后一条 user 的 part，历史图片不重发");
    }

    // ── 音频：只有 wav/mp3 能真的到模型，其余由 AudioTranscoder 转（2026-12-01 实测）──
    //
    // Microsoft.Extensions.AI.OpenAI 的 input_audio 只认 audio/wav 与 audio/mpeg；
    // 其他音频 mime **在 SDK 里静默消失**（请求体里那一项直接没了，不报错）。
    // 浏览器的 MediaRecorder 默认产出的正是 audio/webm;codecs=opus ⇒ 必须在本机解成 PCM 再包 wav，
    // 否则"模型只看到一句『这段录音说了什么』"然后开始编。

    [Fact]
    public void Audio_Mp3Alias_IsNormalizedToMpeg()
    {
        var req = WithParts(MediaPart("audio", DataSource("AQID", "audio/mp3")));

        var media = req.ExtractMedia();
        media.Contents.Should().ContainSingle().Which.Should().BeOfType<DataContent>()
            .Which.MediaType.Should().Be("audio/mpeg", "SDK 只认 audio/mpeg，写 audio/mp3 会被整项丢掉");
        media.Notes.Should().BeEmpty();
    }

    [Fact]
    public void Audio_BrowserDefaultWebm_IsTranscodedToWav()
    {
        // 真实 MediaRecorder 产物（Chromium 实录的 440Hz 正弦）
        var webm = Convert.ToBase64String(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", "tone-1s.webm")));
        var req = WithParts(MediaPart("audio", DataSource(webm, "audio/webm;codecs=opus")));

        var media = req.ExtractMedia();
        var data = media.Contents.Should().ContainSingle().Which.Should().BeOfType<DataContent>().Subject;

        data.MediaType.Should().Be("audio/wav", "webm 只有解成 PCM 再包 wav 才能进 input_audio");
        data.Data.Length.Should().BeGreaterThan(16_000, "1.2 秒 16kHz 单声道 ≈ 38KB；太小说明只凑了个空文件头");
        media.Notes.Should().BeEmpty("转码成功不该再写「已忽略」");
    }

    [Fact]
    public void Audio_BrokenWebm_IsExplainedNotDropped()
    {
        // 只有 8 字节 EBML 头的坏文件：解不出音轨，必须说清楚
        var webm = Convert.ToBase64String([0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81]);
        var req = WithParts(MediaPart("audio", DataSource(webm, "audio/webm")));

        var media = req.ExtractMedia();
        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle().Which.Should().Contain("wav").And.Contain("mp3");
    }

    [Fact]
    public void Audio_WithoutMime_IsSniffedNotGuessed()
    {
        // 真实 WAV 头：RIFF….WAVE
        var wav = Convert.ToBase64String(
            [0x52, 0x49, 0x46, 0x46, 0x24, 0, 0, 0, 0x57, 0x41, 0x56, 0x45, 0x66, 0x6D, 0x74, 0x20]);
        var ok = WithParts(MediaPart("audio", "{\"type\":\"data\",\"value\":\"" + wav + "\"}"));
        ok.ExtractMedia().Contents.Should().ContainSingle().Which.Should().BeOfType<DataContent>()
            .Which.MediaType.Should().Be("audio/wav", "缺 mimeType 时要按魔数认，不能默认成 mp3");

        // EBML 头（webm）：认出来才可能去解 Opus 音轨（这 8 字节没有音轨 ⇒ 明确说明，不是硬当 mp3 塞）
        var webm = Convert.ToBase64String([0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81]);
        var bad = WithParts(MediaPart("audio", "{\"type\":\"data\",\"value\":\"" + webm + "\"}"));
        var media = bad.ExtractMedia();
        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle().Which.Should().Contain("WebM");
    }

    // ── 跨轮"再看下那张图" ────────────────────────────────────────────────

    [Fact]
    public void HistoricalMedia_IsCountedButNotRefed()
    {
        var req = Parse("{\"threadId\":\"t-ref\",\"messages\":["
            + "{\"role\":\"user\",\"content\":[" + MediaPart("image", DataSource(Png1x1, "image/png")) + "]},"
            + "{\"role\":\"assistant\",\"content\":\"图里是一个登录页\"},"
            + "{\"role\":\"user\",\"content\":\"再看下那张图\"}]}");

        req.ExtractMedia().Contents.Should().BeEmpty("本轮没有新附件");
        req.HistoricalMediaCount().Should().Be(1, "历史里那张图要能被数出来，才好告诉模型「在历史里」");
    }

    [Fact]
    public void MediaReference_TellsModelNotToFabricate()
    {
        var req = Parse("{\"threadId\":\"t-ref\",\"messages\":["
            + "{\"role\":\"user\",\"content\":[" + MediaPart("image", DataSource(Png1x1, "image/png")) + "]},"
            + "{\"role\":\"assistant\",\"content\":\"图里是一个登录页\"},"
            + "{\"role\":\"user\",\"content\":\"再看下那张图\"}]}");

        var prefix = req.BuildContextPrefix();
        prefix.Should().Contain("1 个附件", "说明历史里确实还有一张，不用重发");
        prefix.Should().Contain("不要凭印象", "否则模型会按印象描述图片内容 —— 这是编造");
    }

    [Fact]
    public void MediaReference_WithoutHistory_StaysHonest()
    {
        var req = Parse("""{"threadId":"t-none","messages":[{"role":"user","content":"刚才的录音说了什么？"}]}""");

        var prefix = req.BuildContextPrefix();
        prefix.Should().Contain("没有附带任何附件");
        prefix.Should().Contain("直说没看到");
    }

    [Fact]
    public void OrdinaryQuestion_AddsNoMediaNoise()
    {
        // "画个流程图" 里也有"图"字，但不是在指代附件 —— 不该往每轮上下文里塞提示
        var req = Parse("""{"threadId":"t-plain","messages":[{"role":"user","content":"画个流程图"}]}""");
        req.BuildContextPrefix().Should().BeEmpty();
        AgentWebHost.AgUiRequest.LooksLikeMediaReference("画个流程图").Should().BeFalse();
        AgentWebHost.AgUiRequest.LooksLikeMediaReference("上面那张截图里按钮颜色不对").Should().BeTrue();
    }

    // ── 带附件失败的降级判定（桌面端 ChatPanel 同款退路）────────────────────

    [Fact]
    public void RetryWithoutMedia_OnlyWhenNothingWasEmitted()
    {
        var ex = new InvalidOperationException("400 unsupported content");

        AgUiMediaMapper.ShouldRetryWithoutMedia(ex, mediaCount: 1, emittedAnyOutput: false, cancelled: false)
            .Should().BeTrue();
        AgUiMediaMapper.ShouldRetryWithoutMedia(ex, 1, emittedAnyOutput: true, cancelled: false)
            .Should().BeFalse("SSE 撤不回已经吐出去的正文，重试等于把同一段话说两遍");
        AgUiMediaMapper.ShouldRetryWithoutMedia(ex, mediaCount: 0, false, false)
            .Should().BeFalse("没有附件就没什么可去掉的");
        AgUiMediaMapper.ShouldRetryWithoutMedia(ex, 1, false, cancelled: true)
            .Should().BeFalse("用户点了停止，不能变成「再跑一轮」");
        AgUiMediaMapper.ShouldRetryWithoutMedia(
                new OperationCanceledException(), 1, false, cancelled: false)
            .Should().BeFalse();
    }
}

