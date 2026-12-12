using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 派发前后工作区比对（2026-12-11，借鉴 rstack agent-lead）。
///
/// <para><b>为什么值得测</b>：这是"只读子代理偷偷写了文件"的唯一事后铁证。
/// 判据错一条（把改名算成没变、把非 git 当"没变化"、HEAD 移动漏判）就会**静默漏报** ——
/// 而漏报的代价是用户某天发现文件被改了，却完全不知道是哪次派发动的。</para>
/// </summary>
public class WorkspaceProbeTests
{
    // ── Diff（纯逻辑） ────────────────────────────────────────

    private static WorkspaceSnapshot Snap(string head, params string[] status)
        => new(head, status);

    [Fact]
    public void Identical_snapshots_are_not_a_change()
    {
        var a = Snap("abc", " M file1.cs", "?? new.cs");
        var b = Snap("abc", " M file1.cs", "?? new.cs");

        WorkspaceProbe.Diff(a, b).Should().BeNull("没变化就别报警，否则每次派发都刷一条噪音");
    }

    [Fact]
    public void Added_modified_removed_are_classified()
    {
        var before = Snap("abc", " M a.cs", " M b.cs", "?? gone.cs");
        var after = Snap("abc", " M a.cs", "M  b.cs", "?? added.cs");

        var change = WorkspaceProbe.Diff(before, after);

        change.Should().NotBeNull();
        change!.Added.Should().ContainSingle().Which.Should().Be("added.cs", "只存路径，状态码单独存");
        change.Removed.Should().ContainSingle().Which.Should().Be("gone.cs");
        change.Modified.Should().ContainSingle().Which.Should().Be("b.cs",
            "同一个路径但状态码变了，算修改（未暂存 → 已暂存也是变化）");
        change.HeadChanged.Should().BeFalse();
    }

    [Fact]
    public void Head_move_counts_as_a_change_even_without_status_diff()
    {
        // 子代理自己 commit 了：status 可能干净，但 HEAD 移动了 —— 这是最容易被漏掉的一种
        var change = WorkspaceProbe.Diff(Snap("abc"), Snap("def"));

        change.Should().NotBeNull("提交了也是改动，必须报");
        change!.HeadChanged.Should().BeTrue();
        change.Describe().Should().Contain("HEAD");
    }

    [Fact]
    public void Non_git_snapshots_cannot_be_compared()
    {
        WorkspaceProbe.Diff(WorkspaceSnapshot.Empty, Snap("abc")).Should().BeNull();
        WorkspaceProbe.Diff(Snap("abc"), WorkspaceSnapshot.Empty).Should().BeNull();
    }

    [Fact]
    public void Describe_lists_counts_and_a_few_names()
    {
        var change = new WorkspaceChange(
            HeadChanged: false,
            Added: ["src/a.cs", "src/b.cs", "src/c.cs", "src/d.cs", "src/e.cs"],
            Modified: ["src/m.cs"],
            Removed: []);

        var text = change.Describe();

        text.Should().Contain("+5 新增");
        text.Should().Contain("~1 修改");
        text.Should().Contain("a.cs", "要给几个样本名，否则父 agent 不知道动了什么");
        text.Should().NotContain("e.cs", "样本数有上限，不能把 100 个文件名全塞进结果");
    }

    // ── Capture（真 git 仓库） ────────────────────────────────

    [Fact]
    public void Capture_reads_head_and_status_from_a_real_repo()
    {
        var repo = TempRepo.Create();
        try
        {
            var before = WorkspaceProbe.Capture(repo);

            before.IsGit.Should().BeTrue("临时仓库已 init + commit");
            before.Head.Should().NotBeNullOrWhiteSpace();

            var newFile = Path.Combine(repo, "new-file.txt");
            File.WriteAllText(newFile, "hi");
            // ★ git 的 racy-timestamp：文件与 index 同一秒内写入时，git status 会因
            //   mtime 相同而漏报新文件（全量并发下必现）。把时间往前挪，消除竞态。
            File.SetLastWriteTimeUtc(newFile, DateTime.UtcNow.AddSeconds(-2));

            var after = WorkspaceProbe.Capture(repo);
            var change = WorkspaceProbe.Diff(before, after);

            change.Should().NotBeNull();
            change!.Added.Should().Contain(l => l.Contains("new-file.txt"));
        }
        finally { TempRepo.Delete(repo); }
    }

    [Fact]
    public void Capture_returns_empty_for_non_git_or_missing_paths()
    {
        WorkspaceProbe.Capture(null).IsGit.Should().BeFalse();
        WorkspaceProbe.Capture("").IsGit.Should().BeFalse();
        WorkspaceProbe.Capture(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N")))
            .IsGit.Should().BeFalse();
    }

    [Fact]
    public void Capture_never_throws_on_a_plain_directory()
    {
        // 非 git 目录必须安静地返回"无法比对"，不能把派发搞崩
        var dir = Path.Combine(Path.GetTempPath(), "plain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WorkspaceProbe.Capture(dir).IsGit.Should().BeFalse();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ── 接入点 ────────────────────────────────────────────────

    [Fact]
    public void Only_sync_delegation_compares_the_workspace()
    {
        var src = File.ReadAllText(TestRepo.Root() + "/src/Agent/Tools/SubAgentTools.cs");

        src.Should().Contain("WorkspaceProbe.Capture", "派发前后要采集快照");
        src.Should().Contain("AppendWorkspaceChange", "有变化要附在结果里");
        src.Should().Contain("越界改动", "只读型子代理动了文件要单独措辞");
        src.Should().Contain("IsWriteCapable", "靠工具白名单判断「看起来只读」");
    }

    // ── 临时仓库 ──────────────────────────────────────────────

    private static class TempRepo
    {
        public static string Create()
        {
            var dir = Path.Combine(Path.GetTempPath(), "yy-repo-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            Run(dir, "init");
            Run(dir, "config user.email test@example.com");
            Run(dir, "config user.name test");
            File.WriteAllText(Path.Combine(dir, "seed.txt"), "seed");
            Run(dir, "add -A");
            Run(dir, "commit -m seed");
            return dir;
        }

        public static void Delete(string dir)
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        private static void Run(string dir, string args)
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var part in args.Split(' ')) psi.ArgumentList.Add(part);

            using var p = Process.Start(psi)!;
            p.WaitForExit(10_000);
        }
    }
}
