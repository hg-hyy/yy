using System.Text;
using Agent.Media;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// <see cref="AudioTranscoder"/>：把浏览器/WebRTC 的 Opus 容器解成 16kHz 单声道 WAV（2026-12-01）。
///
/// <para><b>为什么值得单独测</b>：这一层的失败是**静默**的 —— 解不出来时音频只是"没送进模型"，
/// 调用方看到的是一次正常回答（模型没听懂却照样编）。所以每条断言都盯"内容是否真的还是那段声音"，
/// 而不是"函数返回了 true"。</para>
///
/// <para>夹具是真实的：<c>tone-1s.webm</c> 由 Chromium <c>MediaRecorder</c> 实录（webm/opus，
/// 60ms 一包、立体声、pre-skip=0），<c>tone-1s.ogg</c> 是同一段 440Hz 正弦的 Ogg/Opus 版。
/// 自己拼假字节测不出"多帧包"和"立体声下混"这两个真坑。</para>
/// </summary>
public class AudioTranscoderTests
{
    private static string FixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name);

    private static byte[] Fixture(string name) => File.ReadAllBytes(FixturePath(name));

    [Theory]
    [InlineData("tone-1s.webm", "audio/webm")]
    [InlineData("tone-1s.ogg", "audio/ogg")]
    public void OpusContainers_AreDecodedTo16kMonoWav(string file, string mime)
    {
        AudioTranscoder.TryToWav(Fixture(file), mime, out var wav, out var error, out var truncated)
            .Should().BeTrue(error);

        truncated.Should().BeFalse();

        Encoding.ASCII.GetString(wav, 0, 4).Should().Be("RIFF");
        BitConverter.ToInt32(wav, 24).Should().Be(16_000, "输出口径固定 16kHz");
        BitConverter.ToInt16(wav, 22).Should().Be(1, "单声道：立体声原样送是多花一倍 token 换不到任何信息");
        BitConverter.ToInt16(wav, 34).Should().Be(16);

        var pcm = ReadPcm(wav);
        (pcm.Length / 16_000.0).Should().BeInRange(0.7, 1.6, "录了 1.2 秒，不能解出个空气");

        Rms(pcm).Should().BeGreaterThan(0.05);
        EstimateFrequency(pcm, 16_000).Should().BeApproximately(440, 30,
            "频率是这条链路的指纹：解错包 / 标错采样率都会让它跑偏");
    }

    [Fact]
    public void AudioTrackIsPickedInsideAVideoContainer()
    {
        // 屏幕录制形态：webm 里 **音轨 1（Opus）+ 视频轨 2（VP8）**。
        // TrackEntry 的顺序是"音频在前、视频在后"，而每个 TrackEntry 都有自己的 TrackNumber ——
        // 谁最后出现就用谁，会把整条音轨跳过（表现为"录音是空的"，且不报错）。
        AudioTranscoder.TryToWav(Fixture("screen-audio-plus-video.webm"), "video/webm",
            out var wav, out var error, out _).Should().BeTrue(error);

        var pcm = ReadPcm(wav);
        (pcm.Length / 16_000.0).Should().BeInRange(0.7, 1.6);
        EstimateFrequency(pcm, 16_000).Should().BeApproximately(440, 30,
            "取错轨的话这里要么是静音，要么根本解不出东西");
    }

    [Fact]
    public void ContainerIsSniffedByMagic_NotByTheDeclaredMime()
    {
        // 客户端把 webm 说成 audio/ogg 很常见（MediaRecorder 的 mimeType 带 codecs 参数，
        // 有的封装层会截断）。容器靠魔数认，不靠客户端声明。
        AudioTranscoder.TryToWav(Fixture("tone-1s.webm"), "audio/ogg", out var wav, out var error, out _)
            .Should().BeTrue(error);

        ReadPcm(wav).Length.Should().BeGreaterThan(16_000 / 2);
    }

    [Fact]
    public void GarbageIsReported_NotThrown()
    {
        // 截断的 EBML：只有文件头。会话里真出现过的坏上传长这样。
        byte[] truncated = [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81];

        AudioTranscoder.TryToWav(truncated, "audio/webm", out var wav, out var error, out _)
            .Should().BeFalse();

        wav.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace("失败必须有话说 —— 静默返回空才是 bug");
    }

    [Fact]
    public void OggWithoutOpus_IsRejectedWithAReason()
    {
        // 合法 Ogg 容器，但第一个包不是 OpusHead（Vorbis 就是这样开头的）
        var ogg = BuildSinglePacketOgg("vorbis"u8.ToArray());

        AudioTranscoder.TryToWav(ogg, "audio/ogg", out _, out var error, out _).Should().BeFalse();
        error.Should().Contain("Opus").And.Contain("wav");
    }

    [Fact]
    public void EmptyInput_IsRejected()
    {
        AudioTranscoder.TryToWav([], "audio/webm", out _, out var error, out _).Should().BeFalse();
        error.Should().Contain("为空");
    }

    [Fact]
    public void UnknownContainer_ExplainsWhichFormatsWork()
    {
        // FLAC 魔数：容器不认识，也不是 Opus —— 说明里必须写清"能用什么"
        AudioTranscoder.TryToWav([0x66, 0x4C, 0x61, 0x43, 0, 0, 0, 34], "audio/flac",
            out _, out var error, out _).Should().BeFalse();

        error.Should().Contain("wav").And.Contain("mp3");
    }

    [Fact]
    public void CanDecode_OnlyClaimsWhatIsActuallySupported()
    {
        AudioTranscoder.CanDecode("audio/webm;codecs=opus").Should().BeTrue();
        AudioTranscoder.CanDecode("audio/ogg").Should().BeTrue();
        AudioTranscoder.CanDecode("audio/flac").Should().BeFalse("没实现就是没实现，别假装");
        AudioTranscoder.CanDecode("audio/mp4").Should().BeFalse();
        AudioTranscoder.CanDecode(null).Should().BeFalse();
    }

    [Fact]
    public void RecordingThatEndsExactlyAtTheLimit_IsNotReportedAsTruncated()
    {
        // 「解满了」不等于「被截断了」。正好 180 秒的录音如果被说成"超过 3 分钟、后面没送"，
        // 模型会主动去交代一个不存在的后半段。夹具里每个包 60ms ⇒ 3000 个包正好 180 秒。
        var source = File.ReadAllBytes(TestWebm.FixturePath("tone-1s.webm"));

        var atLimit = TestWebm.RemuxIntoUnknownSizeClusters(source, clusters: 20, blocksPerCluster: 150);
        AudioTranscoder.TryToWav(atLimit, "audio/webm", out var wav, out var error, out var truncated)
            .Should().BeTrue(error);
        truncated.Should().BeFalse("后面已经没有包了，不能告诉模型'后半段没送进去'");
        (ReadWav(wav).Pcm.Length / 16_000.0).Should().BeApproximately(180, 0.2);

        var over = TestWebm.RemuxIntoUnknownSizeClusters(source, clusters: 20, blocksPerCluster: 151);
        AudioTranscoder.TryToWav(over, "audio/webm", out _, out error, out truncated)
            .Should().BeTrue(error);
        truncated.Should().BeTrue("真的还有包没解 ⇒ 必须如实说明");
    }

    // ── 已经是 wav/mp3：只裁时长（2026-12-02）────────────────────────────────

    [Fact]
    public void LongWav_IsClippedToThreeMinutes_OnASampleBoundary()
    {
        // 200 秒的 16k 单声道 wav：转码那条路上限管不着它（它本来就是 wav），
        // 而 6 分钟的版本会先撞 10MB 单条上限被**整条丢掉**。这里验证"裁"而不是"丢"。
        var wav = TestAudio.BuildWav(200);

        AudioTranscoder.TryLimitDuration(wav, "audio/wav", out var limited, out var totalSeconds)
            .Should().BeTrue();

        totalSeconds.Should().BeApproximately(200, 0.01, "总时长要能报给用户（'共约 3.3 分钟'）");

        var (rate, channels, pcm) = ReadWav(limited);
        rate.Should().Be(16_000);
        channels.Should().Be(1);
        (pcm.Length / (double)rate).Should().BeApproximately(180, 0.01, "180 秒是上限，不能多送");

        // 头里的长度必须跟着改：留着旧长度的话解码器会读到文件尾之后（或提前停）
        BitConverter.ToInt32(limited, 4).Should().Be(limited.Length - 8);
        BitConverter.ToInt32(limited, 40).Should().Be(limited.Length - 44);

        // 裁的是**开头那一段**，不是重新生成的数据
        limited.AsSpan(44, 2000).SequenceEqual(wav.AsSpan(44, 2000))
            .Should().BeTrue("裁剪不能打乱样本");
    }

    [Fact]
    public void ShortWav_IsLeftAlone()
    {
        var wav = TestAudio.BuildWav(5);

        AudioTranscoder.TryLimitDuration(wav, "audio/wav", out var limited, out var totalSeconds)
            .Should().BeFalse("没超过上限就别动它");

        limited.Should().BeSameAs(wav);
        totalSeconds.Should().BeApproximately(5, 0.01);
    }

    [Fact]
    public void LongMp3_IsCutOnAFrameBoundary()
    {
        // 200 秒 128kbps 的 mp3。切在字节中间会让解码器吐噪音，所以只能切在帧边界上。
        var mp3 = TestAudio.BuildMp3(200);

        AudioTranscoder.TryLimitDuration(mp3, "audio/mpeg", out var limited, out var totalSeconds)
            .Should().BeTrue();

        limited.Length.Should().BeLessThan(mp3.Length);
        (limited.Length % TestAudio.Mp3FrameLength).Should().Be(0, "必须切在完整帧上");

        var seconds = (limited.Length / TestAudio.Mp3FrameLength) * TestAudio.Mp3FrameSeconds;
        seconds.Should().BeInRange(179.9, 180.1);

        totalSeconds.Should().Be(0, "扫到一半就切了，总时长不可知 —— 别拿半截数字去写'共约 X 分钟'");
    }

    [Fact]
    public void ShortMp3_IsLeftAlone_AndReportsItsDuration()
    {
        var mp3 = TestAudio.BuildMp3(10);

        AudioTranscoder.TryLimitDuration(mp3, "audio/mpeg", out var limited, out var totalSeconds)
            .Should().BeFalse();

        limited.Should().BeSameAs(mp3);
        totalSeconds.Should().BeApproximately(10, 0.2, "扫到底了，时长可信");
    }

    [Fact]
    public void UnrecognizableMp3_IsNotClipped()
    {
        // 只有 ID3 头、后面没有帧（真实上传里见过）：裁不了就原样放行，绝不能按猜的边界切。
        var id3 = Convert.FromBase64String("SUQzBAAAAAAAI1RTU0UAAAAPAAADTGF2ZjU4LjI5LjEwMAAAAAAAAAAAAAAA");

        AudioTranscoder.TryLimitDuration(id3, "audio/mpeg", out var limited, out _).Should().BeFalse();
        limited.Should().BeSameAs(id3);
    }

    [Fact]
    public void WavWithoutDataChunk_IsNotClipped()
    {
        // 流式写坏的 wav（没有 data 块）：不能凭 byteRate 瞎截
        var broken = TestAudio.BuildWav(1)[..36];

        AudioTranscoder.TryLimitDuration(broken, "audio/wav", out var limited, out _).Should().BeFalse();
        limited.Should().BeSameAs(broken);
    }

    // ── 工具 ────────────────────────────────────────────────────────────────

    private static (int Rate, short Channels, short[] Pcm) ReadWav(byte[] wav)
    {
        Encoding.ASCII.GetString(wav, 0, 4).Should().Be("RIFF");
        var rate = BitConverter.ToInt32(wav, 24);
        var channels = BitConverter.ToInt16(wav, 22);
        var dataLen = BitConverter.ToInt32(wav, 40);
        var pcm = new short[dataLen / 2];
        Buffer.BlockCopy(wav, 44, pcm, 0, dataLen);
        return (rate, channels, pcm);
    }

    private static short[] ReadPcm(byte[] wav)
    {
        var dataLen = BitConverter.ToInt32(wav, 40);
        var pcm = new short[dataLen / 2];
        Buffer.BlockCopy(wav, 44, pcm, 0, dataLen);
        return pcm;
    }

    private static double Rms(short[] pcm)
    {
        if (pcm.Length == 0) return 0;
        double sum = 0;
        foreach (var s in pcm) sum += (double)s * s / (32768.0 * 32768.0);
        return Math.Sqrt(sum / pcm.Length);
    }

    private static double EstimateFrequency(short[] pcm, int rate)
    {
        var crossings = 0;
        for (var i = 1; i < pcm.Length; i++)
            if (pcm[i - 1] < 0 && pcm[i] >= 0) crossings++;

        return crossings * (double)rate / pcm.Length;
    }

    /// <summary>拼一个最小的合法 Ogg 页（27 字节页头 + 1 个 lacing + 包体）。</summary>
    private static byte[] BuildSinglePacketOgg(byte[] packet)
    {
        var page = new byte[27 + 1 + packet.Length];
        Encoding.ASCII.GetBytes("OggS").CopyTo(page, 0);
        page[4] = 0;            // version
        page[5] = 0x02;         // headerType：BOS
        page[26] = 1;           // pageSegments
        page[27] = (byte)packet.Length;
        packet.CopyTo(page, 28);
        return page;
    }
}
