using Core.Services;
using FluentAssertions;
using System.IO;
using Xunit;

namespace StudioTest.SosTests;

/// <summary>
/// 工作区路径自愈。
///
/// <para>背景：WPF 的 SOS 工作区是持久化的绝对路径，默认 <c>D:\SosWorkDir</c>。
/// 换机器之后那条盘可能根本不存在，于是所有落盘操作都在建目录时抛
/// <c>DirectoryNotFoundException</c>，被 catch 吞掉后界面表现为「点了没反应」。
/// 这里钉住判据：盘不存在 ⇒ 判不可用 ⇒ 回退。</para>
/// </summary>
public class SosWorkDirResolverTests
{
    [Fact]
    public void 正常临时目录判为可用()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sos-wd-" + System.Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            SosWorkDirResolver.IsUsable(dir).Should().BeTrue();
            SosWorkDirResolver.Resolve(dir, out var note);
            note.Should().BeNull("配置可用时不该回退");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void 不存在的盘判为不可用()
    {
        // 挑一个本机肯定没有的盘符，避免和真实盘冲突
        var missing = FindMissingDrive();
        missing.Should().NotBeNull("测试机至少有一个未使用的盘符");

        SosWorkDirResolver.IsUsable(Path.Combine(missing!, "SosWorkDir")).Should().BeFalse();
    }

    [Fact]
    public void 盘不存在时回退并给出说明()
    {
        var missing = FindMissingDrive();
        missing.Should().NotBeNull();

        var resolved = SosWorkDirResolver.Resolve(Path.Combine(missing!, "SosWorkDir"), out var note);

        note.Should().NotBeNullOrEmpty();
        note.Should().Contain("磁盘不存在");
        Path.IsPathRooted(resolved).Should().BeTrue();
        Directory.Exists(resolved).Should().BeTrue("回退目录必须被建出来");
    }

    [Fact]
    public void 空配置也走回退()
    {
        var resolved = SosWorkDirResolver.Resolve("", out var note);
        note.Should().NotBeNullOrEmpty();
        resolved.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void 不可用原因要能说清是哪一条盘()
    {
        var missing = FindMissingDrive();
        missing.Should().NotBeNull();

        var msg = SosWorkDirResolver.DescribeProblem(Path.Combine(missing!, "x"));
        msg.Should().Contain(missing!.TrimEnd('\\'));
    }

    /// <summary>找一个当前不存在的盘符（Z→D 倒着找，尽量别撞到常见盘）</summary>
    private static string? FindMissingDrive()
    {
        for (char c = 'Z'; c >= 'D'; c--)
        {
            var root = $"{c}:\\";
            if (!Directory.Exists(root)) return root;
        }
        return null;
    }
}
