using FluentAssertions;
using System;
using System.IO;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 终端工作目录选择：有仓库时落在仓库根目录（可直接执行 git 命令），
/// 否则退回产品脚本目录/应用目录。
/// </summary>
public class TerminalWorkingDirectoryTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly string _productFolder;

    public TerminalWorkingDirectoryTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), "term-repo-" + Guid.NewGuid().ToString("n"));
        _productFolder = Path.Combine(Path.GetTempPath(), "term-product-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_repoRoot);
        Directory.CreateDirectory(_productFolder);
    }

    [Fact]
    public void Resolve_PrefersRepositoryRoot()
    {
        TerminalWorkingDirectory.Resolve(_repoRoot, _productFolder)
            .Should().Be(_repoRoot, "有仓库时终端应落在仓库根目录，才能直接执行 git 命令");
    }

    [Fact]
    public void Resolve_FallsBackToProductFolder_WhenNoRepository()
    {
        TerminalWorkingDirectory.Resolve(null, _productFolder).Should().Be(_productFolder);
        TerminalWorkingDirectory.Resolve("  ", _productFolder).Should().Be(_productFolder);
    }

    [Fact]
    public void Resolve_IgnoresRepositoryPathThatNoLongerExists()
    {
        var missing = Path.Combine(_repoRoot, "gone");

        TerminalWorkingDirectory.Resolve(missing, _productFolder)
            .Should().Be(_productFolder, "仓库目录已被删除时应退回产品目录");
    }

    [Fact]
    public void Resolve_FallsBackToApplicationDirectory()
    {
        TerminalWorkingDirectory.Resolve(null, null)
            .Should().Be(AppDomain.CurrentDomain.BaseDirectory);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _repoRoot, _productFolder })
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (Exception)
            {
            }
        }
    }
}
