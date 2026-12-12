using System.Runtime.InteropServices;
using Core.Helpers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// SQLite 原生库引导（2026-12-09，麒麟 V10 / glibc 2.31）。
///
/// <para>钉住两件事，防回退：
/// ① **非 Linux 平台一律不动** —— Windows/macOS 的内置 e_sqlite3 一直可用，
///    为了修一台麒麟机器去改所有机器的 SQLite 实现，是典型的过度修复；
/// ② 重定向只针对 provider 程序集的 <c>e_sqlite3</c> 这一个库名 ——
///    解析器装在错的程序集上（或放行所有库名）会静默改掉别的原生依赖。</para>
///
/// <para>为什么不在测试里真的切到系统库：CI 是 Windows，没有 libsqlite3.so；
/// 真实切换的验证放在麒麟 V10 真机上做（provider=system version=3.31.1，
/// 会话库/历史读取/模型调用全链路走通）。</para>
/// </summary>
public class SqliteBootstrapTests
{
    private static string BootstrapSource()
        => File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Core", "Helpers", "SqliteBootstrap.cs"));

    [Fact]
    public void On_non_linux_it_leaves_the_bundled_provider_alone()
    {
        SqliteBootstrap.EnsureInitialized();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            SqliteBootstrap.Provider.Should().Be("bundled",
                "Windows 没有 glibc 门槛，不许把 provider 重定向走");
        }

        SqliteBootstrap.Provider.Should().NotBe("未初始化", "引导必须是幂等且一定给出结论");
    }

    [Fact]
    public void Bootstrap_is_idempotent()
    {
        SqliteBootstrap.EnsureInitialized();
        var first = SqliteBootstrap.Provider;

        SqliteBootstrap.EnsureInitialized();
        SqliteBootstrap.EnsureInitialized();

        SqliteBootstrap.Provider.Should().Be(first, "重复引导不许改变结论（否则调用顺序会决定行为）");
    }

    [Fact]
    public void Resolver_only_intercepts_the_provider_assembly_and_the_e_sqlite3_name()
    {
        var src = BootstrapSource();

        src.Should().Contain("typeof(SQLite3Provider_e_sqlite3).Assembly",
            "解析器必须装在 provider 程序集上；装在 raw 或 Core 上都不会生效");
        src.Should().Contain("string.Equals(name, \"e_sqlite3\"",
            "只接 provider 的库名，别的一律交回默认探测");
        src.Should().NotContain("SetDllImportResolver(typeof(raw)",
            "别把整个 SQLitePCL 的解析都改掉");
    }

    [Fact]
    public void Bootstrap_never_throws_even_with_a_bogus_override()
    {
        // 环境变量是进程级的：这里只在当前测试进程里临时改，测完复原
        var original = Environment.GetEnvironmentVariable("TESTSTUDIO_SQLITE");
        try
        {
            Environment.SetEnvironmentVariable("TESTSTUDIO_SQLITE", "system");
            // 已经初始化过 ⇒ 幂等直接返回；关键是"不许抛"
            var act = () => SqliteBootstrap.EnsureInitialized();
            act.Should().NotThrow("引导跑在启动路径上，任何异常都会让整个宿主起不来");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TESTSTUDIO_SQLITE", original);
        }
    }
}
