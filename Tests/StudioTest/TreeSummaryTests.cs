// ─────────────────────────────────────────────────────────────────────────────
// TreeSummaryTests —— 「只回统计」的盘点工具（2026-11-15）
//
// 它存在的唯一理由是把"316 个文件名搬进上下文"换成"几行统计"。
// 所以测试的重点不是"能数对"，而是**三条边界**：
//   ① 输出必须与数据量脱钩（再多目录也不能胀成几 KB 以上）；
//   ② 口径必须写清"直属、不含子目录"（含糊就会父子相加，数字翻倍还理直气壮）；
//   ③ 跳过名单要生效（.git/bin/node_modules 计进去，数字就失真了）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class TreeSummaryTests
{
    private sealed class Tree : IDisposable
    {
        public string Root { get; }

        public Tree()
        {
            Root = Path.Combine(Path.GetTempPath(), "ts-tree", Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Root);
        }

        public Tree File(string rel, int bytes = 10)
        {
            var full = Path.Combine(Root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            System.IO.File.WriteAllBytes(full, new byte[bytes]);
            return this;
        }

        public Tree Dir(string rel)
        {
            Directory.CreateDirectory(Path.Combine(Root, rel));
            return this;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, true); } catch { }
        }
    }

    [Fact]
    public void SumsFilesAndBytes_AndListsDirectories()
    {
        using var t = new Tree();
        t.File("a.txt", 100).File("b.json", 200)
         .File("子目录/c.txt", 300);

        var text = TreeSummary.Summarize(t.Root, depth: 3, top: 20);

        text.Should().Contain("3 个文件");
        text.Should().Contain("子目录");
        text.Should().Contain("(根)");   // 根自己的直属文件（2 个）也要列出来
    }

    [Fact]
    public void StatesTheDirectOnlyRule()
    {
        using var t = new Tree();
        t.File("x/a.txt");

        var text = TreeSummary.Summarize(t.Root);

        text.Should().Contain("直属", "口径不写清，模型会把父子目录相加");
        text.Should().Contain("不含子目录");
    }

    [Fact]
    public void SkipsBuildAndVcsDirectories()
    {
        using var t = new Tree();
        t.File("keep.txt", 10)
         .File(".git/config", 10)
         .File("bin/Debug/a.dll", 10)
         .File("obj/x.o", 10)
         .File("node_modules/pkg/index.js", 10);

        var text = TreeSummary.Summarize(t.Root, depth: 4);

        text.Should().Contain("1 个文件", "只有 keep.txt 该被计入");
        // 跳过名单必须**披露**（出现名字是对的），但不能被计入数量
        text.Should().Contain("已跳过").And.Contain("node_modules");
    }

    [Fact]
    public void DepthLimitsDescent()
    {
        using var t = new Tree();
        t.File("L1/L2/L3/deep.txt", 10);

        TreeSummary.Summarize(t.Root, depth: 1).Should().Contain("0 个文件", "depth=1 不该下钻到 L2");
        TreeSummary.Summarize(t.Root, depth: 3).Should().Contain("1 个文件");
    }

    [Fact]
    public void TopLimit_SaysHowManyWereOmitted()
    {
        using var t = new Tree();
        for (var i = 0; i < 8; i++) t.File($"d{i}/f.txt", 10);

        var text = TreeSummary.Summarize(t.Root, depth: 2, top: 3);

        text.Should().Contain("列前 3");
        text.Should().Contain("还有", "被省略的目录要给个交代，不能静默消失");
    }

    [Fact]
    public void AggregatesByExtension()
    {
        using var t = new Tree();
        t.File("a.json", 100).File("b.json", 100).File("c.md", 50);

        var text = TreeSummary.Summarize(t.Root);

        text.Should().Contain(".json 2 个");
        text.Should().Contain(".md 1 个");
    }

    [Fact]
    public void MissingDirectory_ReturnsError_NotException()
    {
        TreeSummary.Summarize(Path.Combine(Path.GetTempPath(), "ts-tree", "不存在的目录_" + Guid.NewGuid().ToString("N")))
            .Should().StartWith("错误：目录不存在");
    }

    [Fact]
    public void OutputStaysSmall_EvenWithManyDirectories()
    {
        using var t = new Tree();
        for (var i = 0; i < 120; i++) t.File($"dir{i:D3}/f{i}.txt", 10);

        var text = TreeSummary.Summarize(t.Root, depth: 2, top: 50);

        // 上限 50 行 + 头尾说明；这条是"与数据量脱钩"的可执行断言
        text.Length.Should().BeLessThan(6000, "输出一胀，就又变成需要剪枝的大文本了");
        text.Split('\n').Length.Should().BeLessThan(80);
    }

    [Fact]
    public void MissingDirectory_ErrorTellsWhereTheWorkspaceIs()
    {
        // 实测：模型会自己拼绝对路径（少猜一级 Workspaces/Test），白跑一轮。
        // 报错必须把正确起点给它，否则它会继续猜第二次。
        var text = TreeSummary.Summarize(
            Path.Combine(Path.GetTempPath(), "不存在_" + Guid.NewGuid().ToString("N")),
            workspaceRoot: "C:/ws/Test");

        text.Should().Contain("错误：目录不存在");
        text.Should().Contain("工作区根是 C:/ws/Test", "要把工作区根告诉它");
        text.Should().Contain("相对路径", "还要说明该怎么传");
    }
}
