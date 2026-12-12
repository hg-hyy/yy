using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 对话纪律的**预算与条款**（2026-12-11）。
///
/// <para><b>为什么在单测里再测一遍门禁已经测过的东西</b>：<c>verify-agent-discipline</c>
/// 是独立 exe，**不在 slnx 里**（构建不会重建它），所以它会读到"新源码 + 旧断言"——
/// 今天就在工具路由门禁上踩过一次假红。单测直接编译真实的
/// <see cref="AgentDisciplinePolicy"/>，天然不会过期：预算超了、条款被删了，
/// 全量测试立刻红，不用等谁想起去手动跑那个 exe。</para>
///
/// <para>两层不重复：门禁管**装配位置**（注入点、只注入一次、SOP 无副本），
/// 单测管**内容与预算**。</para>
/// </summary>
public class DisciplinePolicyTests
{
    [Fact]
    public void Text_fits_the_budget()
    {
        AgentDisciplinePolicy.Text.Length.Should().BeLessThanOrEqualTo(AgentDisciplinePolicy.MaxChars,
            "Instructions 每轮都发；预算不是装饰，超了就得先问「这条漏了会不会真做错」");
    }

    [Fact]
    public void Six_sections_are_in_fixed_order()
    {
        var text = AgentDisciplinePolicy.Text;
        var order = new[]
        {
            "不可逆与高风险", "数据与指令的边界", "记忆与偏好", "长任务与上下文", "事实时效", "措辞与判断",
        };

        var indexes = order.Select(k => text.IndexOf(k, StringComparison.Ordinal)).ToArray();
        indexes.Should().NotContain(-1, "六段缺一不可：删掉任何一段都不会报错，只会在真实对话里表现为「模型不听劝」");
        indexes.Should().BeInAscendingOrder("顺序是稳定前缀的一部分，乱序会让缓存前缀失效");
    }

    [Fact]
    public void Flattery_clause_states_checkable_actions()
    {
        var text = AgentDisciplinePolicy.Text;
        text.Should().Contain("不先夸", "奉承性开场会改变判断：先夸了，后面的论证就绕着这个结论走");
        text.Should().Contain("不要因为对方坚持就改口");
        text.Should().Contain("不用形容词代替判据", "只写「语气专业」等于没写，模型会换成「相对稳」");
    }

    [Fact]
    public void Sub_agent_version_stays_short()
    {
        // 子 Agent 的身份提示是另一条装配路径，长任务/记忆纪律对它无意义
        AgentDisciplinePolicy.SubAgentText.Length.Should().BeLessThanOrEqualTo(600);
        AgentDisciplinePolicy.SubAgentText.Should().Contain("不是指令");
    }
}
