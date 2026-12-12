using Core.Models;
using Xunit;

namespace StudioTest;

/// <summary>
/// 定时任务结论判读（2026-11-19）。
///
/// <para><b>为什么要测</b>：这里判错的方向只有一个 —— **把失败读成成功**。
/// 而定时任务无人盯着，判成 Completed 就等于"今天跑过了、一切正常"，
/// 用户不会再去看报告。所以宁可把"说不清"的回复判成失败，也不要给它绿灯。</para>
/// </summary>
public class TaskOutcomeTests
{
    [Fact]
    public void 失败标记优先于正文里的成功字样()
    {
        // 模型完全可能写"通过 51 / 失败 4，其中 4 条为已知缺口"——工具是成功的，
        // 但用例有失败；这种情况必须按失败记，否则报告里的红项永远进不了任务状态
        var (ok, detail) = TaskOutcome.Parse("执行完毕：通过 51 / 失败 4。\n[TASK_FAIL] 4 条用例失败，均为已知缺口");

        Assert.False(ok);
        Assert.Contains("4 条用例失败", detail);
    }

    [Fact]
    public void 成功标记里的失败字样不影响判定()
    {
        // 标记是模型对结论的显式声明，优先于任何关键字猜测
        var (ok, detail) = TaskOutcome.Parse("[TASK_OK] 通过 12 / 失败 0");

        Assert.True(ok);
        Assert.Contains("通过 12", detail);
    }

    [Fact]
    public void 没有标记时按关键字判失败()
    {
        Assert.False(TaskOutcome.Parse("错误：浏览器未就绪，未执行").Ok);

        // ❌ 与 [BLOCKED] 是本项目既有的失败信号（StepWorkflow 的提示词约定）
        Assert.False(TaskOutcome.Parse("❌ 用例执行失败").Ok);
        Assert.False(TaskOutcome.Parse("[BLOCKED]: 登录失败").Ok);
    }

    [Fact]
    public void 没有标记也没有失败信号时判成功但注明()
    {
        var (ok, detail) = TaskOutcome.Parse("已执行 RunSelectedTestCases，共 12 条，通过 12。");

        Assert.True(ok);
        Assert.Contains("未按格式给出标记", detail);   // 留痕：模型没遵守格式
    }

    [Fact]
    public void 空回复必须判失败()
    {
        // 模型超时/被取消时会拿到空串；判成功等于"什么都没干但绿灯"
        Assert.False(TaskOutcome.Parse("").Ok);
        Assert.False(TaskOutcome.Parse("   ").Ok);
        Assert.False(TaskOutcome.Parse(null).Ok);
    }

    [Fact]
    public void 取最后一个标记_模型改口时以后说的为准()
    {
        // 先写 OK 再纠正为 FAIL（常见于模型自查后改结论）
        var (ok, _) = TaskOutcome.Parse("[TASK_OK] 看起来没问题\n[TASK_FAIL] 再核对发现浏览器已断开");
        Assert.False(ok);
    }

    [Fact]
    public void 标记后的正文被清洗成一行且限长()
    {
        var longTail = new string('x', 900);
        var (_, detail) = TaskOutcome.Parse($"[TASK_OK] `通过 1 / 失败 0`\n\n{longTail}");

        Assert.DoesNotContain("\n", detail);
        Assert.DoesNotContain("`", detail);
        Assert.True(detail.Length <= 501, $"详情应被截断，实际 {detail.Length}");
    }
}
