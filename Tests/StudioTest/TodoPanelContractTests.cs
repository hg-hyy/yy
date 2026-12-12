using System.IO;
using System.Linq;
using System.Text;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 只读待办面板的看门人（2026-11-14，P0-1 缺口）。
///
/// 三条必须成立的性质：
///   ① 面板**只读**（没有 TextBox / CheckBox / Button）——待办唯一真源是 TodoWrite 提交的表；
///   ② 写入后能刷新（事件，不是轮询），切会话时跟着换；
///   ③ 文档明确「刻意无 id / 无优先级」，别让模型自己发明 id 做增量更新。
/// </summary>
public class TodoPanelContractTests : IDisposable
{
    private readonly string _root;

    public TodoPanelContractTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-todopanel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static string Raw(string relative)
        => File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);

    private static string CodeOnly(string source)
        => string.Join("\n", source.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", System.StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));

    private static string TodoPanelXaml()
    {
        var xaml = Raw("src/ChatModule/Views/ChatPanel.xaml");
        var start = xaml.IndexOf("只读待办面板（P0-1 缺口）", System.StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, "XAML 里必须有只读待办面板");
        var end = xaml.IndexOf("<!--  输入框  -->", start, System.StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        return xaml[start..end];
    }

    [Fact]
    public void Panel_IsReadOnly_NoEditableControls()
    {
        var panel = TodoPanelXaml();

        panel.Should().Contain("ItemsSource=\"{Binding TodoItems}\"");
        panel.Should().Contain("HasTodoItems");
        panel.Should().Contain("TextTrimming=\"CharacterEllipsis\"");
        panel.Should().NotContain("<TextBox", "面板只读：出现输入框就等于出现第二份可编辑事实");
        panel.Should().NotContain("<CheckBox");
        panel.Should().NotContain("<Button");
    }

    [Fact]
    public void Panel_HasNoTodo_IsCollapsed_NotTakingSpace()
    {
        var xaml = Raw("src/ChatModule/Views/ChatPanel.xaml");
        TodoPanelXaml().Should().Contain("Visibility=\"{Binding HasTodoItems",
            "没有待办时整块收起，不能常驻一条空面板占输入框高度");
        xaml.Should().Contain("只读待办面板：没有待办时完全不占高度");
    }

    [Fact]
    public void ViewModel_SubscribesTodoChanged_AndReloadsOnSessionSwitch()
    {
        var vm = CodeOnly(Raw("src/ChatModule/ViewModels/ChatPanelViewModel.cs"));

        vm.Should().Contain("ObservableCollection<TodoPanelItem> TodoItems");
        vm.Should().Contain("GetEvent<AgentTodoChangedEvent>()");
        vm.Should().Contain("RefreshTodoPanel()");
        vm.Should().Contain("_todoStore.Load(CurrentSessionId)");

        // 切会话必须重读，否则上一个会话的待办会挂在当前任务下面
        var setter = vm.IndexOf("public string CurrentSessionId", System.StringComparison.Ordinal);
        setter.Should().BeGreaterThan(-1);
        vm[setter..(setter + 400)].Should().Contain("RefreshTodoPanel()");
    }

    [Fact]
    public void TodoWrite_PublishesChange_AndFactoryWiresIt()
    {
        var tools = CodeOnly(Raw("src/Agent/Tools/TodoTools.cs"));
        tools.Should().Contain("NotifyChanged(sessionId)",
            "Save 与 Clear 两条写入路径都要通知，漏一条就是「清空后面板还挂着旧表」");
        tools.Should().Contain("Action<string?>? onChanged");

        var factory = CodeOnly(Raw("src/Agent/Services/AgentFactory.cs"));
        factory.Should().Contain("AgentTodoChangedEvent");
        factory.Should().Contain("new TodoTools(");
    }

    [Fact]
    public void ChatPrompt_DocumentsNoIdAndNoPriority()
    {
        var md = Raw("src/Agent/Resources/Prompts/chat.md");

        md.Should().Contain("整表覆盖");
        md.Should().Contain("没有 id");
        md.Should().Contain("没有优先级");
        md.Should().Contain("不要自己编 id");
        md.Should().Contain("不要加 priority");
    }

    [Fact]
    public void TodoWrite_FiresCallback_OnWriteAndClear()
    {
        var fired = new List<string?>();
        var tools = new TodoTools(new AgentTodoStore(_root), () => "s-todo",
            sid => fired.Add(sid));

        tools.TodoWrite("[{\"content\":\"生成登录用例\",\"status\":\"pending\"}]");
        fired.Should().ContainSingle().Which.Should().Be("s-todo");

        tools.TodoWrite("[]");
        fired.Should().HaveCount(2, "清空同样要让面板收起");
        new AgentTodoStore(_root).Load("s-todo").Should().BeEmpty();
    }

    [Fact]
    public void TodoPanelItem_StatusDrivesMarkAndColors_AlignedWithTodoStatus()
    {
        new TodoPanelItem { Content = "a", Status = TodoStatus.Pending }.Mark.Should().Be("[ ]");
        new TodoPanelItem { Content = "b", Status = TodoStatus.InProgress }.Mark.Should().Be("[~]");
        new TodoPanelItem { Content = "c", Status = TodoStatus.Completed }.Mark.Should().Be("[x]");

        new TodoPanelItem { Status = TodoStatus.Completed }.IsDone.Should().BeTrue();
        new TodoPanelItem { Status = TodoStatus.InProgress }.IsDoing.Should().BeTrue();
        new TodoPanelItem { Status = TodoStatus.Pending }.IsDone.Should().BeFalse();

        // 展示模型里的字符串必须与 Shared 的三态一致（Core 不能反向依赖 Shared，只能靠断言守）
        var model = Raw("src/Core/Models/TodoPanelItem.cs");
        model.Should().Contain("\"completed\"");
        model.Should().Contain("\"in_progress\"");
    }

    [Fact]
    public void TodoStore_IsSessionIsolated()
    {
        var store = new AgentTodoStore(_root);
        var toolsA = new TodoTools(store, () => "A");
        var toolsB = new TodoTools(store, () => "B");

        toolsA.TodoWrite("[{\"content\":\"A 的步骤\",\"status\":\"in_progress\"}]");
        toolsB.TodoWrite("[{\"content\":\"B 的步骤\",\"status\":\"completed\"}]");

        store.Load("A").Should().ContainSingle().Which.Content.Should().Be("A 的步骤");
        store.Load("B").Should().ContainSingle().Which.Content.Should().Be("B 的步骤",
            "切会话时面板必须换表，不能显示别人的进度");
    }
}
