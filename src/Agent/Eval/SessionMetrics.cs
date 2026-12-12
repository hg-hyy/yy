using Core.Helpers;
using System.Text.Json;

namespace Agent.Eval;

/// <summary>
/// 从**真实会话日志**回算评测事实(<c>logs/sessions/&lt;sid&gt;.jsonl</c>).
///
/// <para><b>为什么需要它</b>:审计要的是"20~50 条**真实轨迹** × 3 次".真模型跑一次要钱要网,
/// 而产品每天都在产生轨迹——同一份 <see cref="EvalTrace"/> 既能由 live 执行产出,也能从这些
/// 轨迹里算出来.这样"基线"用的是**真发生过的事**,不是造出来的数.</para>
///
/// <para><b>口径刻意保守</b>:
/// ① 只有 <c>turn/end</c> 才算一轮(<c>turn/start</c> 可能是被中断的空轮);
/// ② "给出回答"= 最后一轮的 <c>stopReason</c> 是 None **且** <c>textHead</c> 非空——
///    跑完工具空着收尾(<c>NoFinalAnswer</c>)在用户眼里就是"什么都没发生",不能算成功;
/// ③ 日志读不了 ⇒ 返回 null,调用方自己决定"跳过"还是"失败",不伪造一条通过的记录.</para>
/// </summary>
public static class SessionMetrics
{
    /// <summary>默认扫描目录(产品的会话日志根).</summary>
    public static string DefaultRoot => Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "sessions");

    /// <summary>按修改时间倒序列出会话日志(新的在前).</summary>
    public static IReadOnlyList<string> ListSessionFiles(string? root = null, int max = 50)
    {
        try
        {
            var dir = root ?? DefaultRoot;
            if (!Directory.Exists(dir)) return [];

            return new DirectoryInfo(dir)
                .GetFiles("*.jsonl")
                .Where(f => !f.Name.Contains(".messages.", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(Math.Max(1, max))
                .Select(f => f.FullName)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static EvalTrace? FromFile(string path)
    {
        try
        {
            return File.Exists(path) ? FromLines(File.ReadLines(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把一段会话事件流算成事实.</summary>
    public static EvalTrace FromLines(IEnumerable<string> lines)
    {
        var trace = new EvalTrace();

        int lastStop = 0;
        string? lastTextHead = null;
        bool sawTurnEnd = false;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var kind = Str(root, "kind");

                if (kind == "tool/call")
                {
                    var name = Str(root, "toolName");
                    if (name.Length == 0) name = Str(root, "tool");
                    if (name.Length > 0) trace.CalledTools.Add(name);
                    continue;
                }

                if (kind != "turn/end") continue;

                sawTurnEnd = true;
                trace.Rounds++;
                trace.InputTokens += Num(root, "inputTokens");
                trace.OutputTokens += Num(root, "outputTokens");
                trace.ElapsedMs += Num(root, "durationMs");

                lastStop = (int)Num(root, "stopReason");
                lastTextHead = Str(root, "textHead");
            }
            catch
            {
                // 单行坏了跳过:轨迹是辅助证据,不值得为一行坏数据丢掉整份
            }
        }

        if (!sawTurnEnd)
        {
            trace.Error = "会话日志里没有完成的轮次（可能被中断或只有一半）";
            return trace;
        }

        trace.Answered = lastStop == 0 && !string.IsNullOrWhiteSpace(lastTextHead);
        if (lastStop != 0) trace.Error = "结束原因：" + StopName(lastStop);
        return trace;
    }

    /// <summary><c>AgentStopReason</c> 的序号 → 名字(日志里存的是数字,不引 Agent 层依赖).</summary>
    private static string StopName(int value) => value switch
    {
        1 => "OutputLength",
        2 => "GoalBudgetExhausted",
        3 => "ApprovalLimit",
        4 => "DenialStreak",
        5 => "Cancelled",
        6 => "NoFinalAnswer",
        7 => "Failure",
        8 => "EmptyReply",
        _ => "None",
    };

    private static string Str(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Null or JsonValueKind.Undefined => "",
            _ => v.ToString(),
        };
    }

    private static long Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return 0;
    }
}
