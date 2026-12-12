namespace Core.Helpers;

/// <summary>
/// 2026-11-17: 纯文本规范化 - 把"从 Word/PDF/网页抠出来的文本"变成人能读,模型能引用的文本.
///
/// <para><b>为什么需要</b>: 实测用户让 Agent 把 .doc 转成 txt, Agent 用 Word COM 的
/// "另存为文本", 产物里全是 CR 换行和 BEL 字符 - 后者是 Word 的表格单元格分隔符.
/// 打开后所有内容挤成一行, 单元格之间冒出方块乱码. 用户看到的就是"生成的 txt 有乱码",
/// 其实编码没错, 是 UTF-8; 错的是控制字符与行尾.</para>
///
/// <para><b>处理规则</b>, 每条都对应一类真实脏数据:
/// <list type="bullet">
///   <item>CRLF 与孤立 CR 统一成 LF - Word/老 macOS 文本,剪贴板粘贴常见;</item>
///   <item>BEL 换成制表符 - Word 用它分隔表格单元格, 换成制表符后表格至少能读;</item>
///   <item>其余 C0 控制字符与 DEL 直接丢弃 - 包括垂直制表,换页,SUB 这些不可见字符;</item>
///   <item>正文里残留的 BOM 丢弃 - 否则第一个字符永远"看不见".</item>
/// </list>
/// 保留制表符与换行, 不做空行压缩 - 压缩会让分节信息消失.</para>
///
/// <para><b>只做显示/传输层的规范化</b>: 调用方决定是否写回磁盘. 读取侧 ReadFile 只在返回值上做,
/// 绝不动用户文件; 编辑器侧同样只在缓冲区里做, 用户不保存就不落盘.</para>
/// </summary>
public static class TextNormalizer
{
    /// <summary>Word 的表格单元格分隔符, 即 BEL 控制字符 U+0007.</summary>
    public const char WordCellSeparator = (char)7;

    /// <summary>把脏文本规范成 LF 换行且不含 C0 控制字符的文本.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\r':
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    sb.Append('\n');
                    break;

                case WordCellSeparator:
                    sb.Append('\t');
                    break;

                case '\n':
                case '\t':
                    sb.Append(c);
                    break;

                case '\uFEFF':
                    break;   // BOM 混进正文: 丢掉, 否则第一个字符永远"看不见"

                default:
                    // C0 控制字符与 DEL 一律丢弃; 已处理的制表/换行在上面的分支里
                    if (c < 0x20 || c == 0x7F) break;
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 这段文本是否需要规范化. 判据是真脏: CR 换行,Word 分隔符,其它控制字符.
    /// 用于日志与"是否提示用户"的判断.
    /// </summary>
    public static bool NeedsNormalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        foreach (var c in text)
        {
            if (c == '\r' || c == WordCellSeparator || c == '\uFEFF') return true;
            if (c < 0x20 && c != '\n' && c != '\t') return true;
        }
        return false;
    }
}
