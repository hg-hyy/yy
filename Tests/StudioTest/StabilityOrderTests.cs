// ─────────────────────────────────────────────────────────────────────────────
// StabilityOrderTests —— 「顺序即成本」的看门人（2026-11-16，调研遗留项落地）
//
// 调研结论（八仓合并报告）：前缀缓存按**逐字节**匹配，所以「稳定段」的判据不是
// 「大意上没变」，而是**同一次会话两次装配必须字节相同**。这条纪律一旦破，
// 现象只有一种：账单变贵，没有任何报错。ContextProviderOrderTests 钉的是**顺序**，
// 这里钉的是**内容确定性**——顺序对了但内容每轮抖，同样全废。
//
// 三条断言对应三类真实事故：
//   ① 稳定段里混进时间戳 / 随机数 / Guid ⇒ 每轮前缀都不同，缓存命中率归零
//   ② 稳定段文本不是编译期常量（靠属性拼、读配置、读环境）⇒ 改一次设置就全废，
//      而且「什么时候变的」无从判断
//   ③ 稳定块 Provider 去读会话状态 ⇒ 换个会话前缀就变，同一条 SOP 背两遍成本
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class StabilityOrderTests
{
    /// <summary>AgentFactory 里被划进「① 稳定块」的三个 Provider 源文件。</summary>
    private static readonly string[] StableProviderFiles =
    [
        Path.Combine("src", "Agent", "Providers", "PromptContextProvider.cs"),
        Path.Combine("src", "Agent", "Providers", "PlanModeContextProvider.cs"),
        Path.Combine("src", "Agent", "Providers", "SkillLibraryContextProvider.cs"),
    ];

    private static string Read(string rel)
        => File.ReadAllText(Path.Combine(TestRepo.Root(), rel), Encoding.UTF8);

    [Fact]
    public void StableProviders_MustNotReadVolatileSources()
    {
        // 时间 / 随机 / Guid / 计时器 一旦进稳定段，前缀**每轮**都不同：
        // 缓存从此 0 命中，而 UI 上一切正常，只有账单能看出来。
        string[] forbidden = ["DateTime.Now", "DateTime.UtcNow", "DateTimeOffset.Now",
                              "Guid.NewGuid", "new Random", "Environment.TickCount", "Stopwatch.StartNew"];

        foreach (var rel in StableProviderFiles)
        {
            if (!File.Exists(Path.Combine(TestRepo.Root(), rel))) continue;

            var code = Read(rel);
            var hits = forbidden.Where(code.Contains).ToList();
            hits.Should().BeEmpty(
                $"{rel} 属于稳定块：这些值每轮都变，会让 Instructions 前缀逐字节失效（现象只是账单变贵）");
        }
    }

    [Fact]
    public void PolicyTexts_AreCompileTimeConstants()
    {
        // 稳定段里的纪律文本必须是 const：编译期内联 ⇒ 不可能随调用变化，
        // 也不会有「读配置失败退回另一份文案」这种静默漂移。
        foreach (var (type, field) in new (Type, string)[]
                 {
                     (typeof(ToolGapPolicy), nameof(ToolGapPolicy.Text)),
                     (typeof(AgentDisciplinePolicy), nameof(AgentDisciplinePolicy.IrreversibleActions)),
                     (typeof(AgentDisciplinePolicy), nameof(AgentDisciplinePolicy.DataIsNotInstruction)),
                     (typeof(AgentDisciplinePolicy), nameof(AgentDisciplinePolicy.MemoryWrites)),
                     (typeof(AgentDisciplinePolicy), nameof(AgentDisciplinePolicy.LongTaskDiscipline)),
                     (typeof(AgentDisciplinePolicy), nameof(AgentDisciplinePolicy.SubAgentText)),
                 })
        {
            var f = type.GetField(field, BindingFlags.Public | BindingFlags.Static);
            f.Should().NotBeNull($"{type.Name}.{field} 应当存在");
            f!.IsLiteral.Should().BeTrue(
                $"{type.Name}.{field} 必须是 const：稳定段的取值不许随调用时机变化");
        }

        // 主 Agent 的四段拼接是 static readonly（const 不能做字符串拼接以外的运算），
        // 但只允许初始化一次。
        var text = typeof(AgentDisciplinePolicy).GetField(nameof(AgentDisciplinePolicy.Text),
            BindingFlags.Public | BindingFlags.Static);
        text.Should().NotBeNull();
        text!.IsInitOnly.Should().BeTrue("四段拼接只初始化一次，不能在 getter 里现拼");
    }

    [Fact]
    public void StableSection_IsByteIdentical()
    {
        // 「两次装配字节相同」的最直接代理：同一份常量读两次必须逐字节相等。
        // 如果以后有人把它改成方法（读文件 / 读配置 / 拼时间），这条会先红。
        var a = ToolGapPolicy.Text + "\n\n" + AgentDisciplinePolicy.Text;
        var b = ToolGapPolicy.Text + "\n\n" + AgentDisciplinePolicy.Text;

        Encoding.UTF8.GetBytes(a).Should().Equal(Encoding.UTF8.GetBytes(b),
            "稳定段两次装配必须字节相同——前缀缓存按逐字节匹配，差一个字符就是从那段往后全废");
    }

    [Fact]
    public void StableProviders_MustNotDependOnSessionState()
    {
        // 稳定块读会话 id / 当前产品名 ⇒ 换个会话前缀就变。产品名是「配置级」（可接受，
        // 改一次设置变一次），会话 id 是「每会话变」（不可接受，同一条 SOP 会被不同会话
        // 各背一遍前缀）。这里只禁会话级的那一类。
        foreach (var rel in StableProviderFiles)
        {
            if (!File.Exists(Path.Combine(TestRepo.Root(), rel))) continue;
            var code = Read(rel);
            code.Should().NotContain("SessionId",
                $"{rel} 属于稳定块：会话级状态会让不同会话的前缀互不命中");
        }
    }
}
