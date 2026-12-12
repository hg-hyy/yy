using Core.Models;
using Xunit;

namespace StudioTest;

/// <summary>
/// 无人值守作用域（2026-11-19）。
///
/// <para><b>要钉住的是什么</b>：定时任务跑起来时产品 UI 通常是在的，
/// <c>AskUserPolicy</c> 会判成"有人"并真的弹窗 —— 半夜弹一个"请选择方案"，
/// 没人点，白等满 120 秒超时才继续。这条不会报错、不会挂死，只会让用户第二天
/// 看到"任务跑了但什么都干成"。</para>
///
/// <para>所以判据是：作用域内 <b>prompt 根本不被调用</b>（不弹窗），直接返回 Auto。</para>
/// </summary>
public class AskUserUnattendedTests
{
    [Fact]
    public async Task 作用域内立即返回Auto且不调用弹窗()
    {
        int promptCalls = 0;

        using (AskUserPolicy.EnterUnattended())
        {
            Assert.True(AskUserPolicy.IsUnattended);

            var (reply, source) = await AskUserPolicy
                .WaitAsync(_ => { promptCalls++; return Task.FromResult<AskUserReply?>(new AskUserReply("x", false)); });

            Assert.Null(reply);
            Assert.Equal(AskUserReplySource.Auto, source);
            Assert.Equal(0, promptCalls);   // ← 关键：压根不该弹
        }

        Assert.False(AskUserPolicy.IsUnattended);
    }

    [Fact]
    public async Task 离开作用域后恢复_不污染正常会话()
    {
        using (AskUserPolicy.EnterUnattended()) { }

        // 作用域外：对话框应该照常被调用（这里用 prompt 被调用次数证明"没有被静默降级"）
        int promptCalls = 0;
        var (reply, source) = await AskUserPolicy
            .WaitAsync(_ =>
            {
                promptCalls++;
                return Task.FromResult<AskUserReply?>(new AskUserReply("用户答了", false));
            });

        Assert.Equal(1, promptCalls);
        Assert.Equal(AskUserReplySource.Human, source);
        Assert.Equal("用户答了", reply?.Answer);
    }

    [Fact]
    public void 嵌套作用域内层Dispose不影响外层()
    {
        using (AskUserPolicy.EnterUnattended())
        {
            using (AskUserPolicy.EnterUnattended())
                Assert.True(AskUserPolicy.IsUnattended);

            // 内层退出后外层仍在作用域内 —— 用普通 bool 字段实现时这里会提前失效
            Assert.True(AskUserPolicy.IsUnattended);
        }

        Assert.False(AskUserPolicy.IsUnattended);
    }

    [Fact]
    public void 重复Dispose不会把上层状态清掉()
    {
        var scope = AskUserPolicy.EnterUnattended();
        scope.Dispose();
        scope.Dispose();   // 幂等：第二次不能把 outer 的状态也改掉

        Assert.False(AskUserPolicy.IsUnattended);
    }
}
