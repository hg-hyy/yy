using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using Agent.Web;
using FluentAssertions;
using Microsoft.Extensions.AI;
using OpenAI;
using Xunit;

namespace StudioTest;

/// <summary>
/// AG-UI 多模态 part 的**端到端**：part → <c>AIContent</c> → OpenAI 兼容请求体（2026-12-01）。
///
/// <para><b>为什么需要这一组</b>：单元测试能证明"part 变成了 <see cref="DataContent"/>"，
/// 但证明不了"模型听得见" —— 那一步由 <c>Microsoft.Extensions.AI.OpenAI</c> 决定，
/// 它会把不认识的 mime **静默删掉**（请求体里那一项直接消失，不抛异常）。
/// 离线唯一的实证方式就是把真实客户端指向一个假 transport，抓住它写出去的 JSON。</para>
///
/// <para><b>2026-12-01 补：转码后的音频要能"当模型"解回来</b>。光断言请求体里有
/// <c>input_audio</c> 还不够 —— 那只说明"字节送到了"。这里把请求体里的 base64 取出来，
/// 用一个标准 WAV 解码器读它，验证采样率/时长/频率都还是用户录的那段（440Hz 音）。
/// 这一步能过，才谈得上"支持音频的模型听到的是这段声音"。</para>
///
/// <para><b>边界仍然诚实</b>：模型自己有没有听觉，取决于配置里有没有音频模型。
/// 当前四个端点都没有（2026-12-01 查过 <c>/v1/models</c>），所以这里不断言"模型答对了什么"，
/// 只断言"送进去的东西本身是对的"。真模型联调留给 <c>AgUiAudioLiveTests</c>。</para>
/// </summary>
public class AgUiMediaEndToEndTests
{
    private const string WavBase64 = "UklGRiQAAABXQVZFZm10IBAAAAABAAEAESsAABErAAABAAgAZGF0YQAAAAA=";

    /// <summary>夹具：Chromium <c>MediaRecorder</c> 实录的 440Hz 正弦（audio/webm;codecs=opus）。</summary>
    private static string WebmFixture => FixturePath("tone-1s.webm");

    /// <summary>夹具：同一段 440Hz 正弦的 Ogg/Opus 版。</summary>
    private static string OggFixture => FixturePath("tone-1s.ogg");

    private static string FixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name);

    private static string Base64Of(string path) => Convert.ToBase64String(File.ReadAllBytes(path));

    private static AgentWebHost.AgUiRequest Parse(string json)
        => AgentWebHost.AgUiRequest.Parse(JsonDocument.Parse(json).RootElement);

    /// <summary>把一条 AG-UI 请求跑完整条链路，返回真正发往模型端点的请求体。</summary>
    private static Task<string> PayloadFor(string audioMime, string base64)
        => PayloadForParts(
            "{\"type\":\"text\",\"text\":\"这段录音说了什么\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\"" + base64
            + "\",\"mimeType\":\"" + audioMime + "\"}}");

    private static async Task<string> PayloadForParts(string partsJson)
    {
        var req = Parse(
            "{\"threadId\":\"t-media\",\"messages\":[{\"role\":\"user\",\"content\":[" + partsJson + "]}]}");

        var media = req.ExtractMedia();
        var handler = new CapturingHandler();
        var chat = BuildChatClient(handler);

        var message = new ChatMessage(ChatRole.User,
            [new TextContent(req.ToChatRequest().Text), .. media.Contents]);
        await chat.GetResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken);

        return handler.Body;
    }

    private static IChatClient BuildChatClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler);
        var client = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("http://fake.local"),
            Transport = new HttpClientPipelineTransport(http),
        });
        return client.GetChatClient("gpt-4o-audio-preview").AsIChatClient();
    }

    // ── 转码后的音频真的到了模型手里 ────────────────────────────────────────

    [Fact]
    public async Task WebmRecording_IsTranscodedToWav_AndStillSoundsLikeTheSameTone()
    {
        // 浏览器 MediaRecorder 的默认产物。2026-12-01 之前它是被拒绝的（SDK 会静默丢掉 webm），
        // 现在应该在 mapper 里解成 PCM 再包 wav —— 这里一路验到"请求体里的音频能当模型解出来"。
        var body = await PayloadFor("audio/webm;codecs=opus", Base64Of(WebmFixture));

        body.Should().Contain("\"type\":\"input_audio\"", "webm 必须变成 input_audio，否则模型什么都没收到");

        var wav = ExtractInputAudioBytes(body);
        var (rate, channels, pcm) = ParseWav(wav);

        rate.Should().Be(16_000, "转码口径固定 16kHz 单声道，与语音模型对齐");
        channels.Should().Be(1);

        var seconds = pcm.Length / (double)rate;
        seconds.Should().BeInRange(0.7, 1.6, "录了 1.2 秒，转码不该把时长吃掉一截");

        Rms(pcm).Should().BeGreaterThan(0.05, "整段静音就说明解码没成功（只是凑出了一个合法文件头）");
        EstimateFrequency(pcm, rate).Should().BeApproximately(440, 30,
            "录的是 440Hz 正弦；频率对不上说明解的是别的数据（或采样率标错）");
    }

    [Fact]
    public async Task OggOpusRecording_IsTranscodedToWav_AndKeepsTheTone()
    {
        var body = await PayloadFor("audio/ogg", Base64Of(OggFixture));

        body.Should().Contain("\"format\":\"wav\"");
        var (rate, channels, pcm) = ParseWav(ExtractInputAudioBytes(body));

        rate.Should().Be(16_000);
        channels.Should().Be(1);
        EstimateFrequency(pcm, rate).Should().BeApproximately(440, 30);
    }

    [Fact]
    public async Task UnsupportedAudio_IsExplainedInsteadOfSilentlyDropped()
    {
        // FLAC 没有解码器：必须变成一条能读懂的说明，而不是"模型什么都没收到也不说"
        var flac = Convert.ToBase64String([0x66, 0x4C, 0x61, 0x43, 0, 0, 0, 34]);
        var req = Parse(
            "{\"threadId\":\"t-flac\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"听一下\"},{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\""
            + flac + "\",\"mimeType\":\"audio/flac\"}}]}]}");

        var media = req.ExtractMedia();
        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle();
        media.Notes[0].Should().Contain("wav").And.Contain("mp3");
    }

    // ── ① 解不出来：写说明进上下文、不重试（2026-12-02）─────────────────────

    [Fact]
    public void UndecodableAudio_LeavesANoteForTheModel_AndIsNotRetried()
    {
        // 坏掉的 webm（只有 EBML 头）。解不出来时**不重试** —— 同一段字节重发一次，
        // 结果只会一模一样，白花一次调用。唯一正确的动作是把说明写进上下文。
        var bad = Convert.ToBase64String([0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81]);
        var req = Parse(
            "{\"threadId\":\"t-bad-audio\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"这段录音说了什么\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\"" + bad
            + "\",\"mimeType\":\"audio/webm\"}}]}]}");

        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty("解不出来就别硬塞一个坏文件进去（SDK 还会把它整项删掉）");
        media.Notes.Should().ContainSingle().Which
            .Should().Contain("没能交给模型").And.Contain("不要按时长");

        // 纯附件请求被判 400 时看的是 PartCount：附件解码失败也要算"客户端发过东西"，
        // 否则会回一句"text 不能为空"，用户完全看不懂。
        media.PartCount.Should().Be(1);

        // 重试判据看的是**真的送出去了几个**（Contents.Count），不是"客户端发了几个"。
        // 这里一个都没送出去 ⇒ 不该再打一次模型端点。
        AgUiMediaMapper.ShouldRetryWithoutMedia(new InvalidOperationException("400"), media.Contents.Count,
            emittedAnyOutput: false, cancelled: false).Should().BeFalse();
    }

    // ── ③ 超 180 秒：裁掉并说明（2026-12-02）────────────────────────────────

    [Fact]
    public async Task LongNativeWav_IsClippedToThreeMinutes_AndSaysSo()
    {
        // 已经是 wav 的音频原来被**原样透传**：20 分钟的就整条进模型。现在统一按 180 秒裁。
        var wav = TestAudio.BuildWav(seconds: 200);
        var body = await PayloadFor("audio/wav", Convert.ToBase64String(wav));

        var (rate, _, pcm) = ParseWav(ExtractInputAudioBytes(body));
        rate.Should().Be(16_000);
        (pcm.Length / (double)rate).Should().BeApproximately(180, 0.01,
            "200 秒的录音只该送进前 180 秒");
    }

    [Fact]
    public void LongWav_OverTheSinglePartLimit_IsClippedInsteadOfDropped()
    {
        // 400 秒的 16k 单声道 wav 是 12.8MB > 单条 10MB 上限。旧顺序是"先判上限再裁剪"，
        // 于是整条被丢；现在先裁到 5.76MB 再判 —— 用户起码能问出前 3 分钟说了什么。
        var wav = TestAudio.BuildWav(seconds: 400);
        wav.Length.Should().BeGreaterThan(AgUiMediaMapper.MaxPartBytes, "前提：它确实超过单条上限");

        var req = Parse(
            "{\"threadId\":\"t-long-wav\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"这段录音说了什么\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\""
            + Convert.ToBase64String(wav) + "\",\"mimeType\":\"audio/wav\"}}]}]}");

        var media = req.ExtractMedia();

        media.Contents.Should().ContainSingle("裁完就能送，不该整条丢掉");

        var data = media.Contents[0].Should().BeOfType<DataContent>().Subject;
        data.MediaType.Should().Be("audio/wav");
        data.Data.Length.Should().BeLessThan(AgUiMediaMapper.MaxPartBytes);

        media.Notes.Should().ContainSingle().Which
            .Should().Contain("3 分钟").And.Contain("6.7 分钟").And.Contain("没有送进去");
    }

    [Fact]
    public void LongMp3_IsClippedAndExplained()
    {
        // mp3 没有解码器，但**裁剪不需要解码**：按帧边界切就够了。
        var mp3 = TestAudio.BuildMp3(seconds: 200);
        var req = Parse(
            "{\"threadId\":\"t-long-mp3\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"这段录音说了什么\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\""
            + Convert.ToBase64String(mp3) + "\",\"mimeType\":\"audio/mpeg\"}}]}]}");

        var media = req.ExtractMedia();

        var data = media.Contents.Should().ContainSingle().Subject.Should().BeOfType<DataContent>().Subject;
        data.MediaType.Should().Be("audio/mpeg");
        (data.Data.Length % TestAudio.Mp3FrameLength).Should().Be(0, "切在帧中间会让解码器吐噪音");
        (data.Data.Length / TestAudio.Mp3FrameLength * TestAudio.Mp3FrameSeconds)
            .Should().BeInRange(179.9, 180.1);

        // 扫到一半就切了 ⇒ 总时长不可知，说明里不写"共约 X 分钟"，但必须写清只送了前 3 分钟
        media.Notes.Should().ContainSingle().Which
            .Should().Contain("3 分钟").And.Contain("没有送进去");
    }

    [Fact]
    public void ScreenRecordingDeclaredAsAudio_StillUsesItsAudioTrack()
    {
        // 屏幕录制的产物是 video/webm（音轨+视频轨），而客户端可能把它当 audio part 发过来。
        // 按 mime 判"视频"就会把一段**有声音**的录音判成"听不了"。
        var webm = Convert.ToBase64String(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", "screen-audio-plus-video.webm")));

        var req = Parse(
            "{\"threadId\":\"t-screen\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"这段录音说了什么\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\"" + webm
            + "\",\"mimeType\":\"video/webm\"}}]}]}");

        var media = req.ExtractMedia();

        var data = media.Contents.Should().ContainSingle().Subject.Should().BeOfType<DataContent>().Subject;
        data.MediaType.Should().Be("audio/wav");
        var (rate, _, pcm) = ParseWav(data.Data.ToArray());
        EstimateFrequency(pcm, rate).Should().BeApproximately(440, 30,
            "取错轨（或按视频拒掉）这里就解不出那段 440Hz");
    }



    // ── 反向证据：不转码的 webm 在 SDK 里会消失 ──────────────────────────────

    [Fact]
    public async Task WebmWithoutTranscoding_IsDroppedByTheSdk()
    {
        // 这条是**反向证据**：绕过 AgUiMediaMapper，把 webm 直接塞成 DataContent。
        // SDK 会把它从请求体里删掉 —— 不抛异常、不告警，模型只收到一句文字。
        // 正因为这样，mapper 里那层转码不是"优化"，是"能不能听见"的唯一通路。
        var handler = new CapturingHandler();
        var chat = BuildChatClient(handler);

        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, new List<AIContent>
        {
            new TextContent("这段录音说了什么"),
            new DataContent(File.ReadAllBytes(WebmFixture), "audio/webm"),
        })], cancellationToken: TestContext.Current.CancellationToken);

        handler.Body.Should().NotContain("input_audio", "SDK 对未知音频格式是静默丢弃");
        handler.Body.Should().Contain("这段录音说了什么");
    }

    [Fact]
    public async Task WavAudio_ReachesTheRequestBodyAsInputAudio()
    {
        var body = await PayloadFor("audio/wav", WavBase64);

        body.Should().Contain("\"type\":\"input_audio\"",
            "音频必须变成 input_audio —— 这是「模型听得见」的唯一证据");
        body.Should().Contain("\"format\":\"wav\"");
        body.Should().Contain(WavBase64[..24], "已经是 wav 的不该再被转码，原始字节要原样过去");
    }

    [Fact]
    public async Task Mp3Audio_IsSentAsFormatMp3()
    {
        var body = await PayloadFor("audio/mpeg", "SUQzBAAAAAAAI1RTU0UAAAAPAAADTGF2ZjU4LjI5LjEwMAAAAAAAAAAAAAAA");

        body.Should().Contain("\"format\":\"mp3\"", "audio/mpeg 就是 mp3，SDK 自己会写 format=mp3");
    }

    [Fact]
    public async Task PdfDocument_IsSentAsFilePart()
    {
        // 2026-12-01 实测：`DataContent(application/pdf)` 会被 SDK 翻成
        // `{"type":"file","file":{"file_data":"data:application/pdf;base64,…"}}` —— 这是
        // "PDF 真的到了模型手里"的证据。别把它顺手改成"文档一律转文本"：
        // 版式信息（表格/图表）只有 file part 保留。
        var body = await PayloadForParts(
            "{\"type\":\"text\",\"text\":\"看看这份文档\"},"
            + "{\"type\":\"document\",\"source\":{\"type\":\"data\",\"value\":\""
            + Convert.ToBase64String("%PDF-1.4 fake"u8.ToArray())
            + "\",\"mimeType\":\"application/pdf\"}}");

        body.Should().Contain("\"type\":\"file\"", "PDF 走 file part，被丢掉就是静默失明");
        body.Should().Contain("data:application/pdf;base64,");
    }

    [Fact]
    public void DocxDocument_IsExplainedInsteadOfSilentlyDropped()
    {
        // 反向证据 + 修复回归：docx 是 SDK 的**非白名单**类型（实测整项消失）。
        // 所以 mapper 不该把它塞进消息，而要给一条能读懂的说明。
        var docx = Convert.ToBase64String([0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0]);
        var req = Parse(
            "{\"threadId\":\"t-docx\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"看看这份文档\"},"
            + "{\"type\":\"document\",\"source\":{\"type\":\"data\",\"value\":\"" + docx
            + "\",\"mimeType\":\"application/vnd.openxmlformats-officedocument.wordprocessingml.document\"}}]}]}");

        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty("docx 送进去也是白送，SDK 会整项删掉");
        media.Notes.Should().ContainSingle().Which.Should().Contain("PDF").And.Contain("纯文本");
    }

    [Fact]
    public void RemoteAudioUrl_IsExplainedInsteadOfSilentlyDropped()
    {
        // ★ 实测：`UriContent(audio/wav)` 在 SDK 里是整项消失（连 type 都没有）。
        //   旧实现在这里放行 wav/mp3 的 URL ⇒ 调用方以为模型听到了远端录音。
        var req = Parse(
            "{\"threadId\":\"t-url\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"听一下这个\"},"
            + "{\"type\":\"audio\",\"source\":{\"type\":\"url\",\"value\":\"https://example.com/a.wav\","
            + "\"mimeType\":\"audio/wav\"}}]}]}");

        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle().Which.Should().Contain("内联");
    }

    [Fact]
    public void RemotePdfUrl_IsExplainedInsteadOfSilentlyDropped()
    {
        // 同理：只有远端图片能投递（image_url），远端 PDF 一律静默消失。
        var req = Parse(
            "{\"threadId\":\"t-url2\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"看看\"},"
            + "{\"type\":\"document\",\"source\":{\"type\":\"url\",\"value\":\"https://example.com/a.pdf\","
            + "\"mimeType\":\"application/pdf\"}}]}]}");

        var media = req.ExtractMedia();

        media.Contents.Should().BeEmpty();
        media.Notes.Should().ContainSingle().Which.Should().Contain("图片").And.Contain("内联");
    }

    [Fact]
    public async Task RemoteImageUrl_IsSentAsImageUrl()
    {
        // 反向守门：别因为"远端文档送不进去"就把远端图片也一起拦掉。
        var body = await PayloadForParts(
            "{\"type\":\"text\",\"text\":\"看看这张\"},"
            + "{\"type\":\"image\",\"source\":{\"type\":\"url\",\"value\":\"https://example.com/a.png\"}}");

        body.Should().Contain("\"type\":\"image_url\"");
        body.Should().Contain("https://example.com/a.png");
    }

    [Fact]
    public void TotalBudget_CountsFinalBytesAndStopsAtTheCap()
    {
        // ★ 审计修复回归：合计上限必须按**最终**字节算，且只有真的进了消息的才占预算。
        //   8MB × 3 份文档 = 24MB > 20MB ⇒ 第三份被拒，并留下一条说明。
        var eightMb = new string('a', 8 * 1024 * 1024);
        string Doc() =>
            "{\"type\":\"document\",\"source\":{\"type\":\"data\",\"value\":\""
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(eightMb))
            + "\",\"mimeType\":\"text/plain\"}}";

        var req = Parse(
            "{\"threadId\":\"t-budget\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"三份文档\"}," + Doc() + "," + Doc() + "," + Doc() + "]}]}");

        var media = req.ExtractMedia();

        media.Contents.Should().HaveCount(2, "20MB 的合计上限不能被转码/解码后的字节撑破");
        media.Notes.Should().ContainSingle().Which.Should().Contain("合计超过");
    }

    // ── 预算：按**转码后**的字节算 ──────────────────────────────────────────

    [Fact]
    public void Budget_CountsTranscodedBytesNotTheUploadedOnes()
    {
        // ★ 审计修复回归：Opus 32kbps 解成 16kHz PCM 会膨胀约 8 倍。旧实现只按**上传长度**
        //   检查 20MB 合计上限，转码后再补差额却不复查 —— 4 段 170 秒的录音上传只有 2.9MB
        //   （"很轻"），转码后却有 21.8MB，上限形同虚设。
        var longRecording = TestWebm.RemuxIntoUnknownSizeClusters(
            File.ReadAllBytes(WebmFixture), clusters: 20, blocksPerCluster: 142);   // ≈170 秒

        var part = "{\"type\":\"audio\",\"source\":{\"type\":\"data\",\"value\":\""
                   + Convert.ToBase64String(longRecording)
                   + "\",\"mimeType\":\"audio/webm;codecs=opus\"}}";

        var req = Parse(
            "{\"threadId\":\"t-budget-audio\",\"messages\":[{\"role\":\"user\",\"content\":["
            + "{\"type\":\"text\",\"text\":\"四段录音\"},"
            + part + "," + part + "," + part + "," + part + "]}]}");

        var media = req.ExtractMedia();

        // 每段转码后 ≈5.45MB：3 段 16.3MB 放行，第 4 段会突破 20MB
        media.Contents.Should().HaveCount(3, "上限必须按转码后的字节算，否则 4 段能塞进 21.8MB");
        media.Notes.Should().Contain(n => n.Contains("合计超过"));
    }

    // ── 历史库 ──────────────────────────────────────────────────────────────
    [Fact]
    public void HistoryStore_PreservesMediaContents()
    {
        // 跨轮"再看下那张图"能成立，靠的就是这条：图片/音频落进历史库后能原样读回来，
        // 下一轮模型在历史里仍然看得到。若哪天有人换了序列化口径（或加了"只存文本"的过滤），
        // 表现是"隔一轮模型就忘了图"，且不报错 —— 这里钉死它。
        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true };
        var original = new ChatMessage(ChatRole.User, new List<AIContent>
        {
            new TextContent("看这张"),
            new DataContent(Convert.FromBase64String("iVBORw0KGgo="), "image/png"),
            new DataContent(Convert.FromBase64String("AQID"), "audio/wav"),
        });

        var json = JsonSerializer.Serialize(original, options);
        var restored = JsonSerializer.Deserialize<ChatMessage>(json, options)!;

        restored.Text.Should().Be("看这张");
        restored.Contents.OfType<DataContent>().Should().HaveCount(2,
            "图片与音频都以 data: URI 形式落库并读回 —— 历史里丢媒体等于隔轮失忆");
        restored.Contents.OfType<DataContent>()
            .Select(c => c.MediaType)
            .Should().BeEquivalentTo(["image/png", "audio/wav"]);
    }

    // ── 当一次"模型"：把请求体里的音频解回来 ────────────────────────────────

    /// <summary>从请求体里取 <c>input_audio.data</c> 并 base64 解码（＝模型端要做的第一件事）。</summary>
    private static byte[] ExtractInputAudioBytes(string body)
    {
        using var doc = JsonDocument.Parse(body);
        foreach (var message in doc.RootElement.GetProperty("messages").EnumerateArray())
        {
            if (!message.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Array) continue;

            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("type", out var type) && type.GetString() == "input_audio")
                    return Convert.FromBase64String(part.GetProperty("input_audio").GetProperty("data").GetString()!);
            }
        }

        throw new InvalidOperationException("请求体里没有 input_audio：" + body[..Math.Min(600, body.Length)]);
    }

    private static (int Rate, int Channels, short[] Pcm) ParseWav(byte[] wav)
    {
        wav.Length.Should().BeGreaterThan(44);
        Encoding.ASCII.GetString(wav, 0, 4).Should().Be("RIFF");
        Encoding.ASCII.GetString(wav, 8, 4).Should().Be("WAVE");

        var rate = BitConverter.ToInt32(wav, 24);
        var channels = BitConverter.ToInt16(wav, 22);
        var bits = BitConverter.ToInt16(wav, 34);
        bits.Should().Be(16);

        var dataLen = BitConverter.ToInt32(wav, 40);
        dataLen.Should().Be(wav.Length - 44, "data 块长度必须与文件实际长度一致（截断的 wav 模型解不了）");

        var pcm = new short[dataLen / 2];
        Buffer.BlockCopy(wav, 44, pcm, 0, dataLen);
        return (rate, channels, pcm);
    }

    private static double Rms(short[] pcm)
    {
        if (pcm.Length == 0) return 0;
        double sum = 0;
        foreach (var s in pcm) sum += (double)s * s / (32768.0 * 32768.0);
        return Math.Sqrt(sum / pcm.Length);
    }

    /// <summary>数上升过零点估基频 —— 单频正弦够用，比引一个 FFT 库划算。</summary>
    private static double EstimateFrequency(short[] pcm, int rate)
    {
        var crossings = 0;
        for (var i = 1; i < pcm.Length; i++)
            if (pcm[i - 1] < 0 && pcm[i] >= 0) crossings++;

        return crossings * (double)rate / pcm.Length;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);

            // 只回一个形状合法的 chat.completion：本轮断言的是**请求体**，不是回答内容。
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"id":"chatcmpl-test","object":"chat.completion","created":0,"model":"m",
                     "choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],
                     "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                    """, Encoding.UTF8, "application/json"),
            };
        }
    }
}
