using Agent.Tools;
using FluentAssertions;
using Shared.Helpers;
using Core.Helpers;
using Xunit;

namespace StudioTest;

/// <summary>
/// 运行日志的读取链（2026-11-17 补）.
///
/// <para>背景：用户报障后模型只能说"我看不到日志"，或者去 run_shell 里翻 bin 目录。
/// 真正的原因是三条路都断着：
/// ① 根级 <c>logs/TestStudio.log</c> —— read_file 的日志兜底只认"子目录 + 文件名"，
///    裸文件名时 category 为空 ⇒ 直接回"无法解析目录分类"；
/// ② <c>logs/sessions/*.messages.jsonl</c> —— 扩展名白名单里没有 <c>.jsonl</c>；
/// ③ 没有任何"有哪些日志"的入口 —— 模型只能猜文件名和日期。</para>
/// </summary>
public class RuntimeLogTests : IDisposable
{
    private readonly string _root = AppLogFiles.LogsDirectory;
    private readonly string _dirName = "__test_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _rootFile = "__test_" + Guid.NewGuid().ToString("N")[..8] + ".log";

    public RuntimeLogTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, _dirName));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.Combine(_root, _dirName), recursive: true);
            File.Delete(Path.Combine(_root, _rootFile));
        }
        catch { /* 清理失败不影响断言 */ }
    }

    private string WriteLines(string relativePath, int count, int padPerLine = 0)
    {
        var lines = Enumerable.Range(1, count)
            .Select(i => $"line-{i:D4}" + new string('x', padPerLine))
            .ToList();
        var full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllLines(full, lines);
        return full;
    }

    [Fact]
    public async Task RootLevelLog_IsReadable_ByBareFileName()
    {
        WriteLines(_rootFile, 5);

        var text = await BuiltinTools.ReadFile(_rootFile, "logs");

        text.Should().Contain("line-0005", "根级主日志此前读不到（category 为空 ⇒ 无法解析目录分类）");
        text.Should().NotContain("错误");
    }

    [Fact]
    public async Task Tail_ReturnsLastLines_NotFirst()
    {
        WriteLines($"{_dirName}/probe.log", 200);

        var text = await BuiltinTools.ReadFile($"{_dirName}/probe.log", "logs", tail: 3);

        text.Should().Contain("line-0200");
        text.Should().Contain("line-0198");
        text.Should().NotContain("line-0001", "日志要看最新，不是开头");
        text.Should().Contain("末尾 3 行 / 共 200 行");
    }

    [Fact]
    public async Task Jsonl_IsAllowed_AndTailable()
    {
        WriteLines($"{_dirName}/s.messages.jsonl", 40);

        var text = await BuiltinTools.ReadFile($"{_dirName}/s.messages.jsonl", "logs", tail: 2);

        text.Should().Contain("line-0040");
        text.Should().NotContain("仅支持", "会话日志是 .jsonl，此前被扩展名白名单挡掉");
    }

    [Fact]
    public async Task Tail_KeepsNewest_WhenContentExceedsBudget()
    {
        // 100 行 × 200 字符 > 8000 字符上限：必须保留**最新**的那段
        WriteLines($"{_dirName}/big.log", 100, padPerLine: 200);

        var text = await BuiltinTools.ReadFile($"{_dirName}/big.log", "logs", tail: 100);

        text.Should().Contain("line-0100");
        text.Length.Should().BeLessThan(9000, "超上限时仍要剪，只是剪前面");
        text.Should().Contain("已保留最新的一段");
    }

    [Fact]
    public async Task PathTraversal_IsRejected_WithDiscoverableHint()
    {
        var text = await BuiltinTools.ReadFile($"../{_rootFile}", "logs");

        text.Should().Contain("list_logs", "越界时报错要指路，否则模型会换着花样重试");
    }

    [Fact]
    public void ListLogs_ListsRootAndSubdirectories()
    {
        WriteLines(_rootFile, 3);
        WriteLines($"{_dirName}/a.log", 3);

        var text = BuiltinTools.ListLogs();

        text.Should().Contain("运行日志根目录");
        text.Should().Contain(_rootFile);
        text.Should().Contain($"{_dirName}/a.log");
        text.Should().Contain("read_file(category=\"logs\"", "要顺带告诉它怎么读");
    }

    [Fact]
    public void ListLogs_UnknownSubdir_SaysSo()
    {
        BuiltinTools.ListLogs("no_such_subdir").Should().Contain("没有名为");
    }

    [Fact]
    public void ListLogs_FiltersBySubdir()
    {
        WriteLines($"{_dirName}/a.log", 3);

        BuiltinTools.ListLogs(_dirName).Should().Contain($"{_dirName}/a.log");
    }
}
