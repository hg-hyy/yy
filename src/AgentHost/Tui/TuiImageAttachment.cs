using System.Text.RegularExpressions;

namespace AgentHost.Tui;

/// <summary>
/// 从一行输入里认出图片附件（2026-12-10，P4-2 贴图）。
///
/// <para><b>为什么是"认路径"而不是"读剪贴板"</b>：终端里粘贴图片这件事，Windows Terminal
/// 只把**文件路径**当文本送进来（把截图文件拖进窗口就是这个行为）；真·剪贴板位图要
/// P/Invoke <c>GetClipboardData(CF_DIB)</c> 再自己编码成 PNG，那属于平台专有代码，
/// 放进跨平台的 AgentHost 会把 Linux 构建带坏。所以先做"拖文件进来就能用"，
/// 这条路覆盖了绝大多数场景（截图工具存成文件、资源管理器拖拽）。</para>
/// </summary>
internal static class TuiImageAttachment
{
    private static readonly string[] Extensions =
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    /// <summary>扩展名是不是图片。</summary>
    public static bool IsImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path.Trim().Trim('"', '\''));
        return Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 从输入文本里挑出**真实存在**的图片路径。
    ///
    /// <para>支持带引号（路径有空格时终端会加引号）和不带引号两种形态；
    /// 不存在的路径不认，避免把正文里提到的 <c>a.png</c> 也当附件。</para>
    /// </summary>
    /// <param name="exists">测试注入用；默认 <see cref="File.Exists(string)"/>。</param>
    public static IReadOnlyList<string> Detect(string? text, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();

        var probe = exists ?? File.Exists;
        var found = new List<string>();

        // 引号包裹的优先（路径里带空格只能靠它）
        foreach (Match m in Regex.Matches(text, "\"([^\"]+)\"|'([^']+)'"))
        {
            var path = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            if (IsImagePath(path) && probe(path) && !found.Contains(path, StringComparer.OrdinalIgnoreCase))
                found.Add(path);
        }

        // 裸路径：Windows 盘符路径或 Unix 绝对路径
        foreach (Match m in Regex.Matches(text, @"(?:[A-Za-z]:\\[^\s""']+|/[^\s""']+)"))
        {
            var path = m.Value.Trim();
            if (IsImagePath(path) && probe(path) && !found.Contains(path, StringComparer.OrdinalIgnoreCase))
                found.Add(path);
        }

        return found;
    }
}
