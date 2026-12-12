using System.IO;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 数据根布局（2026-11-30）：可变数据根与发行资产根必须是**两个不同的概念**。
///
/// <para>回归锁针对的都是「改了一处、另一处还指着旧位置」这类静默失效：</para>
/// <list type="bullet">
/// <item>默认数据根跑回 <c>&lt;exe&gt;\TestStudio</c> ⇒ 又埋进 bin，用户找不到、Rebuild 不保护。</item>
/// <item>发行资产根被一起搬走 ⇒ 默认模板/默认用例/技能库全部读空目录，一条日志都不报。</item>
/// <item>覆盖优先级写反 ⇒ <c>--data-root</c> 失效，部署脚本以为改了其实没改。</item>
/// </list>
///
/// <para>与 <see cref="DataRootConsistencyTests"/> / <see cref="DiagnosticsBundleTests"/> 同属
/// <c>AppDataRoot</c> collection：三者都会改静态 <see cref="DataRoot.Override"/> 或进程环境变量，
/// 并行跑会互相踩。</para>
/// </summary>
[Collection("AppDataRoot")]
public class DataRootLayoutTests
{
    private static string? SavedOverride;
    private static string? SavedEnv;

    private static void Snapshot()
    {
        SavedOverride = DataRoot.Override;
        SavedEnv = Environment.GetEnvironmentVariable(DataRoot.DataRootEnvVar);
    }

    private static void Restore()
    {
        DataRoot.Override = SavedOverride;
        Environment.SetEnvironmentVariable(DataRoot.DataRootEnvVar, SavedEnv);
    }

    [Fact]
    public void InstallRoot_IsProgramDirTestStudio_AndDoesNotMoveWithDataRoot()
    {
        Snapshot();
        try
        {
            var temp = Path.Combine(Path.GetTempPath(), "ts-install-" + Guid.NewGuid().ToString("N")[..8]);
            DataRoot.Override = temp;

            DataRoot.InstallRoot.Should().Be(
                Path.Combine(AppContext.BaseDirectory, "TestStudio"),
                "发行资产（DefaultSkills/DefaultTemplates/AGENTS.md）必须始终跟着 exe 走");
        }
        finally { Restore(); }
    }

    [Fact]
    public void Resolve_DefaultsToUserProfileTestStudio()
    {
        Snapshot();
        try
        {
            DataRoot.Override = null;
            Environment.SetEnvironmentVariable(DataRoot.DataRootEnvVar, null);

            if (DataRoot.IsPortable) return; // 便携模式（exe 旁有 portable.txt）：默认跟随程序目录，不适用本断言

            DataRoot.Resolve().Should().Be(Path.Combine(DataRoot.UserProfile, "TestStudio"));
        }
        finally { Restore(); }
    }

    [Fact]
    public void Resolve_OverrideWinsOverEnvironmentVariable()
    {
        Snapshot();
        try
        {
            var byOverride = Path.Combine(Path.GetTempPath(), "ts-override-" + Guid.NewGuid().ToString("N")[..8]);
            var byEnv = Path.Combine(Path.GetTempPath(), "ts-env-" + Guid.NewGuid().ToString("N")[..8]);

            DataRoot.Override = byOverride;
            Environment.SetEnvironmentVariable(DataRoot.DataRootEnvVar, byEnv);

            DataRoot.Resolve().Should().Be(Path.GetFullPath(byOverride),
                "--data-root 是显式意图，优先级必须高于环境变量");
        }
        finally { Restore(); }
    }

    [Fact]
    public void Resolve_UsesEnvironmentVariable_WhenNoOverride()
    {
        Snapshot();
        try
        {
            var byEnv = Path.Combine(Path.GetTempPath(), "ts-env-" + Guid.NewGuid().ToString("N")[..8]);
            DataRoot.Override = null;
            Environment.SetEnvironmentVariable(DataRoot.DataRootEnvVar, byEnv);

            DataRoot.Resolve().Should().Be(Path.GetFullPath(byEnv));
        }
        finally { Restore(); }
    }

    [Fact]
    public void Resolve_IgnoresMalformedOverride_InsteadOfThrowing()
    {
        Snapshot();
        try
        {
            DataRoot.Override = "C:\\bad|path\u0000";
            var act = () => DataRoot.Resolve();
            act.Should().NotThrow("启动早期抛异常等于产品打不开；非法路径应退回默认链");
        }
        finally { Restore(); }
    }

    [Fact]
    public void IsUnder_IsSeparatorAware_NotPlainSubstring()
    {
        Snapshot();
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "ts-under-" + Guid.NewGuid().ToString("N")[..8]);
            DataRoot.Override = root;

            DataRoot.IsUnder(Path.Combine(root, "logs", "a.log")).Should().BeTrue();
            DataRoot.IsUnder(root).Should().BeTrue();
            DataRoot.IsUnder(root + "evil").Should().BeFalse(
                "C:\\x\\TestStudio2 不在 C:\\x\\TestStudio 里面，纯 StartsWith 会误判");
        }
        finally { Restore(); }
    }

    /// <summary>
    /// ★★★ 播种源必须是发行根：数据根搬到用户目录后，若 <c>DefaultTemplatesRoot</c> 还挂在
    /// <c>AppDataRoot</c> 下，<c>SeedDefaultTemplates</c> 会去空目录找源 —— 返回 0、不报错，
    /// 现象只是"新机器打开任何项目模板都是空的"。
    /// </summary>
    [Fact]
    public void SeedRoots_PointAtInstallRoot_NotAtDataRoot()
    {
        Snapshot();
        var temp = Path.Combine(Path.GetTempPath(), "ts-seed-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            DataRoot.Override = temp;

            // 构造只做字段赋值 + 读配置，不碰事件聚合器
            var svc = new Tools.Services.StorageService(
                new Lazy<Core.Interfaces.IDocumentService>(() => null!), null!);

            svc.DefaultTemplatesRoot.Should().Be(Path.Combine(DataRoot.InstallRoot, "DefaultTemplates"));
            svc.DefaultCasesRoot.Should().Be(Path.Combine(DataRoot.InstallRoot, "DefaultCase"));
            svc.DefaultTemplatesRoot.Should().NotStartWith(Path.GetFullPath(temp),
                "种子资产不能跟可变数据根走");
        }
        finally
        {
            Restore();
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
        }
    }
}
