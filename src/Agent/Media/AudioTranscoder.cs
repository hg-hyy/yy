using System.Text;

namespace Agent.Media;

/// <summary>
/// 把「模型吃不下的音频」转成「模型吃得下的 wav」（2026-12-01）。
///
/// <para><b>为什么需要</b>：<c>Microsoft.Extensions.AI.OpenAI</c> 只把 <c>audio/wav</c> 与
/// <c>audio/mpeg</c> 翻成 <c>input_audio</c>，其余音频 mime **静默丢弃**（请求体里那一项直接消失，
/// 不抛异常）。而浏览器的 <c>MediaRecorder</c> 默认产出 <c>audio/webm;codecs=opus</c> ——
/// 也就是说网页端录的音一句"不转码就发"会变成"模型只收到一句『这段录音说了什么』然后开始编"。</para>
///
/// <para><b>为什么自己做解码而不是调 ffmpeg</b>：转码发生在**每条请求的热路径**上，
/// 起进程既慢又要在服务端执行外部程序；而这里真正要救的只有两种容器
/// （Ogg/Opus、WebM/Opus，都是浏览器与 WebRTC 的产物），用纯托管的 Concentus 解 Opus 就够。
/// 代价是 AAC / FLAC / AMR 不在覆盖范围内 —— 那些继续如实拒绝，不假装支持。</para>
///
/// <para><b>输出口径固定</b>：16kHz / 单声道 / 16-bit PCM WAV。语音识别模型的标准输入，
/// 而且比 48kHz 立体声小 6 倍（Opus 32kbps 解成 48k 立体声会膨胀 24 倍）。</para>
///
/// <para><b>★ 刻意不做的事（2026-12-02）</b>：降噪、静音切除、说话人分离都**不在**这里做。
/// 它们是识别模型的前端能力（VAD / 降噪就在 ASR 那一侧，而且是用比我们多得多的上下文做的）。
/// 在 16k 单声道上再套一道粗糙的盒式滤波或能量门限，等于拿最差的一版覆盖模型的现成实现，
/// 还会把气声、停顿、轻声说话切掉 —— 那是**降低**可识别性，不是提高。
/// 这一层只负责"把字节变成模型能解的容器"，不做任何内容级处理。</para>
/// </summary>
public static class AudioTranscoder
{
    /// <summary>Opus 解码器内部一律 48kHz（RFC 6716），重采样在库外做。</summary>
    internal const int OpusSampleRate = 48_000;

    /// <summary>输出采样率：语音模型的标准输入。</summary>
    public const int OutSampleRate = 16_000;

    /// <summary>
    /// 转码后的最长时长（秒）。超出的部分截断并说明 ——
    /// 3 分钟 16kHz 单声道 ≈ 5.5MB，正好落在单条 10MB 上限内。
    /// </summary>
    public const int MaxSeconds = 180;

    /// <summary>这个 mime 是不是我们能自己解的容器（Ogg/Opus、WebM/Opus）。</summary>
    public static bool CanDecode(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return false;
        var m = mime.Trim().ToLowerInvariant();
        return m.StartsWith("audio/ogg", StringComparison.Ordinal)
               || m.StartsWith("audio/webm", StringComparison.Ordinal)
               || m.StartsWith("audio/opus", StringComparison.Ordinal)
               || m.StartsWith("audio/x-matroska", StringComparison.Ordinal)
               || m.StartsWith("video/webm", StringComparison.Ordinal);
    }

    /// <summary>
    /// 转成 16kHz 单声道 WAV。**永不抛异常**：转码失败必须变成一条能写进上下文的说明，
    /// 而不是把整条聊天请求打挂（音频是附件，不是主流程）。
    /// </summary>
    /// <param name="bytes">原始音频字节。</param>
    /// <param name="mime">客户端声明的 mime（可能为空/不可靠，容器按魔数再认一次）。</param>
    /// <param name="wav">成功时是完整 WAV（含 44 字节头）。</param>
    /// <param name="error">失败原因（中文，直接进 <c>Notes</c>）。</param>
    /// <param name="truncated">是否因超过 <see cref="MaxSeconds"/> 被截断（调用方要如实告知）。</param>
    public static bool TryToWav(byte[] bytes, string? mime, out byte[] wav, out string? error,
        out bool truncated)
    {
        wav = Array.Empty<byte>();
        error = null;
        truncated = false;

        if (bytes.Length == 0)
        {
            error = "内容为空";
            return false;
        }

        var maxSamples = OpusSampleRate * MaxSeconds;
        short[] mono;

        try
        {
            if (IsOgg(bytes))
            {
                if (!TryDecodeOgg(bytes, maxSamples, out mono, out truncated, out error)) return false;
            }
            else if (IsEbml(bytes))
            {
                if (!WebmOpusContainer.TryDecode(bytes, maxSamples, out mono, out error, out truncated))
                    return false;
            }
            else
            {
                error = $"不认识的音频容器（mime={mime ?? "未声明"}）：本机只解 Ogg/Opus 与 WebM/Opus，"
                        + "AAC/FLAC/AMR 等请先转成 wav 或 mp3";
                return false;
            }
        }
        catch (Exception ex)
        {
            // 坏文件、截断文件、恶意构造的 EBML —— 一律当成"这个附件没法用"
            error = $"解析失败：{ex.Message}";
            return false;
        }

        if (mono.Length == 0)
        {
            error ??= "没有解出任何音频帧";
            return false;
        }

        var pcm = ResampleTo16k(mono);
        if (pcm.Length == 0)
        {
            error = "重采样后为空（原始音频太短）";
            return false;
        }

        wav = BuildWav(pcm, OutSampleRate);
        return true;
    }

    // ── 已经是模型能吃的格式：只裁时长 ─────────────────────────────────────────

    /// <summary>
    /// 把已经是 wav / mp3 的音频裁到 <see cref="MaxSeconds"/> 以内（不重编码）。
    ///
    /// <para><b>为什么需要</b>：<see cref="TryToWav"/> 的 180 秒上限只管得住 Opus 那一条路。
    /// 客户端直接发 wav/mp3 时是**原样透传**的：一段 20 分钟的 mp3 会整条进模型
    /// （token 爆掉或者被端点拒），一段 6 分钟的 16k wav 则会先撞 10MB 单条上限被整条丢掉 ——
    /// 其实它只多出 3 分钟。上限应当是音频管线的属性，不是解码器的属性。</para>
    ///
    /// <para><b>为什么按字节/帧切而不重编码</b>：wav 是定长 PCM，按字节率截就是采样边界；
    /// mp3 按**帧**边界截（切在帧中间会让解码器吐噪音）。两种截完都还是完全合法的文件，
    /// 而重编码要引第三个解码器 + 一个编码器，掉音质还吃 CPU。</para>
    ///
    /// <para>返回 <c>false</c> ＝ 不用裁、或者裁不了（ID3 之后不是认得的 MPEG Layer III 帧、
    /// RF64/WAVE64、头是坏的）。**裁不了就原样放行**：这一层的职责是"能裁就裁"，
    /// 不是"裁不了就拒绝" —— 拒绝会把本来能用的音频也丢掉。</para>
    /// </summary>
    /// <param name="limited">裁好的字节（未裁时为原数组）。</param>
    /// <param name="totalSeconds">原始总时长；只在**完整扫完**时给（扫到一半就截断的话给 0，
    /// 别拿一个半截数字去写"共约 X 分钟"）。</param>
    public static bool TryLimitDuration(byte[] bytes, string? mime, out byte[] limited, out double totalSeconds)
    {
        limited = bytes;
        totalSeconds = 0;
        if (bytes.Length < 4) return false;

        var m = (mime ?? "").Trim().ToLowerInvariant();
        var semi = m.IndexOf(';');
        if (semi > 0) m = m[..semi].Trim();

        try
        {
            return m switch
            {
                "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave"
                    => TryLimitWav(bytes, out limited, out totalSeconds),
                "audio/mpeg" or "audio/mp3" or "audio/x-mp3"
                    => TryLimitMp3(bytes, out limited, out totalSeconds),
                _ => false,
            };
        }
        catch
        {
            // 坏头/恶意构造：不裁，原样交给下游（下游的大小上限仍在）
            limited = bytes;
            totalSeconds = 0;
            return false;
        }
    }

    /// <summary>
    /// RIFF/WAVE：找 <c>fmt </c> 取字节率与块对齐，找 <c>data</c> 取数据起点，按采样边界截。
    /// </summary>
    private static bool TryLimitWav(byte[] d, out byte[] limited, out double totalSeconds)
    {
        limited = d;
        totalSeconds = 0;

        if (d.Length < 44
            || !(d[0] == (byte)'R' && d[1] == (byte)'I' && d[2] == (byte)'F' && d[3] == (byte)'F')
            || !(d[8] == (byte)'W' && d[9] == (byte)'A' && d[10] == (byte)'V' && d[11] == (byte)'E'))
            return false;

        int byteRate = 0, blockAlign = 0;
        var dataStart = -1;
        var dataSizeAt = -1;
        long dataLen = 0;

        var pos = 12;
        while (pos + 8 <= d.Length)
        {
            var isFmt = d[pos] == (byte)'f' && d[pos + 1] == (byte)'m' && d[pos + 2] == (byte)'t';
            var isData = d[pos] == (byte)'d' && d[pos + 1] == (byte)'a' && d[pos + 2] == (byte)'t'
                         && d[pos + 3] == (byte)'a';
            var size = BitConverter.ToInt32(d, pos + 4);
            var body = pos + 8;

            if (isFmt && size >= 16 && body + 16 <= d.Length)
            {
                byteRate = BitConverter.ToInt32(d, body + 8);
                blockAlign = BitConverter.ToInt16(d, body + 12);
            }
            else if (isData)
            {
                dataStart = body;
                dataSizeAt = pos + 4;
                // 流式写出来的 wav 会把 data 长度写成 0xFFFFFFFF（"不知道"）——按实际剩余算
                dataLen = size < 0 ? d.Length - body : Math.Min(size, d.Length - body);
                break;
            }

            // 块按偶数字节对齐；size<0 说明头已经坏了，别再往下走
            if (size < 0) return false;
            pos = body + size + (size & 1);
        }

        if (dataStart < 0 || dataSizeAt < 0 || byteRate <= 0 || blockAlign <= 0 || dataLen <= 0)
            return false;

        totalSeconds = (double)dataLen / byteRate;
        if (totalSeconds <= MaxSeconds) return false;

        var keep = (long)MaxSeconds * byteRate;
        keep -= keep % blockAlign;                      // 只切在采样边界上
        if (keep <= 0 || keep >= dataLen) return false;

        var outBytes = new byte[dataStart + keep];
        Buffer.BlockCopy(d, 0, outBytes, 0, dataStart);
        Buffer.BlockCopy(d, dataStart, outBytes, dataStart, (int)keep);

        BitConverter.TryWriteBytes(outBytes.AsSpan(4, 4), outBytes.Length - 8);   // RIFF 总长
        BitConverter.TryWriteBytes(outBytes.AsSpan(dataSizeAt, 4), (int)keep);    // data 块长

        limited = outBytes;
        return true;
    }

    /// <summary>MPEG-1 / 2 / 2.5 Layer III 的每帧采样数（mp3 就是 Layer III）。</summary>
    private static readonly int[] Mpeg1L3Bitrates =
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];

    private static readonly int[] Mpeg2L3Bitrates =
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];

    private static readonly int[] Mpeg1Rates = [44_100, 48_000, 32_000];
    private static readonly int[] Mpeg2Rates = [22_050, 24_000, 16_000];
    private static readonly int[] Mpeg25Rates = [11_025, 12_000, 8_000];

    /// <summary>
    /// MP3：跳过 ID3v2，按帧头算每帧长度与时长，累加到超过 <see cref="MaxSeconds"/> 时切在**帧边界**。
    ///
    /// <para>中途出现不认识的帧头就放弃（返回 false）—— 混流 / 拼接 / 损坏的 mp3 到处都是，
    /// 按猜出来的边界切会把后半段切成噪音。放弃的代价只是"没裁"，而不是"放进去一段坏音频"。</para>
    /// </summary>
    private static bool TryLimitMp3(byte[] d, out byte[] limited, out double totalSeconds)
    {
        limited = d;
        totalSeconds = 0;

        var pos = SkipId3v2(d);
        if (pos < 0) return false;

        var seconds = 0.0;
        var cut = -1;

        while (pos + 4 <= d.Length)
        {
            if (!TryReadMp3Frame(d, pos, out var frameLen, out var frameSeconds)) return false;
            if (frameLen <= 0 || pos + frameLen > d.Length) break;   // 末尾半帧：文件本身就是截断的

            pos += frameLen;
            seconds += frameSeconds;

            if (seconds > MaxSeconds)
            {
                cut = pos;
                break;
            }
        }

        // 没超过上限（或者压根没扫完）：不裁。总时长只在"扫到底"时才可信。
        if (cut < 0)
        {
            totalSeconds = pos >= d.Length ? seconds : 0;
            return false;
        }

        // 切点之后可能有 ID3v1（128 字节）—— 直接被切掉，不用特别处理
        var outBytes = new byte[cut];
        Buffer.BlockCopy(d, 0, outBytes, 0, cut);
        limited = outBytes;
        return true;
    }

    /// <summary>跳过 ID3v2 头（含 footer）。返回第一个可能的帧偏移；头明显不合理时返回 -1。</summary>
    private static int SkipId3v2(byte[] d)
    {
        if (d.Length < 10 || d[0] != (byte)'I' || d[1] != (byte)'D' || d[2] != (byte)'3') return 0;

        // 尺寸是 syncsafe 整数：每字节只用低 7 位
        var size = ((d[6] & 0x7F) << 21) | ((d[7] & 0x7F) << 14) | ((d[8] & 0x7F) << 7) | (d[9] & 0x7F);
        var footer = (d[5] & 0x10) != 0 ? 10 : 0;
        var end = 10 + size + footer;

        return end <= d.Length ? end : -1;
    }

    /// <summary>
    /// 解析一个 MPEG Layer III 帧头（4 字节），给出帧长度与帧时长。
    /// 非 Layer III / 保留值 / 非法码率一律返回 false（不猜）。
    /// </summary>
    private static bool TryReadMp3Frame(byte[] d, int pos, out int frameLen, out double frameSeconds)
    {
        frameLen = 0;
        frameSeconds = 0;

        if (pos + 4 > d.Length) return false;
        if (d[pos] != 0xFF || (d[pos + 1] & 0xE0) != 0xE0) return false;      // 11 位帧同步

        var version = (d[pos + 1] >> 3) & 0x03;   // 0=2.5, 2=MPEG-2, 3=MPEG-1, 1=保留
        var layer = (d[pos + 1] >> 1) & 0x03;     // 1=Layer III
        if (version == 1 || layer != 1) return false;

        var bitrateIndex = (d[pos + 2] >> 4) & 0x0F;
        var rateIndex = (d[pos + 2] >> 2) & 0x03;
        var padding = (d[pos + 2] >> 1) & 0x01;
        if (bitrateIndex is 0 or 15 || rateIndex == 3) return false;         // 0=free，15=坏

        var isMpeg1 = version == 3;
        var bitrate = (isMpeg1 ? Mpeg1L3Bitrates : Mpeg2L3Bitrates)[bitrateIndex] * 1000;

        // MPEG-1：44.1/48/32kHz；MPEG-2：22.05/24/16kHz；MPEG-2.5：11.025/12/8kHz
        var sampleRate = version switch
        {
            3 => Mpeg1Rates[rateIndex],
            2 => Mpeg2Rates[rateIndex],
            _ => Mpeg25Rates[rateIndex],
        };

        var samplesPerFrame = isMpeg1 ? 1152 : 576;
        frameLen = (samplesPerFrame / 8) * bitrate / sampleRate + padding;
        frameSeconds = (double)samplesPerFrame / sampleRate;

        return frameLen >= 4;
    }

    // ── Ogg ─────────────────────────────────────────────────────────────────

    private static bool TryDecodeOgg(byte[] data, int maxSamples,
        out short[] mono, out bool truncated, out string? error)
    {
        mono = Array.Empty<short>();
        truncated = false;
        error = null;

        using var packets = OggOpusContainer.EnumeratePackets(data).GetEnumerator();

        if (!packets.MoveNext())
        {
            error = "Ogg 容器里没有数据包";
            return false;
        }

        if (!OggOpusContainer.TryParseHead(packets.Current, out var channels, out var preSkip))
        {
            error = "Ogg 里的音频不是 Opus 编码（本机只解 Opus，Vorbis 请先转成 wav 或 mp3）";
            return false;
        }

        using var sink = new MonoOpusSink(channels, preSkip, maxSamples);

        while (packets.MoveNext())
        {
            var packet = packets.Current;
            if (OggOpusContainer.IsTags(packet)) continue;   // OpusTags（注释元数据）
            sink.Feed(packet);
        }

        if (sink.Count == 0)
        {
            error = sink.Error ?? "Ogg 音频里没有可解码的帧";
            return false;
        }

        mono = sink.ToArray();
        truncated = sink.Truncated;
        return true;
    }

    // ── 重采样 / WAV ─────────────────────────────────────────────────────────

    /// <summary>
    /// 48kHz → 16kHz（正好 3:1）。用 3 点盒式平均做粗糙抗混叠：语音场景够用，
    /// 而且没有任何滤波器状态要维护 —— 这段代码的可靠性比"音质"重要。
    /// </summary>
    private static short[] ResampleTo16k(short[] input)
    {
        const int ratio = OpusSampleRate / OutSampleRate;   // 3
        var outLen = input.Length / ratio;
        if (outLen <= 0) return Array.Empty<short>();

        var output = new short[outLen];
        for (var i = 0; i < outLen; i++)
        {
            var start = i * ratio;
            var sum = input[start] + input[start + 1] + input[start + 2];
            output[i] = (short)(sum / ratio);
        }

        return output;
    }

    private static byte[] BuildWav(short[] pcm, int sampleRate)
    {
        var dataLen = pcm.Length * sizeof(short);
        var buffer = new byte[44 + dataLen];
        var span = buffer.AsSpan();

        WriteAscii(span[..4], "RIFF");
        BitConverter.TryWriteBytes(span[4..8], 36 + dataLen);
        WriteAscii(span[8..12], "WAVE");
        WriteAscii(span[12..16], "fmt ");
        BitConverter.TryWriteBytes(span[16..20], 16);            // fmt 块长度
        BitConverter.TryWriteBytes(span[20..22], (short)1);      // PCM
        BitConverter.TryWriteBytes(span[22..24], (short)1);      // 单声道
        BitConverter.TryWriteBytes(span[24..28], sampleRate);
        BitConverter.TryWriteBytes(span[28..32], sampleRate * 2); // 字节率
        BitConverter.TryWriteBytes(span[32..34], (short)2);       // 块对齐
        BitConverter.TryWriteBytes(span[34..36], (short)16);      // 位深
        WriteAscii(span[36..40], "data");
        BitConverter.TryWriteBytes(span[40..44], dataLen);

        var offset = 44;
        for (var i = 0; i < pcm.Length; i++, offset += 2)
            BitConverter.TryWriteBytes(span.Slice(offset, 2), pcm[i]);

        return buffer;
    }

    private static void WriteAscii(Span<byte> target, string ascii)
        => Encoding.ASCII.GetBytes(ascii, target);

    // ── 魔数 ────────────────────────────────────────────────────────────────

    private static bool IsOgg(byte[] d)
        => d.Length >= 4 && d[0] == 0x4F && d[1] == 0x67 && d[2] == 0x67 && d[3] == 0x53;   // "OggS"

    private static bool IsEbml(byte[] d)
        => d.Length >= 4 && d[0] == 0x1A && d[1] == 0x45 && d[2] == 0xDF && d[3] == 0xA3;
}
