using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话级工作区（2026-11-21）。
///
/// <para>背景：工作区决定产物落点（<c>Workspaces/&lt;工作区&gt;/…</c>），原来是进程级单例
/// （<c>ConfigModel.CurrentWorkspaceName</c>）。团队共赢一个宿主时，A 切工作区会让
/// B 的方案落到 A 的目录里 —— 而这类错误**不报错**，只是东西出现在别人目录里。</para>
///
/// <para>这里钉住 AsyncLocal 作用域的语义：默认空、嵌套可恢复、并发任务之间不互相污染。
/// 最后一条是"多人同时用"能成立的前提。</para>
/// </summary>
public class ScopedWorkspaceTests
{
    [Fact]
    public void 没有作用域时为空_调用方回落到全局配置()
    {
        ScopedWorkspace.Current.Should().BeNull();
    }

    [Fact]
    public void Use_之后生效_Dispose_之后恢复()
    {
        using (ScopedWorkspace.Use("高桥"))
        {
            ScopedWorkspace.Current.Should().Be("高桥");
        }

        ScopedWorkspace.Current.Should().BeNull();
    }

    [Fact]
    public void 嵌套时内层覆盖_退出内层回到外层()
    {
        using (ScopedWorkspace.Use("高桥"))
        {
            using (ScopedWorkspace.Use("现场验证"))
            {
                ScopedWorkspace.Current.Should().Be("现场验证");
            }

            ScopedWorkspace.Current.Should().Be("高桥");
        }
    }

    [Fact]
    public void 空白名视为不指定_不会把路径拼成空目录名()
    {
        using (ScopedWorkspace.Use("   "))
        {
            // 空字符串会拼出 "Workspaces\" 这种把产物直接丢到根上的路径，必须归一成 null
            ScopedWorkspace.Current.Should().BeNull();
        }
    }

    [Fact]
    public async Task 并发任务之间互不污染()
    {
        using (ScopedWorkspace.Use("高桥"))
        {
            var seenInside = string.Empty;
            var task = Task.Run(() =>
            {
                // AsyncLocal 随执行上下文复制进来：先看到外层的值
                var inherited = ScopedWorkspace.Current;
                using (ScopedWorkspace.Use("现场验证"))
                {
                    seenInside = ScopedWorkspace.Current ?? "";
                }

                return inherited;
            });

            var inherited = await task;

            inherited.Should().Be("高桥");
            seenInside.Should().Be("现场验证");

            // ★ 关键：子任务里的切换不能改到外层（否则"另一个人的请求"会改掉我的落点）
            ScopedWorkspace.Current.Should().Be("高桥");
        }
    }

    [Fact]
    public void 名称两侧空白会被裁掉()
    {
        using (ScopedWorkspace.Use("  高桥  "))
        {
            ScopedWorkspace.Current.Should().Be("高桥");
        }
    }
}
