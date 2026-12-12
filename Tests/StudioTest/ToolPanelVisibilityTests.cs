// ─────────────────────────────────────────────────────────────────────────────
// ToolPanelVisibilityTests —— 「Agent 有工具、面板却没有勾选框」的看门人（2026-11-14 报障）
//
// 现象：WebSearch / ReadUrl 已能跑（端到端验证通过），但 AI 工具面板里找不到。
// 根因：面板不是从「Agent 的工具池」枚举的，而是**按类型反射**带 [Description] 的公开方法
//       （ChatPanelViewModel.ReflectTools），只反射了 typeof(BuiltinTools)。工具住在独立的
//       WebTools 类里 ⇒ Agent 注册到了、面板永远看不到。
//
// 这类"注册了但不可见"的坑会随工具拆分反复出现，所以钉成契约：
//   ① WebTools 的方法确实是被 AIFunctionFactory 注册的那种形状（public static + [Description]）；
//   ② 它确实在 GetBuiltinTools() 里（Agent 侧真有）；
//   ③ 面板确实反射了 WebTools 这个类型（UI 侧真有）；
//   ④ 聊天模式默认清单含这两个名字（新装即用）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Tools;
using ChatModule.ViewModels;
using Core.Enums;
using FluentAssertions;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using Xunit;

namespace StudioTest;

public class ToolPanelVisibilityTests
{
    private static string RepoRoot() => TestRepo.Root();

    [Fact]
    public void WebTools_ExposeReflectableToolMethods()
    {
        var methods = typeof(WebTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<DescriptionAttribute>() != null)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);

        // 反射面板 + AIFunctionFactory 的共同前提：public static + [Description]
        methods.Should().Contain(nameof(WebTools.WebSearch));
        methods.Should().Contain(nameof(WebTools.ReadUrl));
    }

    [Fact]
    public void WebTools_AreRegisteredInAgentToolPool()
    {
        var registered = AgentFactoryTools.GetBuiltinTools()
            .Select(t => t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        registered.Should().Contain(nameof(WebTools.WebSearch), "Agent 侧必须真的注册");
        registered.Should().Contain(nameof(WebTools.ReadUrl));
    }

    [Fact]
    public void ToolPanel_ReflectsWebToolsType()
    {
        // 只加进 GetBuiltinTools 是不够的：面板按类型反射，没列这个类型就永远没有勾选框
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        var source = File.ReadAllText(path);

        source.Should().Contain("ReflectTools(typeof(WebTools)",
            "AI 工具面板必须反射 WebTools，否则用户看不到联网搜索/读网页（2026-11-14 报障）");
        source.Should().Contain("registeredBuiltin.Contains", "面板列出的必须是真正注册过的工具");
    }

    [Fact]
    public void ChatModeDefaults_IncludeWebTools()
    {
        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Chat);
        defaults.Should().Contain(nameof(WebTools.WebSearch));
        defaults.Should().Contain(nameof(WebTools.ReadUrl));
    }

    // ── ★ 新增工具类的「三处」契约：GitHub 榜单（2026-11-14） ──────────────────

    [Fact]
    public void GitHubTools_AreRegisteredVisibleAndDefaultOn()
    {
        // ① 反射形状：面板与 AIFunctionFactory 的共同前提
        var methods = typeof(GitHubTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<DescriptionAttribute>() != null)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);
        methods.Should().Contain(nameof(GitHubTools.GitHubTopRepos));
        methods.Should().Contain(nameof(GitHubTools.GitHubNewHotRepos));
        methods.Should().Contain(nameof(GitHubTools.GitHubTrendingRepos));

        // ② Agent 侧真注册
        var registered = AgentFactoryTools.GetBuiltinTools()
            .Select(t => t.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        registered.Should().Contain(nameof(GitHubTools.GitHubTopRepos));
        registered.Should().Contain(nameof(GitHubTools.GitHubNewHotRepos));
        registered.Should().Contain(nameof(GitHubTools.GitHubTrendingRepos));

        // ③ 面板反射了这个类型（少这行 = 注册了但没有勾选框）
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        File.ReadAllText(path).Should().Contain("ReflectTools(typeof(GitHubTools)");

        // ④ 聊天模式默认勾选
        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Chat);
        defaults.Should().Contain(nameof(GitHubTools.GitHubTopRepos));
        defaults.Should().Contain(nameof(GitHubTools.GitHubNewHotRepos));
        defaults.Should().Contain(nameof(GitHubTools.GitHubTrendingRepos));
    }
}
