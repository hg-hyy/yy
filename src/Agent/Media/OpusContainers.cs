using Concentus;

namespace Agent.Media;

/// <summary>
/// Opus 解码的公共下游：吃「一个 Opus 包」吐「单声道 48kHz PCM」（2026-12-01）。
///
/// <para>两种容器（Ogg / WebM）只在**怎么切包**上不同，切出来之后完全一样：
/// <c>OpusDecoder</c> 只认包、不认容器。所以解容器的那一层只负责产出 packet，
/// 重采样、下混、去 pre-skip 全在这里。</para>
///
/// <para><b>为什么固定按 48kHz 解</b>：Opus 的解码采样率永远是 48kHz（编码端可以声明别的，
/// 但解码器内部一律 48k，重采样在库外做）。写 <c>new OpusDecoder(16000, ch)</c> 并不会
/// 让包里的高频消失 —— 它只会让 Concentus 拒绝建解码器。</para>
/// </summary>
internal sealed class MonoOpusSink : IDisposable
{
    /// <summary>Opus 单个包最多承载 120ms（48kHz × 0.12 = 5760 个样本/声道）。</summary>
    private const int MaxFramePerChannel = 5760;

    private readonly IOpusDecoder? _decoder;
    private readonly short[] _frame;
    private readonly List<short> _mono = new();
    private readonly int _channels;
    private readonly int _maxSamples;

    private int _preskip;

    /// <summary>解码失败的**第一条**原因（后面的包不再重复记，避免刷屏）。</summary>
    public string? Error { get; private set; }

    /// <summary>是否因为超过时长上限被截断。</summary>
    public bool Truncated { get; private set; }

    /// <summary>解出来的单声道样本数（48kHz）。</summary>
    public int Count => _mono.Count;

    public MonoOpusSink(int channels, int preSkip, int maxSamples)
    {
        _channels = channels is >= 1 and <= 2 ? channels : 0;
        _maxSamples = maxSamples;
        _preskip = Math.Max(0, preSkip);
        _frame = new short[MaxFramePerChannel * Math.Max(1, _channels)];

        if (_channels == 0)
        {
            Error = $"声道数 {channels} 不受支持（Opus 只有单声道/立体声）";
            return;
        }

        try
        {
            // 走工厂而不是 new OpusDecoder(...)：工厂在 Console 版有原生实现时会用原生，
            // 这里没装原生包，于是拿到的就是纯托管实现 —— 行为一致，但不再触发 CS0618。
            _decoder = OpusCodecFactory.CreateDecoder(AudioTranscoder.OpusSampleRate, _channels);
        }
        catch (Exception ex)
        {
            Error = $"解码器初始化失败：{ex.Message}";
        }
    }

    /// <summary>喂一个 Opus 包。容器坏了不该炸整条请求，异常一律转成 <see cref="Error"/>。</summary>
    public void Feed(ReadOnlySpan<byte> packet)
    {
        if (_decoder is null || packet.Length == 0) return;

        // ★ 2026-12-02：**"解满了"不等于"被截断了"**。上限恰好落在最后一个包的末尾时，
        //   旧实现照样把 Truncated 置真 ⇒ 正好 180 秒的录音会被说成"超过 3 分钟、后面没送"。
        //   现在只在"还有包没解"时才置真（下面的顶部检查就是那一刻）。
        if (_mono.Count >= _maxSamples)
        {
            Truncated = true;
            return;
        }

        int decoded;
        try
        {
            // frameSize 给足单包上限：opus_decode 会解出包里**所有**帧（浏览器 60ms 一个包很常见），
            // 返回值是每声道样本数。给 20ms 会静默截掉后面两帧。
            decoded = _decoder.Decode(packet, _frame, MaxFramePerChannel, false);
        }
        catch (Exception ex)
        {
            Error ??= $"Opus 包解码失败：{ex.Message}";
            return;
        }

        if (decoded <= 0) return;

        for (var i = 0; i < decoded; i++)
        {
            // Ogg/WebM 的 OpusHead 里带 pre-skip：解码器吐出来的开头这几个样本是编码器预热，
            // 不去掉会让整段音频往前错位 6~80ms（听起来像"吞了半个字"）。
            if (_preskip > 0)
            {
                _preskip--;
                continue;
            }

            var sum = 0;
            for (var c = 0; c < _channels; c++) sum += _frame[i * _channels + c];

            _mono.Add((short)(sum / _channels));

            if (_mono.Count >= _maxSamples)
            {
                // 只标记"解满了"，**不**在这里判截断 —— 后面还有没有包，要等下一个 Feed 才知道
                return;
            }
        }
    }

    public short[] ToArray() => _mono.ToArray();

    public void Dispose() => _decoder?.Dispose();
}

/// <summary>
/// Ogg 容器里的 Opus 包（RFC 3533 分页 + RFC 7845 映射）。
///
/// <para>只做**切包**，不理解音频：一页（page）里按 lacing 表切片，255 表示"这段还没完"，
/// 跨页续包由 <c>headerType</c> 的 0x01 位标出。第一个包是 <c>OpusHead</c>，
/// 第二个是 <c>OpusTags</c>，之后才是音频。</para>
/// </summary>
internal static class OggOpusContainer
{
    private static ReadOnlySpan<byte> CapturePattern => "OggS"u8;

    /// <summary>按顺序吐出完整包。容器不合法时抛 <see cref="InvalidDataException"/>。</summary>
    public static IEnumerable<byte[]> EnumeratePackets(byte[] data)
    {
        var pos = 0;
        var pending = new List<byte>(4096);

        while (pos + 27 <= data.Length)
        {
            if (!data.AsSpan(pos, 4).SequenceEqual(CapturePattern))
            {
                // 允许中间有垃圾（有的客户端在文件尾粘了别的东西），
                // 但对不上捕获串就别再猜位置了 —— 继续扫会切出假包喂给解码器。
                yield break;
            }

            var headerType = data[pos + 5];
            var segments = data[pos + 26];
            var tableStart = pos + 27;
            if (tableStart + segments > data.Length)
                throw new InvalidDataException("Ogg 页头被截断");

            var payloadStart = tableStart + segments;
            var payloadLen = 0;
            for (var i = 0; i < segments; i++) payloadLen += data[tableStart + i];

            if (payloadStart + payloadLen > data.Length)
                throw new InvalidDataException("Ogg 页数据被截断");

            var continued = (headerType & 0x01) != 0;
            if (!continued && pending.Count > 0)
            {
                // 上一页最后一包以 255 结尾却没续页 —— 数据是坏的，丢掉半截包而不是喂给解码器
                pending.Clear();
            }

            var cursor = payloadStart;
            for (var i = 0; i < segments; i++)
            {
                var lacing = data[tableStart + i];
                if (lacing > 0)
                {
                    pending.AddRange(new ArraySegment<byte>(data, cursor, lacing));
                    cursor += lacing;
                }

                if (lacing < 255)
                {
                    if (pending.Count > 0)
                    {
                        yield return pending.ToArray();
                        pending.Clear();
                    }
                }
            }

            pos = payloadStart + payloadLen;
        }
    }

    /// <summary>
    /// 解 <c>OpusHead</c>（RFC 7845 §5.1）：<c>"OpusHead" | ver(1) | ch(1) | preSkip(2 LE) |
    /// inputRate(4 LE) | gain(2) | mapping(1)</c>。
    /// </summary>
    public static bool TryParseHead(ReadOnlySpan<byte> packet, out int channels, out int preSkip)
    {
        channels = 0;
        preSkip = 0;

        if (packet.Length < 19 || !packet[..8].SequenceEqual("OpusHead"u8)) return false;

        channels = packet[9];
        preSkip = packet[10] | (packet[11] << 8);
        return channels > 0;
    }

    public static bool IsTags(ReadOnlySpan<byte> packet)
        => packet.Length >= 8 && packet[..8].SequenceEqual("OpusTags"u8);
}

/// <summary>
/// WebM / Matroska 里的 Opus 音轨（2026-12-01）。
///
/// <para><b>为什么必须自己解</b>：浏览器的 <c>MediaRecorder</c> 默认产出
/// <c>audio/webm;codecs=opus</c>，而 <c>Microsoft.Extensions.AI.OpenAI</c> 的
/// <c>input_audio</c> 只认 wav / mp3 —— webm 会被**静默删掉**（请求体里那项直接消失）。
/// 不在这里把 webm 解成 PCM，网页端录的音就永远到不了模型。</para>
///
/// <para>只走 EBML 的一条窄路：<c>Segment → Tracks → TrackEntry(CodecID=A_OPUS)</c> 取声道与
/// pre-skip，然后 <c>Cluster → SimpleBlock/BlockGroup</c> 取包。视频轨、字幕轨全部跳过。
/// 未知长度的 Segment / Cluster（流式录制时很常见，size 全 1）按"到父级结尾为止"处理，
/// 并且**在同一层继续遍历**（不是递归嵌进去 —— 否则后一个 Cluster 会变成前一个的子节点，
/// 深度随 Cluster 数增长，长录音会被 DepthLimit 截断）。</para>
/// </summary>
internal static class WebmOpusContainer
{
    private const int DepthLimit = 8;
    private const int MaxBlocks = 500_000;

    private const uint IdEbml = 0x1A45DFA3;
    private const uint IdSegment = 0x18538067;
    private const uint IdTracks = 0x1654AE6B;
    private const uint IdTrackEntry = 0xAE;
    private const uint IdTrackNumber = 0xD7;
    private const uint IdTrackType = 0x83;
    private const uint IdCodecId = 0x86;
    private const uint IdCodecPrivate = 0x63A2;
    private const uint IdAudio = 0xE1;
    private const uint IdChannels = 0x9F;
    private const uint IdCluster = 0x1F43B675;
    private const uint IdSimpleBlock = 0xA3;
    private const uint IdBlockGroup = 0xA0;
    private const uint IdBlock = 0xA1;

    public static bool TryDecode(byte[] data, int maxSamples,
        out short[] mono, out string? error, out bool truncated)
    {
        mono = Array.Empty<short>();
        truncated = false;
        error = null;

        if (data.Length < 4 || data[0] != 0x1A || data[1] != 0x45 || data[2] != 0xDF || data[3] != 0xA3)
        {
            error = "不是 WebM/Matroska 文件（缺少 EBML 头）";
            return false;
        }

        var ctx = new Context { MaxSamples = maxSamples };
        Walk(data, 0, data.Length, 0, ctx);

        if (ctx.Sink is null)
        {
            error = ctx.OpusTrackSeen
                ? "WebM 里的 Opus 音轨缺少 OpusHead（CodecPrivate），无法确定声道数"
                : "WebM 里没有 Opus 音轨（只有视频或别的编码）";
            return false;
        }

        using (ctx.Sink)
        {
            truncated = ctx.Sink.Truncated;
            if (ctx.Sink.Count == 0)
            {
                error = ctx.Sink.Error ?? "WebM 音轨里没有可解码的音频帧";
                return false;
            }

            if (ctx.Sink.Error is not null) error = ctx.Sink.Error;
            mono = ctx.Sink.ToArray();
            return true;
        }
    }

    private sealed class Context
    {
        /// <summary>当前正在解析的 TrackEntry 的轨道号（遇到下一个 TrackEntry 会被覆盖）。</summary>
        public int PendingTrackNumber = -1;

        /// <summary>**Opus 音轨**的轨道号：只在见到 A_OPUS 的 CodecPrivate 时才定格。</summary>
        public int AudioTrackNumber = -1;

        public bool OpusTrackSeen;
        public MonoOpusSink? Sink;
        public int Blocks;
        public int MaxSamples;
    }

    private static void Walk(byte[] d, int start, int end, int depth, Context ctx)
    {
        if (depth > DepthLimit) return;

        var pos = start;
        while (pos < end)
        {
            if (!TryReadHeader(d, pos, end, out var id, out var size, out var headerLen)) return;

            var payloadStart = pos + headerLen;
            if (payloadStart > end) return;

            // 未知长度（size 全 1 的 vint）＝"直到父级结尾"。流式录制的 Segment/Cluster 都是这样。
            var len = size < 0 ? end - payloadStart : Math.Min(size, (long)(end - payloadStart));
            var payloadEnd = payloadStart + (int)len;

            switch (id)
            {
                case IdEbml:
                case IdSegment:
                case IdTracks:
                case IdTrackEntry:
                case IdAudio:
                case IdCluster:
                case IdBlockGroup:
                    // ★★★ 2026-12-01 审计修复：**未知长度容器必须在同一层继续走，不能递归**。
                    //   未知长度（size 全 1）的语义是"内容直到父级结尾"，流式录制的 Segment/Cluster
                    //   都是这样。旧实现每个 Cluster 递归一次，后一个 Cluster 变成前一个的子节点 ——
                    //   深度随 Cluster 数线性增长，撞到 DepthLimit(8) 之后整段音频被**静默丢弃**：
                    //   60 秒的录音只解出前 7 秒左右，返回的还是 true（调用方完全无从察觉）。
                    //   同一层继续走既没有这个问题，也不会因为上千个 Cluster 把调用栈压爆。
                    if (size < 0)
                    {
                        pos = payloadStart;
                        continue;
                    }

                    Walk(d, payloadStart, payloadEnd, depth + 1, ctx);
                    break;

                case IdTrackNumber:
                    // 只是"当前这个 TrackEntry 的号"，还没定是不是音频轨 ——
                    // 屏幕录制那种「音轨 1 + 视频轨 2」的文件里，视频轨的 TrackEntry 在后面，
                    // 直接写死就会把真正的音轨包全部跳过（听起来像"录音是空的"）。
                    ctx.PendingTrackNumber = (int)ReadUInt(d, payloadStart, len);
                    break;

                case IdCodecId:
                    // 只有音频轨 + A_OPUS 才有 CodecPrivate 可解；其他编码（Vorbis/AAC/VP8）跳过。
                    if (IsAscii(d, payloadStart, (int)len, "A_OPUS")) ctx.OpusTrackSeen = true;
                    break;

                case IdCodecPrivate:
                    // CodecPrivate 只有 Opus 音轨才有意义：它就是 OpusHead，声道与 pre-skip 都在这儿。
                    if (ctx.Sink is null
                        && OggOpusContainer.TryParseHead(
                            new ReadOnlySpan<byte>(d, payloadStart, (int)len), out var ch, out var preSkip))
                    {
                        ctx.Sink = new MonoOpusSink(ch, preSkip, ctx.MaxSamples);
                        ctx.AudioTrackNumber = ctx.PendingTrackNumber;   // 到这一刻才算"这条轨是音频"
                    }
                    break;

                case IdSimpleBlock:
                    FeedBlock(d, payloadStart, payloadEnd, ctx);
                    break;

                case IdBlock:
                    FeedBlock(d, payloadStart, payloadEnd, ctx);
                    break;
            }

            pos = payloadEnd;
            if (len == 0 && headerLen == 0) return;   // 防死循环（坏数据）
        }
    }

    /// <summary>
    /// Block / SimpleBlock 结构：<c>轨道号(vint) | 时间码(int16) | 标志(1) | 帧数据</c>。
    /// 音频包通常一个 Block 一个 Opus 包（包内可以再含多帧，由解码器自己摊开）。
    /// </summary>
    private static void FeedBlock(byte[] d, int start, int end, Context ctx)
    {
        if (ctx.Sink is null) return;
        if (++ctx.Blocks > MaxBlocks) return;

        var pos = start;
        if (!TryReadVint(d, ref pos, end, keepMarker: false, out var track)) return;
        // 别的轨（视频/字幕/第二个音轨）。轨道号没解析出来时只能全收 —— 单轨文件都是这样。
        if (ctx.AudioTrackNumber >= 0 && (int)track != ctx.AudioTrackNumber) return;

        pos += 2;                       // 时间码（不需要：样本顺序已经是时间顺序）
        if (pos >= end) return;
        pos += 1;                       // 标志位（keyframe / invisible / lacing）
        if (pos >= end) return;

        ctx.Sink.Feed(new ReadOnlySpan<byte>(d, pos, end - pos));
    }

    private static bool TryReadHeader(byte[] d, int pos, int end, out uint id, out long size, out int headerLen)
    {
        id = 0;
        size = 0;
        headerLen = 0;

        var p = pos;
        if (!TryReadVint(d, ref p, end, keepMarker: true, out var idValue)) return false;

        var idLen = p - pos;
        if (idLen is 0 or > 4) return false;
        id = (uint)idValue;

        var sizeStart = p;
        if (!TryReadVint(d, ref p, end, keepMarker: false, out var sizeValue)) return false;

        // 全 1 的 size 字段 ＝ 未知长度
        var unknown = IsAllOnes(d, sizeStart, p - sizeStart);
        size = unknown ? -1 : (long)sizeValue;
        headerLen = p - pos;
        return true;
    }

    private static bool TryReadVint(byte[] d, ref int pos, int end, bool keepMarker, out ulong value)
    {
        value = 0;
        if (pos >= end) return false;

        var first = d[pos];
        var len = 1;
        var mask = 0x80;
        while (len <= 8 && (first & mask) == 0)
        {
            mask >>= 1;
            len++;
        }

        if (len > 8 || pos + len > end) return false;

        value = keepMarker ? first : (ulong)(first & (mask - 1));
        for (var i = 1; i < len; i++) value = (value << 8) | d[pos + i];

        pos += len;
        return true;
    }

    private static bool IsAllOnes(byte[] d, int start, int len)
    {
        if (len <= 0) return false;
        // 首字节除了长度标记位之外必须全 1，后续字节必须全 0xFF
        var marker = 0x80 >> (len - 1);
        if ((d[start] & (marker - 1)) != (marker - 1)) return false;
        for (var i = 1; i < len; i++) if (d[start + i] != 0xFF) return false;
        return true;
    }

    private static ulong ReadUInt(byte[] d, int start, long len)
    {
        ulong v = 0;
        for (long i = 0; i < len && start + i < d.Length; i++) v = (v << 8) | d[start + (int)i];
        return v;
    }

    private static bool IsAscii(byte[] d, int start, int len, string expected)
    {
        if (len != expected.Length) return false;
        for (var i = 0; i < len; i++)
            if (d[start + i] != expected[i]) return false;
        return true;
    }
}
