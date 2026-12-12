namespace StudioTest;

/// <summary>
/// 测试用 WebM 重组工具（2026-12-01 审计）。
///
/// <para><b>为什么需要</b>：仓库里的 <c>tone-1s.webm</c> 是落盘后的文件，长度字段被回填过
/// （已知长度），恰好绕开"流式录制"这条最容易写错的路径。而 <c>MediaRecorder</c> 分片录制 /
/// WebRTC 落地产物里，<c>Segment</c> 与每个 <c>Cluster</c> 的长度都是"未知"（size 全 1）。
/// 这个工具把真实夹具的 EBML 头 / Tracks / 音频块**重组成未知长度 Cluster** ——
/// 只改容器形态，音频块原样搬，所以"解出来的还是同一段 440Hz"仍然成立。</para>
/// </summary>
internal static class TestWebm
{
    public static string FixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio", name);

    /// <summary>
    /// 把 <paramref name="source"/> 的音频块重排进 <paramref name="clusters"/> 个**未知长度**
    /// Cluster（每个装 <paramref name="blocksPerCluster"/> 个块）。块不够时循环取用。
    /// </summary>
    public static byte[] RemuxIntoUnknownSizeClusters(byte[] source, int clusters, int blocksPerCluster)
    {
        var tracks = Array.Empty<byte>();
        var blocks = new List<byte[]>();

        // 1) EBML 头（第一个元素，已知长度）
        if (!TryElement(source, 0, source.Length, out var firstId, out var firstSize, out var firstHeader)
            || firstId != 0x1A45DFA3)
            throw new InvalidDataException("夹具不是 webm（缺少 EBML 头）");

        var ebmlHeader = source[..(firstHeader + (int)firstSize)];

        // 2) Segment 里挑出 Tracks 元素与全部 SimpleBlock（含各自的 id/长度/载荷）
        Walk(firstHeader + (int)firstSize, source.Length);

        if (tracks.Length == 0) throw new InvalidDataException("夹具里没有 Tracks");
        if (blocks.Count == 0) throw new InvalidDataException("夹具里没有音频块");

        // 3) 拼：EBML 头 + Segment(未知) + Tracks + N × Cluster(未知){ 时间码 + 块 }
        var output = new List<byte>(source.Length * 2);
        output.AddRange(ebmlHeader);

        output.AddRange([0x18, 0x53, 0x80, 0x67]);        // Segment
        output.AddRange(UnknownSize());
        output.AddRange(tracks);

        for (var c = 0; c < clusters; c++)
        {
            output.AddRange([0x1F, 0x43, 0xB6, 0x75]);    // Cluster
            output.AddRange(UnknownSize());
            output.AddRange([0xE7, 0x81, 0x00]);          // Timestamp = 0（解码只看顺序，不看时间码）

            for (var b = 0; b < blocksPerCluster; b++)
                output.AddRange(blocks[(c * blocksPerCluster + b) % blocks.Count]);
        }

        return output.ToArray();

        static byte[] UnknownSize() => [0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

        void Walk(int start, int end)
        {
            var pos = start;
            while (pos < end && TryElement(source, pos, end, out var id, out var size, out var headerLen))
            {
                var body = pos + headerLen;
                var length = size < 0 ? end - body : Math.Min(size, end - body);
                var elemEnd = body + (int)length;

                switch (id)
                {
                    case 0x1654AE6B:                        // Tracks
                        tracks = source[pos..elemEnd];
                        break;

                    case 0xA3:                              // SimpleBlock
                        blocks.Add(source[pos..elemEnd]);
                        break;

                    case 0x18538067:                        // Segment
                    case 0x1F43B675:                        // Cluster
                    case 0xA0:                              // BlockGroup
                    case 0xAE:                              // TrackEntry
                    case 0xE1:                              // Audio
                        Walk(body, elemEnd);
                        break;
                }

                pos = elemEnd;
            }
        }
    }

    /// <summary>读 WAV 的 PCM（测试里只处理我们自己的 16-bit 单声道输出）。</summary>
    public static short[] ReadPcm(byte[] wav)
    {
        var dataLen = BitConverter.ToInt32(wav, 40);
        var pcm = new short[dataLen / 2];
        Buffer.BlockCopy(wav, 44, pcm, 0, dataLen);
        return pcm;
    }

    private static bool TryElement(byte[] d, int pos, int end, out uint id, out long size, out int headerLen)
    {
        id = 0;
        size = 0;
        headerLen = 0;

        var p = pos;
        if (!TryVint(d, ref p, end, keepMarker: true, out var idValue)) return false;

        var idLen = p - pos;
        if (idLen is 0 or > 4) return false;
        id = (uint)idValue;

        var sizeStart = p;
        if (!TryVint(d, ref p, end, keepMarker: false, out var sizeValue)) return false;

        var sizeLen = p - sizeStart;
        var marker = 0x80 >> (sizeLen - 1);
        var unknown = (d[sizeStart] & (marker - 1)) == (marker - 1);
        for (var i = 1; i < sizeLen && unknown; i++)
            if (d[sizeStart + i] != 0xFF) unknown = false;

        size = unknown ? -1 : (long)sizeValue;
        headerLen = p - pos;
        return true;
    }

    private static bool TryVint(byte[] d, ref int pos, int end, bool keepMarker, out ulong value)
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
}
