using System.IO;
using Core.Services;
using FluentAssertions;
using Shared.Helpers;
using Core.Helpers;
using Xunit;

namespace StudioTest;

/// <summary>
/// 数据根一致性（2026-11-29，P1-13）：日志目录必须跟随 <c>--data-root</c>，
/// 不能固定写程序目录——否则备份不完整、审计割裂。
///
/// <para>与 <c>DiagnosticsBundleTests</c> 同属一个 collection：两者都会改静态
/// <see cref="DataRoot.Override"/>，并行跑会互相踩。</para>
/// </summary>
[Collection("AppDataRoot")]
public class DataRootConsistencyTests
{
    [Fact]
    public void LogsDirectory_FollowsDataRootOverride()
    {
        var original = DataRoot.Override;
        var temp = Path.Combine(Path.GetTempPath(), "ts-dataroot-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            DataRoot.Override = temp;

            AppLogFiles.LogsDirectory.Should().StartWith(
                Path.GetFullPath(temp), "日志目录必须跟随 --data-root，与 quota.db 等同根");
        }
        finally
        {
            DataRoot.Override = original;
        }
    }

    [Fact]
    public void LogsDirectory_DefaultsUnderUserProfile_WhenNoOverride()
    {
        var original = DataRoot.Override;
        var originalEnv = Environment.GetEnvironmentVariable(DataRoot.DataRootEnvVar);
        try
        {
            DataRoot.Override = null;
            Environment.SetEnvironmentVariable(DataRoot.DataRootEnvVar, null);

            // 便携宿主（exe 旁有 portable.txt）下默认仍跟随程序目录，不适用本断言
            if (DataRoot.IsPortable) return;

            var expected = Path.Combine(DataRoot.UserProfile, "TestStudio", "logs");
            AppLogFiles.LogsDirectory.Should().Be(expected,
                "★ 2026-11-30：默认数据根已从 <exe>\\TestStudio 搬到 %USERPROFILE%\\TestStudio，"
                + "日志是用户排障第一入口，必须跟着走");
        }
        finally
        {
            DataRoot.Override = original;
            Environment.SetEnvironmentVariable(DataRoot.DataRootEnvVar, originalEnv);
        }
    }
}
