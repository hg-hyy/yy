using System.IO;
using System.Text.Json;
using Core.Interfaces;
using Core.Services;
using FluentAssertions;
using Prism.Events;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 数据根搬迁审计 D1 的集成用例：<c>config.json</c> 里的 <c>ProductPath</c> 是绝对路径，
/// 迁移只复制文件、不改内容 ⇒ 搬到 <c>%USERPROFILE%\TestStudio</c> 之后仍指向旧 bin。
/// 旧目录还在时产品会继续读写旧份（用户看到的和实际用的不是同一份），旧目录一被清理就全丢。
///
/// <para>判据（<c>StorageService.TryRebaseUnderWorkspaces</c>）：已在当前根下不动；
/// 只按 <c>\Workspaces\</c> 之后的相对结构重拼；重拼后目录必须存在。</para>
/// </summary>
[Collection("AppDataRoot")]
public class DataRootProductPathRebaseTests
{
    [Fact]
    public void LoadAppConfig_RebasesStaleProductPath_AndPersistsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "ts-rebase-" + Guid.NewGuid().ToString("N")[..8]);
        var versionDir = Path.Combine(root, "Workspaces", "ws1", "产品A", "V1.0");
        Directory.CreateDirectory(versionDir);

        // 迁移后的典型现场：配置里的路径还指着旧安装目录
        const string stale = @"C:\Old\Install\TestStudio\Workspaces\ws1\产品A\V1.0";
        var payload = new
        {
            workspaces = new Dictionary<string, object>
            {
                ["ws1"] = new
                {
                    name = "ws1",
                    productModels = new Dictionary<string, object>
                    {
                        ["产品A"] = new
                        {
                            productName = "产品A",
                            productPath = stale,
                            productVersions = Array.Empty<object>(),
                        },
                    },
                },
            },
        };
        File.WriteAllText(Path.Combine(root, "config.json"), JsonSerializer.Serialize(payload));

        var previous = DataRoot.Override;
        try
        {
            DataRoot.Override = root;
            var storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());

            var product = storage.ConfigModel.Workspaces["ws1"].ProductModels["产品A"];
            product.ProductPath.Should().Be(Path.GetFullPath(versionDir),
                "旧绝对路径必须跟着数据根走，否则产品继续读写旧 bin 里那份");

            var text = File.ReadAllText(Path.Combine(root, "config.json"));
            text.Should().Contain(root.Replace(@"\", @"\\"),
                "重定位结果要写回配置，否则每次启动都重算一遍");
            text.Should().NotContain(@"Old\\Install",
                "旧路径不能留在配置里");
        }
        finally
        {
            DataRoot.Override = previous;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LoadAppConfig_KeepsPath_WhenTargetLayoutIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "ts-rebase-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        // 数据没迁过来（新根下没有这份目录）⇒ 不能把用户指向空目录
        const string stale = @"C:\Old\Install\TestStudio\Workspaces\ws9\产品B\V2.0";
        var payload = new
        {
            workspaces = new Dictionary<string, object>
            {
                ["ws9"] = new
                {
                    name = "ws9",
                    productModels = new Dictionary<string, object>
                    {
                        ["产品B"] = new
                        {
                            productName = "产品B",
                            productPath = stale,
                            productVersions = Array.Empty<object>(),
                        },
                    },
                },
            },
        };
        File.WriteAllText(Path.Combine(root, "config.json"), JsonSerializer.Serialize(payload));

        var previous = DataRoot.Override;
        try
        {
            DataRoot.Override = root;
            var storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());

            storage.ConfigModel.Workspaces["ws9"].ProductModels["产品B"].ProductPath
                .Should().Be(stale, "新根下没有同结构目录时保持原值，不猜路径");
        }
        finally
        {
            DataRoot.Override = previous;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
