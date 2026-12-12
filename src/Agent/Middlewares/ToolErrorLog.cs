using Core.Helpers;
using System.Text;

namespace Agent.Middlewares;

/// <summary>
/// 工具失败的**结构化账**(2026-11-18,审计 P1-1).
///
/// <para><b>它解决的具体问题</b>:失败的分类只在异常路径上有(<see cref="Core.Models.ToolError"/>),
/// 而本仓工具的失败**大多不抛异常**——它们返回一句"错误:…"(全仓 69 处).于是:</para>
/// <list type="number">
/// <item>统计漏计:按 code 统计时,文本失败一条都不在里面;</item>
/// <item>连续失败不熔断:<c>ToolFailureBreaker</c> 只被异常路径喂数据,模型把同一个坏命令
/// 连打五次也不会被拦;</item>
/// <item>"整轮致命"与"这一页出错"同形:2026-11-17 那次巡检崩溃,报告读起来像
/// "16 个页面自己坏了",实际是整轮跑不下去.</item>
/// </list>
///
/// <para><b>为什么单独落一份 JSONL</b>:日志是给人翻的(<c>logs/ToolCallLogs</c>),
/// 这份是给**统计与门禁**读的:一行一条,字段固定,可 <c>jq</c> 可聚合.
/// 一行不写正文全量,只留 200 字符——账本记的是"哪类失败",不是取证材料.</para>
/// </summary>
public static class ToolErrorLog
{
    /// <summary>保留天数:排障够用,又不至于把日志目录塞满.</summary>
    public const int RetentionDays = 30;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static int _cleaned;

    /// <summary>
    /// ★★★ 2026-12-04（批次并行前置）：进程内串行化写入。
    ///
    /// <para><b>为什么原来没锁也"能用"</b>：一次 run 里工具是串行的，同一天只有一个写者。
    /// 打开 <c>AllowConcurrentInvocation</c> 后，同一批的多个失败会同时开 <c>FileMode.Append</c>
    /// 写同一个 jsonl —— <c>FileShare.ReadWrite</c> 只保证"能同时打开"，不保证"行不交错"，
    /// 两条 JSON 拼成一行会让统计门禁（<c>jq</c> 逐行解析）整份文件读不出来。</para>
    ///
    /// <para>记账是旁路，锁粒度只包"拼行 + 写一行"，不会拖慢工具。</para>
    /// </summary>
    private static readonly object WriteGate = new();

    public static string Root => Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "toolerrors");

    public static string PathFor(DateTime at) => Path.Combine(Root, $"{at:yyyyMMdd}.jsonl");

    /// <summary>记一条失败.<b>绝不抛</b>:记账失败不能影响工具调用本身.</summary>
    public static bool Record(string? sessionId, string? tool, Core.Models.ToolError error)
    {
        if (error is null) return false;

        try
        {
            CleanupOnce();
            Directory.CreateDirectory(Root);

            var now = DateTime.Now;
            string line =
                $$"""{"at":"{{now:O}}","t":{{J(tool)}},"s":{{J(SessionKey(sessionId))}},"c":"{{error.Code}}","r":{{(error.Retryable ? "true" : "false")}},"f":{{(error.IsFatal ? "true" : "false")}},"m":{{J(Cap(error.Message))}}}""";

            lock (WriteGate)
            {
                using var fs = new FileStream(PathFor(now), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(fs, Utf8NoBom);
                writer.WriteLine(line);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>最近 N 条(新的在前).门禁与排障用.</summary>
    public static List<ToolErrorRecord> Recent(int max = 20, string? tool = null)
    {
        var list = new List<ToolErrorRecord>();

        try
        {
            if (!Directory.Exists(Root)) return list;

            foreach (var file in Directory.GetFiles(Root, "*.jsonl").OrderByDescending(f => f, StringComparer.Ordinal))
            {
                foreach (var line in File.ReadLines(file))
                {
                    if (Parse(line) is { } r && (tool is null || string.Equals(r.Tool, tool, StringComparison.OrdinalIgnoreCase)))
                        list.Add(r);
                }
                if (list.Count >= max) break;
            }
        }
        catch
        {
            // 读失败 = 没有记录,不影响任何判定
        }

        return list.OrderByDescending(r => r.At).Take(Math.Max(1, max)).ToList();
    }

    /// <summary>测试用:清掉清理标记(不删文件).</summary>
    internal static void ResetForTests() => Interlocked.Exchange(ref _cleaned, 0);

    public sealed record ToolErrorRecord(DateTime At, string Tool, string Session, string Code, bool Retryable, bool Fatal, string Message);

    private static ToolErrorRecord? Parse(string line)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var root = doc.RootElement;

            return new ToolErrorRecord(
                DateTime.TryParse(Str(root, "at"), out var at) ? at : DateTime.MinValue,
                Str(root, "t"),
                Str(root, "s"),
                Str(root, "c"),
                Bool(root, "r"),
                Bool(root, "f"),
                Str(root, "m"));
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupOnce()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) == 1) return;

        try
        {
            if (!Directory.Exists(Root)) return;

            var deadline = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.GetFiles(Root, "*.jsonl"))
            {
                try { if (File.GetLastWriteTime(file) < deadline) File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static string SessionKey(string? sessionId)
    {
        var raw = (sessionId ?? "").Trim();
        return raw.Length == 0 ? Core.Models.AgentPlanMode.GlobalSessionKey : raw;
    }

    private static string Cap(string s) => s.Length <= 200 ? s : s[..200] + "…";

    private static string J(string? s) => System.Text.Json.JsonSerializer.Serialize(s ?? "");

    private static string Str(System.Text.Json.JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static bool Bool(System.Text.Json.JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
}
