using System;
using System.IO;
using System.Linq;
using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-12-10：对齐 Claude Code 的两处输入加速器。
/// <para><c>!</c> 直接跑 shell、<c>@</c> 补全文件路径。两者都是"用户打的字"，
/// 判据写错会静默改坏用户的输入（邮箱被拆、相对路径被当命令），所以这里测判据本身。</para>
/// </summary>
public class TuiBangAndAtTests
{
    /// <summary>读 AgentHost/Tui 下的源码（去注释，避免"注释里解释了不用某写法"被误判成用了）。</summary>
    private static string ReadTuiSource(string fileName)
    {
        var path = Path.Combine(TestRepo.Root(), "src", "AgentHost", "Tui", fileName);
        return string.Join('\n', File.ReadAllText(path)
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//"))
            .Select(line =>
            {
                var i = line.IndexOf("//", StringComparison.Ordinal);
                return i >= 0 && !line.Contains("://") ? line[..i] : line;
            }));
    }

    /// <summary>造一个临时目录，里面放几个文件/子目录，用于路径补全。</summary>
    private static string NewSandbox()
    {
        var root = Path.Combine(Path.GetTempPath(), "yy-at-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "Agent"));
        Directory.CreateDirectory(Path.Combine(root, "AgentHost"));
        File.WriteAllText(Path.Combine(root, "Agent.cs"), "x");
        File.WriteAllText(Path.Combine(root, "README.md"), "x");
        return root;
    }

    [Fact]
    public void At_completion_matches_files_and_directories_by_prefix()
    {
        var root = NewSandbox();
        var prev = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = root;

            var all = TuiLineEditor.EnumeratePathMatches("Ag");
            all.Should().Contain("Agent/", "目录要带斜杠，按 Tab 才能继续往里钻");
            all.Should().Contain("Agent.cs");
            all.Should().Contain("AgentHost/");
            all.Should().NotContain("README.md", "前缀不匹配的不该出现");

            // 空前缀 = 列当前目录（有上限，不能把整个仓库列出来）
            TuiLineEditor.EnumeratePathMatches("").Count.Should().BeGreaterThan(0);

            // 已输入目录部分：只在那个目录里找
            var nested = TuiLineEditor.EnumeratePathMatches("Agent/");
            nested.Should().OnlyContain(p => p.StartsWith("Agent/", StringComparison.Ordinal));
        }
        finally
        {
            Environment.CurrentDirectory = prev;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void At_completion_has_a_cap_so_big_directories_do_not_flood()
    {
        var root = NewSandbox();
        var prev = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = root;
            for (var i = 0; i < 80; i++)
                File.WriteAllText(Path.Combine(root, $"bulk-{i:00}.txt"), "x");

            var matches = TuiLineEditor.EnumeratePathMatches("bulk-", max: 50);
            matches.Count.Should().Be(50, "上限必须真的生效（仓库根动辄上千个文件）");
        }
        finally
        {
            Environment.CurrentDirectory = prev;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void At_mention_expands_only_real_paths()
    {
        var root = NewSandbox();
        var prev = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = root;

            // 真路径：去掉 @，并在末尾补一行说明
            var expanded = TuiRunner.ExpandAtMentions("看下 @README.md 这个文件");
            expanded.Should().StartWith("看下 README.md 这个文件");
            expanded.Should().Contain("ReadFile", "要告诉模型这是路径、需要时去读，别猜内容");

            // 不是路径：原样保留（邮箱、@某人、代码里的 attribute）
            TuiRunner.ExpandAtMentions("发到 a@b.com 就行").Should().Be("发到 a@b.com 就行");
            TuiRunner.ExpandAtMentions("@不存在的人 你好").Should().Be("@不存在的人 你好");

            // 没有 @ 时零改动（不要平白多一行尾注）
            TuiRunner.ExpandAtMentions("普通消息").Should().Be("普通消息");
        }
        finally
        {
            Environment.CurrentDirectory = prev;
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void Bang_prefix_runs_shell_locally_without_asking_the_model()
    {
        // 源码断言：! 必须走本地 shell（BuiltinTools.RunShellCommand），且不能进模型回合。
        var src = ReadTuiSource("TuiRunner.cs");

        src.Should().Contain("RunBangCommandAsync", "! 要有本地执行入口");
        src.Should().Contain("BuiltinTools.RunShellCommand", "! 要真的跑命令，不能只提示");
        src.Should().Contain("StartsWith(\"!!\", StringComparison.Ordinal)", "!! 要能转义（发以 ! 开头的普通文本）");
        src.Should().Contain("未加入对话", "要明确告诉用户结果不进对话（不花 token）");
    }

    [Fact]
    public void Prompt_shows_mode_marks_so_permissions_are_never_invisible()
    {
        // 2026-12-10：TUI 没有 Claude Code 那种固定 footer，提示符是唯一"永远看得见"的位置。
        // 自动放行 / 计划模式都会改变工具行为，藏起来等于让用户在不知情下放权。
        var src = ReadTuiSource("TuiRunner.cs");

        src.Should().Contain("BuildPrompt(broker, key)", "每轮都要按当前模式重算提示符");
        src.Should().Contain("AgentPlanMode.IsActiveFor", "提示符要反映计划模式");
        src.Should().Contain("broker.AutoApprove", "提示符要反映自动放行");
    }

    [Fact]
    public void Yy_api_command_prints_a_local_reference_without_calling_the_model()
    {
        // 2026-12-10：/yy-api 原来是**技能**（模型按需加载），用户在 TUI 里敲它得到
        // "未知命令"。查 API 这种问题不该花一轮 token，所以补成本地命令。
        var src = ReadTuiSource("TuiRunner.cs");

        src.Should().Contain("WriteApiReference", "/yy-api 要有本地实现");
        src.Should().Contain("\"/yy-api\" or \"/api\"", "两个写法都要认");
        // 同步调用（不 await）= 纯本地，没走模型
        src.Should().Contain("WriteApiReference(storage, tool, broker, mcp);", "要同步调用，说明不调模型");
        src.Should().Contain("本机速查", "要告诉用户这是本地结果，不是模型答的");

        // Tab 补全要能补到它
        File.ReadAllText(TestRepo.Root() + "/src/AgentHost/Tui/TuiLineEditor.cs")
            .Should().Contain("/yy-api", "Tab 补全要包含 /yy-api");
    }

    [Fact]
    public void Context_command_uses_the_same_budget_source_as_compaction()
    {
        // 口径必须同源：底栏/`/context` 显示的"距压缩"与 VectorChatHistoryProvider 的触发
        // 都来自 AiModelLimits，两处各算一套会出现"显示没满却突然压缩"。
        var src = ReadTuiSource("TuiRunner.cs");

        src.Should().Contain("ContextTriggerTokens", "触发点要集中算一处");
        src.Should().Contain("AiModelLimits.HistoryTokenBudget", "分母来自历史预算");
        src.Should().Contain("AiModelLimits.HistoryRotationTriggerPercent", "比例来自同一份配置");
        src.Should().Contain("ContextUsageEstimator.Build", "五类明细复用 Web 端同一个估算器");

        // 底栏不能拿 LastPromptTokens（含 system/tools）去除以历史触发点 —— 那是假警报
        src.Should().NotContain("promptTokens * 100.0 / contextTrigger",
            "LastPromptTokens 含 system+tools，与只算历史的触发点不同口径，不能相除");
    }
}
