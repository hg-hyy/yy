using System.Text;

namespace StudioTest;

/// <summary>
/// 测试用的音频合成工具（2026-12-02）。
///
/// <para><b>为什么不放二进制夹具</b>：验证"超 180 秒裁剪"需要 200~400 秒的音频，做成夹具就是
/// 3~13MB 的仓库垃圾，而且没人能一眼看出里面是什么。这里直接按格式规范拼字节：
/// wav 是定长 PCM，mp3 只要每帧 4 字节的合法帧头，裁剪逻辑关心的正是这两样东西。</para>
///
/// <para>夹具目录里仍然保留**真实录音**（<c>tone-1s.webm/ogg</c>）—— 解码器必须拿真数据验，
/// 合成字节测不出多帧包、立体声下混这些坑。</para>
/// </summary>
internal static class TestAudio
{
    /// <summary>MPEG-1 Layer III / 128kbps / 44.1kHz / 无 padding 的帧长。</summary>
    public const int Mp3FrameLength = 417;

    /// <summary>MPEG-1 Layer III 每帧时长（秒）。</summary>
    public const double Mp3FrameSeconds = 1152.0 / 44_100;

    /// <summary>造一段指定秒数的 16kHz 单声道 wav（440Hz 正弦，便于验证"裁的是开头那一段"）。</summary>
    public static byte[] BuildWav(int seconds, int sampleRate = 16_000)
    {
        const short channels = 1, bits = 16;
        var byteRate = sampleRate * channels * bits / 8;
        var dataLen = byteRate * seconds;
        var wav = new byte[44 + dataLen];

        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.TryWriteBytes(wav.AsSpan(4), 36 + dataLen);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BitConverter.TryWriteBytes(wav.AsSpan(16), 16);                      // fmt 块长
        BitConverter.TryWriteBytes(wav.AsSpan(20), (short)1);                // PCM
        BitConverter.TryWriteBytes(wav.AsSpan(22), channels);
        BitConverter.TryWriteBytes(wav.AsSpan(24), sampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28), byteRate);
        BitConverter.TryWriteBytes(wav.AsSpan(32), (short)(channels * bits / 8));
        BitConverter.TryWriteBytes(wav.AsSpan(34), bits);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.TryWriteBytes(wav.AsSpan(40), dataLen);

        for (var i = 0; i < dataLen / 2; i++)
        {
            BitConverter.TryWriteBytes(wav.AsSpan(44 + i * 2),
                (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / sampleRate)));
        }

        return wav;
    }

    /// <summary>造一段指定秒数的 MPEG-1 Layer III 流（帧头 + 全零负载，只用来验证边界计算）。</summary>
    public static byte[] BuildMp3(int seconds)
    {
        var frames = (int)Math.Ceiling(seconds / Mp3FrameSeconds);
        var mp3 = new byte[frames * Mp3FrameLength];

        for (var i = 0; i < frames; i++)
        {
            var o = i * Mp3FrameLength;
            mp3[o] = 0xFF;
            mp3[o + 1] = 0xFB;   // MPEG-1 / Layer III
            mp3[o + 2] = 0x90;   // 128kbps / 44.1kHz / 无 padding
            mp3[o + 3] = 0x00;
        }

        return mp3;
    }
}
