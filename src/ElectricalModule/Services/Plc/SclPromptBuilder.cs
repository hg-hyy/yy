using System.Text;
using System.Text.RegularExpressions;
using Core.Models;

namespace ElectricalModule.Services.Plc;

/// <summary>
/// TIA SCL 生成的提示词拼装。从 ElectricalDesignViewModel 抽出——
/// 应用内命令与 tools/scl-cli 离线测试走同一份代码，保证测试验的就是生产路径。
/// </summary>
public static class SclPromptBuilder
{
    public static string BuildTiaUserPrompt(IoList io, string ioTable, PlcIoContext plc)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 控制器: {io.ControllerType}（目标平台：{io.TargetPlatform}）");
        sb.AppendLine();
        sb.AppendLine("## IO 清单（已由工程师确认，只能使用这里的符号）");
        sb.AppendLine(ioTable);

        if (plc.SafetyCircuits.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 安全相关输入");
            foreach (var s in plc.SafetyCircuits) sb.AppendLine($"- {s}");
        }

        sb.AppendLine();
        sb.AppendLine("## 控制要求");
        sb.AppendLine(string.IsNullOrWhiteSpace(io.ControlRequirements)
            ? "（用户未提供。只实现最通用的启保停、急停和过载处理，不要编造工艺顺序，缺少的信息用“需补充：…”注释标出。）"
            : io.ControlRequirements.Trim());

        sb.AppendLine();
        sb.AppendLine("请生成完整的 SCL 程序。");
        return sb.ToString();
    }

    /// <summary>提取代码块；有多个代码块时取最长的，没有围栏时原样返回。</summary>
    public static string ExtractCodeBlock(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var blocks = Regex.Matches(text, @"```[A-Za-z0-9_+-]*[ \t]*\r?\n(.*?)```", RegexOptions.Singleline)
                          .Select(m => m.Groups[1].Value)
                          .ToList();
        return (blocks.Count > 0 ? blocks.OrderByDescending(b => b.Length).First() : text).Trim();
    }
}
