using Core.Models;
using Microsoft.Extensions.AI;
using Core.Helpers;
using System.ComponentModel;
using System.IO;
using System.Text;

namespace Agent.Tools;

/// <summary>
/// 计划模式工具（<c>EnterPlanMode</c> / <c>ExitPlanMode</c>）。
///
/// <para>借鉴 DeepSeek Harness 的 plan 子系统：解决的失败模式是
/// **未经用户审阅就动手**——改电气图、改测试脚本这类有副作用的操作，
/// 出错后再回滚的成本远高于先看一眼计划。</para>
///
/// <para>**ExitPlanMode 走审批**（<c>AgentFactory</c> 里用 ApprovalRequiredAIFunction 包装）：
/// 弹窗确认 = 用户评审动作本身。批准 ⇔ 计划落盘；拒绝 ⇔ 模型继续规划。</para>
/// </summary>
public static class PlanTools
{
    [Description(
        "进入计划模式：之后你只能调研（读文件/搜索/读网页），不得修改文件或执行脚本；" +
        "整理好计划后调用 ExitPlanMode 提交评审。适用于改电气图、改测试脚本等有副作用的操作之前。")]
    public static string EnterPlanMode()
    {
        if (AgentPlanMode.IsActive) return "已在计划模式中。";
        AgentPlanMode.Set(true);
        return "✓ 已进入计划模式。请完成调研后把计划整理为 Markdown（以 # 标题开头），调用 ExitPlanMode 提交评审。";
    }

    [Description(
        "退出计划模式并提交计划给用户评审。plan 必须是以 # 标题开头的 Markdown。" +
        "用户批准后计划会落盘并恢复你的执行权；拒绝时按用户反馈继续规划。")]
    public static string ExitPlanMode(
        [Description("完整计划，Markdown 格式，必须以 # 标题开头")] string plan)
    {
        var text = (plan ?? "").TrimStart();

        if (!AgentPlanMode.IsActive)
            return "✗ 当前不在计划模式中，无需提交（先调用 EnterPlanMode）。";

        // ★ dsh 的规则：计划 Markdown 必须以 # 标题开头——保证这是一份「可读的方案」，
        //   而不是一句话或一段代码。校验失败要让模型明确知道哪里错、怎么改。
        if (!text.StartsWith("#", StringComparison.Ordinal))
        {
            return "✗ 计划未提交：Markdown 必须以 # 标题开头（例如：【# 测试脚本改造计划】）。" +
                   "请整理为分节计划后重新调用 ExitPlanMode。";
        }

        if (text.Length < 40)
        {
            return "✗ 计划未提交：内容太短（不足 40 字符），不构成一份可评审的计划。请展开步骤、范围与验收标准。";
        }

        string? path;
        try
        {
            var dir = Path.Combine(AppLogFiles.LogsDirectory, "plans");
            Directory.CreateDirectory(dir);
            path = Path.Combine(dir, $"plan-{DateTime.Now:yyyyMMdd-HHmmss}.md");
            File.WriteAllText(path, text, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return $"✗ 计划落盘失败（{ex.Message}）。计划内容仍会展示给用户，请等待用户在对话中确认。";
        }

        AgentPlanMode.Set(false);
        return $"✓ 计划已提交并保存至 {path}。" +
               "等待用户确认：批准后开始执行；驳回时按反馈修改计划（可再次 ExitPlanMode 提交）。";
    }
}
