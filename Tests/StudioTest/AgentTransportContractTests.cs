using System.IO;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Web 传输契约（2026-11-29）：能力协商 <c>/meta</c> + trace 旁路（类型化帧）。
///
/// <para>这两件事的失效方式都是**静默**的：<c>/meta</c> 少一个字段，前端就退回"猜"；
/// 控制数据混回正文流，客户端只会在某些正文里丢掉一句话，谁也不报错。所以用源码断言钉住。</para>
/// </summary>
public class AgentTransportContractTests
{
    private static string HostSource()
        => File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Web", "AgentWebHost.cs"))
               .Replace("\r\n", "\n");

    [Fact]
    public void Meta_DeclaresCapabilitiesInsteadOfLettingClientGuess()
    {
        var src = HostSource();

        src.Should().Contain("app.MapGet(\"/meta\"", "/meta 必须存在（未鉴权：客户端要先知道要不要带 token）");
        src.Should().Contain("/v1/meta", "带版本前缀的别名供已鉴权客户端使用");
        src.Should().Contain("requiresToken", "前端据此决定是否注入 Authorization");
        src.Should().Contain("protocolVersion", "协议版本是兼容判断的唯一依据");
        src.Should().Contain("toolSchemaDelta = false",
            "★ 端点无状态、每轮必发全量 tools —— 这里必须如实声明 false，不许写成 true 造成假绿");
        src.Should().Contain("approvalResolved", "审批结算事件也是能力的一部分");
    }

    [Fact]
    public void Stream_UsesTypedFrames_NotNullByteSentinels()
    {
        var src = HostSource();

        // 旧实现用 "\0APPROVAL:" 之类前缀把控制数据拼进正文通道
        src.Should().NotContain("\\u0000APPROVAL:", "控制数据不许再混进正文流");
        src.Should().NotContain("\\u0000TOOL:", "工具轨迹走独立事件");
        src.Should().NotContain("\\u0000NOTICE:");
        src.Should().NotContain("\\u0000ERR:");

        src.Should().Contain("AgentStreamFrame.Text(", "正文是唯一会被当成回复内容的类别");
        src.Should().Contain("AgentStreamFrame.Tool(", "工具轨迹是独立帧");
    }

    [Fact]
    public void CustomProtocol_EmitsToolEvent_SoClientCanRenderProgress()
    {
        var src = HostSource();

        // 自定义协议也要推工具事件：以前只有 AG-UI 展开，网页上工具执行期间只能干等
        src.Should().Contain("WriteEventAsync(ctx.Response, \"tool\"", "工具轨迹要有自己的 SSE 事件名");
        src.Should().Contain("AgUi.FromToolTrace(trace)", "AG-UI 通道仍走标准事件");
    }
}
