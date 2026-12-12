using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Agent.Tools;

/// <summary>
/// 起子进程的三条硬契约（2026-12-12）。
///
/// <para><b>为什么要有这一层</b>：2026-12-11 一晚上踩了三个同类 bug，全都是"跨进程边界
/// 没有契约"：</para>
///
/// <list type="number">
/// <item><b>stdin 必须重定向并立刻关闭</b>。无控制台宿主（WinExe）起的子进程会继承一个
/// 无效的标准输入句柄，cmd 一执行就 <c>exit 5</c>、零输出、连日志都没有。
/// 在终端里手动跑同一条命令却不复现 —— 这是最难查的一类。</item>
/// <item><b>编码按内容探测</b>。同一个子进程里，脚本自己的中文输出是 UTF-8（我们设了
/// <c>PYTHONUTF8</c> / <c>chcp</c>），而解释器自己的报错是 OEM 代码页（中文 Windows 936）。
/// 固定用一种必然有一半是乱码。</item>
/// <item><b>工作目录必须显式且存在</b>。指向不存在的目录时 cmd 起不来，现象同样是
/// "0 秒失败、0 行输出"。隐式继承 cwd 还会导致"写到了 A、去 B 验收"。</item>
/// </list>
///
/// <para>这三条写在一处，调用方只负责传 exe/args/cwd。</para>
/// </summary>
internal static class ProcessContract
{
    /// <summary>
    /// 把三条契约应用到 <see cref="ProcessStartInfo"/> 上。
    /// 调用方**仍须**在 <c>Start()</c> 之后立刻 <c>StandardInput.Close()</c>（见 <see cref="CloseStdin"/>）。
    /// </summary>
    /// <param name="psi">待启动的进程信息。</param>
    /// <param name="cwd">工作目录；null/空 = 当前目录；不存在则抛 <see cref="DirectoryNotFoundException"/>。</param>
    public static void Apply(ProcessStartInfo psi, string? cwd)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;      // ★ 契约①：不给管道 = WinExe 宿主下 exit 5

        var dir = string.IsNullOrWhiteSpace(cwd) ? Directory.GetCurrentDirectory() : cwd!.Trim();
        if (!Directory.Exists(dir))
            throw new DirectoryNotFoundException($"工作目录不存在：{dir}");
        psi.WorkingDirectory = dir;
    }

    /// <summary>启动后立刻关掉 stdin（子进程看到 EOF，而不是一个坏句柄）。</summary>
    public static void CloseStdin(Process process)
    {
        try { process.StandardInput.Close(); } catch { }
    }

    /// <summary>
    /// 契约②：按内容猜编码。先 UTF-8 **严格**解（有非法字节即抛），失败再按 OEM 代码页解。
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 不是合法 UTF-8：按控制台 OEM 代码页解（中文 Windows = 936）
        }
        try
        {
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage)
                .GetString(bytes);
        }
        catch
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>把流读成字节（编码探测需要原始字节，<c>ReadToEnd</c> 已经按某种编码解过了）。</summary>
    public static async System.Threading.Tasks.Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }
}
