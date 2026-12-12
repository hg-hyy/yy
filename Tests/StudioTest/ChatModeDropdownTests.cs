// ─────────────────────────────────────────────────────────────────────────────
// ChatModeDropdownTests —— 底部「工作模式」下拉的启动态保障（2026-11-14 报障）
//
// 现象：程序启动后下拉框空白，必须手动选一次才显示「聊天模式 / 测试模式 / 自控模式」。
// 根因：启动时 `ChatMode = 配置值`；配置值与字段默认值相同时 SetProperty 返回 false，
//       setter 里「同步 SelectedChatModeOption」的那段被整段跳过，下拉没有任何选中项。
// 这组测试钉三件事：
//   ① 初始化赋值后必须显式同步一次（否则一旦默认值 == 配置值，下拉必空）；
//   ② 默认模式确实是「聊天」；
//   ③ 下拉项顺序/名称与 ChatModeCatalog 一致（界面文字不能和枚举漂移）。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Models;
using ChatModule.ViewModels;
using FluentAssertions;
using System.IO;
using Xunit;

namespace StudioTest;

public class ChatModeDropdownTests
{
    private static string RepoRoot() => TestRepo.Root();

    [Fact]
    public void Init_ExplicitlySyncsDropdownSelection()
    {
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        File.Exists(path).Should().BeTrue($"ChatPanelViewModel 必须存在: {path}");
        var source = File.ReadAllText(path);

        const string anchor = "ChatMode = _storageService.ToolModel.ChatMode;";
        int at = source.IndexOf(anchor, StringComparison.Ordinal);
        at.Should().BeGreaterThan(0, "启动时必须从配置恢复工作模式");

        // 赋值后紧邻的几行内必须有显式同步（默认值 == 配置值时 setter 不会触发）
        var window = source.Substring(at, Math.Min(400, source.Length - at));
        window.Should().Contain("SyncSelectedChatModeOption()",
            "启动赋值后必须显式对齐下拉选中项，否则下拉空白（2026-11-14 报障）");

        // 同步方法本身要存在且会发通知
        source.Should().Contain("private void SyncSelectedChatModeOption()");
        source.Should().Contain("RaisePropertyChanged(nameof(SelectedChatModeOption))");
    }

    [Fact]
    public void DefaultMode_IsChat()
    {
        // 配置模型默认值：没有配置文件时启动即为聊天模式
        new ToolModel().ChatMode.Should().Be(ChatMode.Chat);

        // ViewModel 字段默认值也要一致（否则首次渲染与配置恢复之间会闪一下/空一次）
        var path = Path.Combine(RepoRoot(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs");
        var source = File.ReadAllText(path);
        source.Should().Contain("_chatMode = ChatMode.Chat");
    }

    [Fact]
    public void DropdownItems_MatchCatalogOrderAndNames()
    {
        ChatModeCatalog.All.Should().Equal(ChatMode.Chat, ChatMode.Test, ChatMode.Control);
        ChatModeCatalog.Name(ChatMode.Chat).Should().Be("聊天模式");
        ChatModeCatalog.Name(ChatMode.Test).Should().Be("测试模式");
        ChatModeCatalog.Name(ChatMode.Control).Should().Be("自控模式");

        // 下拉项由一个枚举映射而来，数量必须与目录一致（漏一项 = 某个模式永远选不到）
        var options = ChatModeCatalog.All.Select(ChatModeOption.From).ToList();
        options.Should().HaveCount(3);
        options.Select(o => o.Mode).Should().Equal(ChatModeCatalog.All);
    }
}
