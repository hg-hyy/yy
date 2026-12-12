// ─────────────────────────────────────────────────────────────────────────────
// AgentRuntimeAuditBatch7Tests —— 第七批（K3 / P1 / P2 / P3）的看门人。
//
// 这一批全是「静默失效」型问题：没有一个会报错，只会表现为
//   K3 新会话不再提取偏好 / P1 SOP 步骤凭空消失 / P2 名单两份各说一套 /
//   P3 改完 prompt_role.txt 以为生效其实没重读。
// 所以能测行为的测行为（P1 的替换、P3 的 mtime 重读），剩下的钉形状。
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Text;
using Agent.Memory;
using Agent.Providers;
using Agent.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

public class AgentRuntimeAuditBatch7Tests
{
    private static string RepoFile(params string[] parts)
        => File.ReadAllText(Path.Combine(TestRepo.Root(), Path.Combine(parts)), Encoding.UTF8)
            .Replace("\r\n", "\n");

    // ═══════════════════════════════════════════════════════════════════════
    // K3 —— 偏好提取计数：本会话两成、全局防呆
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void K3_SessionCounterNeverPersists()
    {
        // 核心判据：只要 SessionExtractAttempts 跟着 autotest-memory.json 落盘，
        // 它就又变回"这个产品试过了" ⇒ 新会话不再提取，K3 原地复现。
        var json = JsonConvert.SerializeObject(new UnitTestContext
        {
            ExtractAttempts = 7,
            SessionExtractAttempts = 2,
        });

        json.Should().Contain("ExtractAttempts\"", "全局计数必须照旧落盘（防呆上限要用）");
        json.Should().NotContain("SessionExtractAttempts",
            "会话级计数一旦落盘，跨会话就退化成全局计数");
    }

    [Fact]
    public void K3_SessionCounterIgnoredOnLoad()
    {
        // 老文件里如果有残留字段（比如中间版本写过），读回来必须是 0，不能"继承"上次会话的额度
        var ctx = JsonConvert.DeserializeObject<UnitTestContext>(
            """{"ExtractAttempts":7,"SessionExtractAttempts":9}""");

        ctx.Should().NotBeNull();
        ctx!.ExtractAttempts.Should().Be(7);
        ctx.SessionExtractAttempts.Should().Be(0, "新会话必须从零开始记本会话次数");
    }

    [Fact]
    public void K3_SessionGateIsCheckedBeforeGlobalGate()
    {
        var src = RepoFile("src", "Agent", "Memory", "UnitTestMemory.cs");

        int session = src.IndexOf("ctx.SessionExtractAttempts >= MaxExtractAttempts", StringComparison.Ordinal);
        int global = src.IndexOf("ctx.ExtractAttempts >= MaxGlobalExtractAttempts", StringComparison.Ordinal);

        session.Should().BeGreaterThan(0, "会话级判据必须在 StoreAIContextAsync 里");
        global.Should().BeGreaterThan(0, "全局防呆上限必须还在");
        session.Should().BeLessThan(global,
            "先判会话再判全局：反过来的话全局上限一旦触发，会话级提示就永远轮不到（用户看不到原因）");
    }

    [Fact]
    public void K3_BothCountersIncrementTogether()
    {
        var src = RepoFile("src", "Agent", "Memory", "UnitTestMemory.cs");

        src.Should().Contain("ctx.SessionExtractAttempts++;");
        src.Should().Contain("ctx.ExtractAttempts++;");

        int session = src.IndexOf("ctx.SessionExtractAttempts++;", StringComparison.Ordinal);
        int global = src.IndexOf("ctx.ExtractAttempts++;", StringComparison.Ordinal);
        (global - session).Should().BeLessThan(120,
            "两个计数必须挨着涨——分开写容易只改一处，变成'本会话次数在涨、全局不涨'（防呆失效）");
    }

    [Fact]
    public void K3_ThresholdsAreTwoAndFifty()
    {
        var src = RepoFile("src", "Agent", "Memory", "UnitTestMemory.cs");

        src.Should().Contain("private const int MaxExtractAttempts = 2;");
        src.Should().Contain("private const int MaxGlobalExtractAttempts = 50;",
            "全局上限是「每会话 2 次」之上的第二道闸，删了就等于没有防呆");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // P1 —— 禁用工具的 SOP 行：替换成占位，不删行
    // ═══════════════════════════════════════════════════════════════════════

    private static PromptContextProvider NewProvider(List<string> enabledTools) => new(
        new Mock<IPromptService>().Object,
        new Mock<IStudioInterface>().Object,
        new Mock<IStorageService>().Object,
        enabledTools);

    [Fact]
    public void P1_DisabledToolLineBecomesPlaceholder()
    {
        var enabled = new List<string> { "RunSelectedTestCases" };
        var provider = NewProvider(enabled);

        var output = provider.ScrubDisabledToolInstructions(
            "3. 调用 GenerateTestPlan 生成测试计划\n4. 调用 RunSelectedTestCases 执行", enabled);

        output.Should().Contain(ToolGapPolicy.DisabledStepPlaceholder,
            "被禁用的工具必须换成占位文本");
        output.Should().NotContain("GenerateTestPlan", "禁用工具名不该留在提示词里继续诱导调用");
        output.Should().Contain("RunSelectedTestCases", "启用的工具原样保留");
    }

    [Fact]
    public void P1_LineCountIsPreserved()
    {
        // ★ 这是 P1 与旧实现的区别所在：旧实现 `continue` 直接丢掉整行 ⇒ 步骤号断号
        var enabled = new List<string>();
        var provider = NewProvider(enabled);

        var input = "1. 打开工程\n2. 调用 GenerateTestPlan\n3. 复查结果";
        var output = provider.ScrubDisabledToolInstructions(input, enabled);

        output.Split('\n').Length.Should().Be(input.Split('\n').Length,
            "删行会让 SOP 变成 1 → 3，模型要么自己编第 2 步、要么把流程理解成两步");
        output.Should().Contain("1. 打开工程").And.Contain("3. 复查结果");
    }

    [Fact]
    public void P1_ReplacementIsCaseInsensitive()
    {
        var provider = NewProvider([]);

        var output = provider.ScrubDisabledToolInstructions(
            "调用 runselectedtestcases 跑一遍", []);

        output.Should().Contain(ToolGapPolicy.DisabledStepPlaceholder,
            "SOP 里大小写写法不统一，大小写敏感替换会漏");
        output.Should().NotContain("runselectedtestcases", "替换必须把原文一起吃掉");
    }

    [Fact]
    public void P1_MultipleDisabledToolsInOneLineAreAllReplaced()
    {
        var provider = NewProvider([]);

        var output = provider.ScrubDisabledToolInstructions(
            "先 ConnectHost 连主机，再 RunPerformanceTest 压测", []);

        output.Should().NotContain("ConnectHost").And.NotContain("RunPerformanceTest");
        output.Split(ToolGapPolicy.DisabledStepPlaceholder).Length.Should().Be(3,
            "一行里两个禁用工具 = 两次替换 ⇒ 分隔后 3 段");
    }

    [Fact]
    public void P1_HeadingLinesAreUntouched()
    {
        var provider = NewProvider([]);
        var line = "### 【环境上下文】GenerateTestPlan";   // 含工具名，但是章节标题

        var output = provider.ScrubDisabledToolInstructions(line, []);

        output.Should().Be(line, "标题是结构不是步骤，改成占位文本会把章节名打烂");
    }

    [Fact]
    public void P1_LineWithoutActionWordIsStillScrubbed()
    {
        // ★ P1 补刀：旧判据要行里有「调用/使用/执行」，于是「用 ConnectHost 连主机」
        //   （"用"≠"使用"）这类行整行漏过 —— 禁用工具照旧在提示词里被推荐。
        var provider = NewProvider([]);

        var output = provider.ScrubDisabledToolInstructions("ConnectHost 连接主机后再跑用例", []);

        output.Should().Contain(ToolGapPolicy.DisabledStepPlaceholder,
            "判据必须是「行里出现核心工具名」，不是「行里有某个动作词」");
        output.Should().NotContain("ConnectHost");
    }

    [Fact]
    public void P1_CriticalToolsIsSingleSource()
    {
        // 名单只许住在 ToolGapPolicy：两份硬编码且内容不同，正是 P1/P2 要消灭的东西
        var policy = RepoFile("src", "Agent", "Services", "ToolGapPolicy.cs");
        var provider = RepoFile("src", "Agent", "Providers", "PromptContextProvider.cs");
        var factory = RepoFile("src", "Agent", "Services", "AgentFactory.cs");

        policy.Should().Contain("public static readonly string[] CriticalTools =");
        foreach (var tool in new[] { "RunSelectedTestCases", "RunPerformanceTest", "GenerateTestPlan",
                                     "GenerateTestCases", "ConnectHost", "RegisterMcpServer", "StopAllTests" })
        {
            policy.Should().Contain($"\"{tool}\"", $"{tool} 是两份旧名单的并集成员，不能丢");
        }

        provider.Should().Contain("ToolGapPolicy.CriticalTools", "替换逻辑必须读这份名单");
        provider.Should().NotContain("new[] { \"GenerateTestPlan\"", "不许再内联一份名单");
        factory.Should().NotContain("new[] { \"GenerateTestPlan\"");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // P2 —— 死代码清理（回退检查）
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void P2_DeadCleanupMethodsAreGone()
    {
        var factory = RepoFile("src", "Agent", "Services", "AgentFactory.cs");

        factory.Should().NotContain("private string CleanupInstructions(",
            "P1 之后它已无调用点；留着只会让人以为提示词清洗在 AgentFactory 里");
        factory.Should().NotContain("private bool ContainsDisabledCoreTool(",
            "它内联的那份 4 工具名单与 P1 的 7 工具名单不一致");
    }

    [Fact]
    public void P2_NoDanglingCallsToRemovedHelpers()
    {
        var factory = RepoFile("src", "Agent", "Services", "AgentFactory.cs");

        // 只允许出现在注释里（P2 留了一段说明"这里曾经有什么、别加回来"）
        var codeLines = factory.Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .ToList();

        codeLines.Should().NotContain(l => l.Contains("CleanupInstructions(", StringComparison.Ordinal),
            "删了定义就必须删干净调用点，否则编译不过（或有人把它加回来）");
        codeLines.Should().NotContain(l => l.Contains("ContainsDisabledCoreTool(", StringComparison.Ordinal));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // P3 —— 提示词文件被外部改动后即时生效（mtime 重读）
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// 建一个只指向临时目录的 PromptService。ctor 会把 8 个提示词文件全部落地，
    /// 之后测试就能像用户用记事本改文件那样直接写盘。
    /// </summary>
    private static (PromptService Service, string Dir) NewPromptService()
    {
        var dir = Path.Combine(Path.GetTempPath(), "studio-prompt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var storage = new Mock<IStorageService>();
        storage.SetupGet(s => s.CurrentWorkspace).Returns(new WorkspaceModel { Name = "p3-test" });
        storage.Setup(s => s.GetFolder(It.IsAny<string?>(), It.IsAny<string?>(),
                                       It.IsAny<FolderCategory>())).Returns(dir);

        return (new PromptService(storage.Object), dir);
    }

    [Fact]
    public void P3_ExternalEditIsPickedUpWithoutRestart()
    {
        var (service, dir) = NewPromptService();
        try
        {
            var path = Path.Combine(dir, "prompt_role.txt");
            service.GetPrompt("role").Should().NotBeNullOrEmpty("ctor 已经把默认内容落地");

            // 模拟用户用记事本 / VSCode 改完保存
            File.WriteAllText(path, "改过的角色提示词", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));   // 防文件系统 mtime 粒度

            service.GetPrompt("role").Should().Be("改过的角色提示词",
                "外部改文件后必须重读——老实现只在「文件被删」时重读，改完不重启就没效果");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录，删不掉不影响结论 */ }
        }
    }

    [Fact]
    public void P3_UpdatePromptDoesNotCauseRedundantReload()
    {
        var (service, dir) = NewPromptService();
        try
        {
            service.UpdatePrompt("role", "走 API 写进去的内容");

            // 自己写完必须把指纹一起刷新：否则下一次 GetPrompt 会判"文件变了"再读一遍
            service.GetPrompt("role").Should().Be("走 API 写进去的内容");
            service.GetPrompt("role").Should().Be("走 API 写进去的内容", "连续两次读必须稳定");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void P3_DeletedFileIsRecreatedFromResource()
    {
        var (service, dir) = NewPromptService();
        try
        {
            var path = Path.Combine(dir, "prompt_role.txt");
            File.Delete(path);

            var content = service.GetPrompt("role");

            content.Should().NotBeNullOrEmpty("删文件要走资源重建（这条老逻辑不能丢）");
            File.Exists(path).Should().BeTrue("重建后必须落回磁盘，用户才能继续手改");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void P3_StampIsRecordedOnEveryWritePath()
    {
        var src = RepoFile("src", "Agent", "Services", "PromptService.cs");

        // 四条写/读路径：LoadOrCreatePrompt（读+落地）、ResetToDefault、UpdatePrompt、GetPrompt
        // 4 处调用（Split 后 5 段）：LoadOrCreatePrompt 读到内容、LoadOrCreatePrompt 落地默认、
        // ResetToDefault、UpdatePrompt
        src.Split("RecordFileStamp(type)").Length.Should().Be(5,
            "读一次 + 三条写入路径各记一次；漏一条就会出现「刚写完又被判成外部修改」的多余重读");
        src.Should().Contain("IsFileChangedOutside(");
        src.Should().Contain("LastWriteTimeUtc", "指纹只能靠 mtime + 长度，GetPrompt 是热路径不做内容哈希");
    }
}
