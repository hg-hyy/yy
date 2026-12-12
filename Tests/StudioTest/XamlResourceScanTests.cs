// ─────────────────────────────────────────────────────────────────────────────
// XamlResourceScanTests —— 生成面板 XAML 的资源引用体检
//
// 铁律 3：StaticResource 解析失败**只在控件首次加载时**抛异常，编译期完全静默。
// 生成面板是 Prism 对话框，只有点开"生成"才会加载 —— 写错一个键就要人工点一遍才发现。
// 这里把 XAML 里引用的键与「文件内自定义 + Shared 资源字典」对齐，零成本拦住这类错误。
// ─────────────────────────────────────────────────────────────────────────────

using FluentAssertions;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace StudioTest;

public class XamlResourceScanTests
{
    // ★ D2：仓库根定位统一走 TestRepo（支持环境变量/多目录兜底），产物在仓库外也能跑
    private static string RepoRoot() => TestRepo.Root();

    [Theory]
    [InlineData("src/TestModule/Views/GenerationPanel.xaml")]
    [InlineData("src/TestStudio/Views/BackgroundTaskButton.xaml")]
    public void StaticResourceKeys_AreResolvable(string relativePath)
    {
        var path = Path.Combine(RepoRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(path).Should().BeTrue($"{relativePath} 必须存在");

        var xaml = File.ReadAllText(path);

        var used = Regex.Matches(xaml, @"\{StaticResource\s+([A-Za-z0-9_.]+)\s*\}")
                        .Select(m => m.Groups[1].Value)
                        .Distinct()
                        .ToList();

        used.Should().NotBeEmpty();

        var localKeys = Regex.Matches(xaml, @"x:Key=""([^""]+)""")
                             .Select(m => m.Groups[1].Value)
                             .ToHashSet();

        var sharedKeys = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Shared", "Resources"), "*.xaml")
                                  .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"x:Key=""([^""]+)"""))
                                  .Select(m => m.Groups[1].Value)
                                  .ToHashSet();

        // App.xaml 里也直接定义过少量样式（如 SearchBox），一并纳入
        var appXaml = Path.Combine(RepoRoot(), "src", "TestStudio", "App.xaml");
        if (File.Exists(appXaml))
        {
            foreach (var m in Regex.Matches(File.ReadAllText(appXaml), @"x:Key=""([^""]+)""").Cast<Match>())
                sharedKeys.Add(m.Groups[1].Value);
        }

        var missing = used.Where(k => !localKeys.Contains(k) && !sharedKeys.Contains(k)).ToList();

        missing.Should().BeEmpty(
            $"{relativePath} 引用了未定义的 StaticResource，控件加载时会抛异常: {string.Join(", ", missing)}");
    }
}
