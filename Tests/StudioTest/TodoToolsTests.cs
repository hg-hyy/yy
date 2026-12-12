using System.IO;
using System.Reflection;
using Agent.Tools;
using ChatModule.ViewModels;
using Core.Enums;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 待办工具的看门人（2026-11-14，借鉴 DeepSeek Harness 的 todo 子系统）。
///
/// 这个工具最容易错在三处，本测试逐条钉死：
///   ① **整表覆盖**语义——第二次提交只带一条，旧条目必须消失（不是追加）；
///   ② 非法 status / 坏 JSON **不得写盘**（否则一次手误就把进度表冲掉）；
///   ③ 会话隔离——A 会话的待办不能出现在 B 会话里。
/// </summary>
public class TodoToolsTests : IDisposable
{
    private readonly string _root;

    public TodoToolsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-todo-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private TodoTools Tools(string session = "s1")
    {
        var store = new AgentTodoStore(_root);
        return new TodoTools(store, () => session);
    }

    [Fact]
    public void EmptyStore_RendersNoTodo()
    {
        Tools().TodoRead().Should().Contain("当前没有待办");
    }

    [Fact]
    public void Write_RendersCountsAndMarks()
    {
        var output = Tools().TodoWrite(
            """[{"content":"读需求","status":"completed"},{"content":"生成用例","status":"in_progress"},{"content":"跑冒烟","status":"pending"}]""");

        output.Should().Contain("待办 3 项：1 进行中 / 1 待办 / 1 完成");
        output.Should().Contain("[x] 读需求");
        output.Should().Contain("[~] 生成用例");
        output.Should().Contain("[ ] 跑冒烟");
    }

    [Fact]
    public void Write_IsFullReplace_NotAppend()
    {
        var tools = Tools();
        tools.TodoWrite("""[{"content":"A","status":"pending"},{"content":"B","status":"pending"}]""");
        // 前置事实：确实有 2 条（否则「覆盖成功」可能是空过）
        tools.TodoRead().Should().Contain("待办 2 项");

        // 只提交 B 的完成态：A 必须消失，否则就是「追加」语义
        tools.TodoWrite("""[{"content":"B","status":"completed"}]""");

        var after = tools.TodoRead();
        after.Should().Contain("待办 1 项");
        after.Should().NotContain("A", "整表覆盖：未重新提交的条目必须消失");
        after.Should().Contain("[x] B");
    }

    [Fact]
    public void InvalidStatus_RejectedWithoutTouchingStore()
    {
        var tools = Tools();
        tools.TodoWrite("""[{"content":"A","status":"pending"},{"content":"B","status":"in_progress"}]""");

        var output = tools.TodoWrite("""[{"content":"A","status":"done"},{"content":"C","status":"pending"}]""");

        output.Should().Contain("✗ 未写入");
        output.Should().Contain("status", "错误信息要指出哪一条不合法，否则模型会原样重试");

        var after = tools.TodoRead();
        after.Should().Contain("待办 2 项", "非法输入不得改动已有表");
        after.Should().Contain("A").And.Contain("B");
        after.Should().NotContain("C");
    }

    [Fact]
    public void BadJson_RejectedWithoutTouchingStore()
    {
        var tools = Tools();
        tools.TodoWrite("""[{"content":"A","status":"pending"}]""");

        var output = tools.TodoWrite("这不是 JSON");
        output.Should().Contain("✗ 未写入");
        output.Should().Contain("JSON");

        tools.TodoRead().Should().Contain("A");
    }

    [Fact]
    public void BlankContent_Dropped_AndEmptyListClears()
    {
        var tools = Tools();
        tools.TodoWrite("""[{"content":"  ","status":"pending"},{"content":"真任务","status":"pending"}]""");
        tools.TodoRead().Should().Contain("待办 1 项");

        tools.TodoWrite("[]").Should().Contain("已清空");
        tools.TodoRead().Should().Contain("当前没有待办");
    }

    [Fact]
    public void TooManyItems_ClampedToFifty()
    {
        var items = Enumerable.Range(1, 120)
            .Select(i => $$"""{"content":"步骤{{i}}","status":"pending"}""");
        var json = "[" + string.Join(",", items) + "]";

        Tools().TodoWrite(json).Should().Contain($"待办 {AgentTodoStore.MaxItems} 项");
    }

    [Fact]
    public void Sessions_AreIsolated()
    {
        Tools("s1").TodoWrite("""[{"content":"甲会话的任务","status":"pending"}]""");

        Tools("s2").TodoRead().Should().Contain("当前没有待办");
        Tools("s1").TodoRead().Should().Contain("甲会话的任务");
    }

    [Fact]
    public void TodoTools_AreReflectableAndDefaultEnabled()
    {
        // ① 面板靠「类型反射 + [Description]」枚举工具，方法必须是 public 且带描述
        var methods = typeof(TodoTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.DeclaringType == typeof(TodoTools))
            .Where(m => m.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Length > 0)
            .Select(m => m.Name)
            .ToList();

        methods.Should().Contain(nameof(TodoTools.TodoRead));
        methods.Should().Contain(nameof(TodoTools.TodoWrite));

        // ② 聊天模式默认勾选（否则用户要先手动去面板里找）
        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Chat);
        defaults.Should().Contain(nameof(TodoTools.TodoRead));
        defaults.Should().Contain(nameof(TodoTools.TodoWrite));
    }

    [Fact]
    public void PersistsAcrossStoreInstances()
    {
        Tools().TodoWrite("""[{"content":"重启后要还在","status":"in_progress"}]""");

        // 新实例、新 Tools（模拟进程重启）
        var reloaded = new TodoTools(new AgentTodoStore(_root), () => "s1");
        reloaded.TodoRead().Should().Contain("重启后要还在");
    }
}
