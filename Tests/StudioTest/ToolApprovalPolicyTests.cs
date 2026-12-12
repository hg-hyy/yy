using Core.Models;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工具审批的超时策略（2026-11-19）。
///
/// <para><b>为什么只测这几条</b>：真正要钉住的不是"默认多少秒"，而是两个方向性错误 ——
/// ① 把 0 当成"夹到最小值"（那会让"不超时"变成"1 秒就超时"，审批根本来不及看）；
/// ② 上界没夹（有人填 99999 就等于没有超时，等于回到"永久挂住"的老毛病）。</para>
/// </summary>
public class ToolApprovalPolicyTests
{
    [Theory]
    [InlineData(120, 120)]
    [InlineData(1, 1)]
    [InlineData(3600, 3600)]
    [InlineData(99999, 3600)]   // 上界
    public void 正数原样生效_超上限夹到一小时(int input, int expected)
    {
        try
        {
            ToolApprovalPolicy.SetTimeoutForTests(input);
            Assert.Equal(expected, ToolApprovalPolicy.TimeoutSeconds);
        }
        finally
        {
            ToolApprovalPolicy.SetTimeoutForTests(null);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void 零或负数表示不超时_不能被夹成最小值(int input)
    {
        // 夹成 1 秒的后果是"人还没看清命令就已经按拒绝走了"
        try
        {
            ToolApprovalPolicy.SetTimeoutForTests(input);
            Assert.Equal(0, ToolApprovalPolicy.TimeoutSeconds);
        }
        finally
        {
            ToolApprovalPolicy.SetTimeoutForTests(null);
        }
    }

    [Fact]
    public void 恢复默认后是一个有界的正数()
    {
        ToolApprovalPolicy.SetTimeoutForTests(null);

        // 环境变量/配置文件存在时会覆盖，所以只断言"有界且为正"
        Assert.True(ToolApprovalPolicy.TimeoutSeconds > 0,
            "默认必须是有界值 —— 人走开时不能永久挂住");
        Assert.True(ToolApprovalPolicy.TimeoutSeconds <= ToolApprovalPolicy.MaxTimeoutSeconds);
    }
}
