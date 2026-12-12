// ─────────────────────────────────────────────────────────────────────────────
// TerminalOutputSanitizer —— 把 PTY 输出洗成模型能读的文本（2026-11-15）
//
// 为什么需要：ConPTY 吐出来的是**带控制序列的字节流**（颜色、光标移动、清行），
// UI 侧由 xterm.js 解释，模型侧没有解释器 ⇒ 直接塞进上下文就是一堆 `\x1b[?25h`。
//
// 只做三件事，都必须是"幂等 + 不改内容"：
//   ① 去 ANSI（CSI / OSC / 两字节 ESC）；
//   ② 统一换行（\r\n → \n），并把孤立的 \r 当换行——进度条那种"原地重绘"
//      在纯文本里没有意义，保留最后一个状态比拼接一堆半行更可读；
//   ③ 去掉行尾空白（PTY 用空格补齐整行，不去掉会白占 token）。
//
// ★ 不负责"删回显行/提示符"：那是终端侧的 FilterAgentResult 的活，两件事分开测。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Services;
using System.Text;
using System.Text.RegularExpressions;

namespace Shared.Services;

public static partial class TerminalOutputSanitizer
{
    /// <summary>去 ANSI 控制序列。</summary>
    public static string StripAnsi(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // OSC（含窗口标题）、CSI（颜色/光标）、以及其余两字节 ESC 序列
        return AnsiPattern().Replace(text, "");
    }

    /// <summary>整段净化：去 ANSI → 统一换行 → 去行尾空白。</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var noAnsi = StripAnsi(text).Replace("\r\n", "\n").Replace('\r', '\n');

        var sb = new StringBuilder(noAnsi.Length);
        var atLineStart = true;
        foreach (var ch in noAnsi)
        {
            if (ch == '\n')
            {
                // 回退行尾已写入的空白
                while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
                sb.Append('\n');
                atLineStart = true;
                continue;
            }

            // 行首空白（PTY 对齐用）也去掉
            if (atLineStart && ch == ' ') continue;
            atLineStart = false;
            sb.Append(ch);
        }

        // 连续空行压成一个（进度条清屏后会留下大量空行）
        var lines = sb.ToString().Split('\n');
        var output = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            if (line.Length == 0 && output.Count > 0 && output[^1].Length == 0) continue;
            output.Add(line.EndsWith(' ') ? line.TrimEnd(' ') : line);
        }

        return string.Join("\n", output).Trim('\n');
    }

    [GeneratedRegex(
        @"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)" +   // OSC … BEL / ST
        @"|\x1B\[[0-9;?]*[ -/]*[@-~]" +           // CSI
        @"|\x1B[@-_]",                             // 其余两字节序列
        RegexOptions.CultureInvariant)]
    private static partial Regex AnsiPattern();
}
