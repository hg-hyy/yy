using System.IO;
using System.Text;

namespace SoSModule.Services;

/// <summary>
/// 读本地文本，给 diff 用。
///
/// 不能直接 File.ReadAllText：SOS 库里的中文文件大多还是 GBK，
/// 按 UTF-8 读会整篇变成替换符 —— 两边都烂成一样，反而看不出到底改了哪一行。
/// 顺序：BOM（UTF-8 / UTF-16）→ 能严格按 UTF-8 解出来的就当 UTF-8 → 都不行按 GB18030。
/// </summary>
public static class TextFileReader
{
    public static string Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        // 记事本「Unicode / Unicode big endian」另存出来的就是这两种 BOM
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }
}
