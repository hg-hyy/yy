using System.IO;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 旧数据根 → 新数据根迁移（2026-11-30）。
///
/// <para><b>这套测试盯的是"数据看起来消失了"</b>：数据根默认值一改，老用户的
/// <c>config.json</c> / <c>chat_history.db</c> / 工作区 / WebView2 登录态都还在 bin 下面，
/// 而产品会对着空目录正常启动 —— 不报错、不提示、配置回默认。所以必须：</para>
/// <list type="number">
/// <item>用户数据**真的**搬过来（config、db、Workspaces、WebView2、logs）；</item>
/// <item>**发行资产不搬**（DefaultSkills/DefaultAgents/DefaultTemplates/DefaultCase/AGENTS.md/Tools），
/// 否则用户目录里会多出一份压住后续升级的旧副本；</item>
/// <item>旧目录**原样保留**（只复制，可回退）；</item>
/// <item>目标已有数据就整体跳过（不能盖掉用户新调过的配置）；</item>
/// <item>WebView2 的进程锁文件不复制（复制过去只会让新进程以为已有实例在跑）。</item>
/// </list>
/// </summary>
[Collection("AppDataRoot")]
public class DataRootMigrationTests
{
    private static string NewTempRoot(string tag)
        => Path.Combine(Path.GetTempPath(), $"ts-mig-{tag}-{Guid.NewGuid().ToString("N")[..8]}");

    private static void Write(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>造一个"老用户的 bin\TestStudio"：用户数据 + 发行资产混在一起。</summary>
    private static string BuildLegacyRoot()
    {
        var legacy = NewTempRoot("legacy");
        Write(Path.Combine(legacy, "config.json"), "{\"a\":1}");
        Write(Path.Combine(legacy, "Treeconfig.json"), "{}");
        Write(Path.Combine(legacy, "config.json.bak-20261126"), "old");
        Write(Path.Combine(legacy, "chat_history.db"), "db");
        Write(Path.Combine(legacy, "chat_history.db-wal"), "wal");
        Write(Path.Combine(legacy, "Workspaces", "ws1", "p1", "V1.0", "TestCases", "a.json"), "case");
        Write(Path.Combine(legacy, "WebView2_Default_Data", "EBWebView", "Cookies"), "c");
        Write(Path.Combine(legacy, "WebView2_Default_Data", "SingletonLock"), "lock");
        Write(Path.Combine(legacy, "logs", "app.log"), "log");
        Write(Path.Combine(legacy, "SosCaches", "a.db"), "sos");

        // 发行资产：绝对不能出现在新数据根里
        Write(Path.Combine(legacy, "DefaultSkills", "s1", "SKILL.md"), "skill");
        Write(Path.Combine(legacy, "DefaultTemplates", "TestCaseTemplates", "t.xlsx"), "tpl");
        Write(Path.Combine(legacy, "DefaultCase", "c1.json"), "{}");
        Write(Path.Combine(legacy, "DefaultAgents", "a1.md"), "agent");
        Write(Path.Combine(legacy, "Tools", "moli.exe"), "MZ");
        Write(Path.Combine(legacy, "AGENTS.md"), "rules");
        Write(Path.Combine(legacy, "SOP.md"), "sop");
        Write(Path.Combine(legacy, "web", "index.html"), "<html/>");

        return legacy;
    }

    [Fact]
    public void MigratesUserData_KeepsLegacyIntact_SkipsReleaseAssets()
    {
        var legacy = BuildLegacyRoot();
        var target = NewTempRoot("target");

        try
        {
            var report = DataRootMigration.TryMigrate(legacy, target);

            report.Migrated.Should().BeTrue(report.Summary);
            File.Exists(Path.Combine(target, "config.json")).Should().BeTrue();
            File.Exists(Path.Combine(target, "config.json.bak-20261126")).Should().BeTrue("配置备份要跟着主文件走");
            File.Exists(Path.Combine(target, "chat_history.db")).Should().BeTrue();
            File.Exists(Path.Combine(target, "Workspaces", "ws1", "p1", "V1.0", "TestCases", "a.json")).Should().BeTrue();
            File.Exists(Path.Combine(target, "WebView2_Default_Data", "EBWebView", "Cookies"))
                .Should().BeTrue("WebView2 登录态不搬等于用户全部掉登录");
            File.Exists(Path.Combine(target, "logs", "app.log")).Should().BeTrue();

            Directory.Exists(Path.Combine(target, "DefaultSkills")).Should().BeFalse("发行资产必须跟 exe 走");
            Directory.Exists(Path.Combine(target, "DefaultTemplates")).Should().BeFalse();
            Directory.Exists(Path.Combine(target, "DefaultCase")).Should().BeFalse();
            Directory.Exists(Path.Combine(target, "DefaultAgents")).Should().BeFalse();
            Directory.Exists(Path.Combine(target, "Tools")).Should().BeFalse();
            File.Exists(Path.Combine(target, "AGENTS.md")).Should().BeFalse();
            File.Exists(Path.Combine(target, "SOP.md")).Should().BeFalse();
            Directory.Exists(Path.Combine(target, "web")).Should().BeFalse();

            // 只复制不移动：旧目录必须一字不动
            File.Exists(Path.Combine(legacy, "config.json")).Should().BeTrue("回退路径不能让用户现场消失");
            Directory.Exists(Path.Combine(legacy, "Workspaces")).Should().BeTrue();

            report.NotMigratedEntries.Should().Contain(e => e.StartsWith("DefaultSkills"),
                "未迁移的发行资产要在报告里列出来，排障时才知道'为什么这里没有'");
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    [Fact]
    public void SkipsLockFiles()
    {
        var legacy = BuildLegacyRoot();
        var target = NewTempRoot("target");

        try
        {
            DataRootMigration.TryMigrate(legacy, target);

            File.Exists(Path.Combine(target, "WebView2_Default_Data", "SingletonLock"))
                .Should().BeFalse("锁文件复制过去会让新进程以为已有实例在跑");
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    [Fact]
    public void SkipsEntireMigration_WhenTargetAlreadyHasConfig()
    {
        var legacy = BuildLegacyRoot();
        var target = NewTempRoot("target");
        Write(Path.Combine(target, "config.json"), "{\"user\":\"edited\"}");

        try
        {
            var report = DataRootMigration.TryMigrate(legacy, target);

            report.Migrated.Should().BeFalse();
            report.SkipReason.Should().Contain("已有用户数据");
            File.ReadAllText(Path.Combine(target, "config.json")).Should().Contain("edited",
                "绝不能把旧配置盖到用户新调过的配置上");
            File.Exists(Path.Combine(target, "chat_history.db")).Should().BeFalse();
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    [Fact]
    public void Skips_WhenLegacyAndTargetAreSameRoot()
    {
        var legacy = BuildLegacyRoot();
        try
        {
            // fallbackRoot 必须显式给一个不存在的路径：同根分支在"本根没有用户数据"时
            // 会去读真实的 %USERPROFILE%\TestStudio，那会把开发机上的数据搬进临时目录。
            var report = DataRootMigration.TryMigrate(legacy, legacy,
                fallbackRoot: Path.Combine(legacy, "_no_such_home"));
            report.Migrated.Should().BeFalse();
            report.SkipReason.Should().Contain("相同");
        }
        finally { TryDelete(legacy); }
    }

    [Fact]
    public void Skips_WhenLegacyRootMissing()
    {
        var legacy = NewTempRoot("missing");
        var target = NewTempRoot("target");
        try
        {
            var report = DataRootMigration.TryMigrate(legacy, target);
            report.Migrated.Should().BeFalse();
            report.SkipReason.Should().Contain("不存在");
        }
        finally { TryDelete(target); }
    }

    [Fact]
    public void DoesNotOverwriteExistingTargetFile()
    {
        var legacy = BuildLegacyRoot();
        var target = NewTempRoot("target");
        // 目标里已有同名文件但没有 config.json（不会被整体跳过），验"不覆盖"这一条
        Write(Path.Combine(target, "logs", "app.log"), "new");

        try
        {
            DataRootMigration.TryMigrate(legacy, target);
            File.ReadAllText(Path.Combine(target, "logs", "app.log")).Should().Be("new");
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    [Fact]
    public void WritesMarkerAndLog_UnderTargetRoot()
    {
        var legacy = BuildLegacyRoot();
        var target = NewTempRoot("target");

        try
        {
            DataRootMigration.TryMigrate(legacy, target);

            File.Exists(Path.Combine(target, DataRootMigration.MarkerFileName))
                .Should().BeTrue("迁移记录要能回答'哪天从哪搬过来的'");
            File.Exists(Path.Combine(target, "logs", DataRootMigration.LogFileName))
                .Should().BeTrue("用户按文档去新目录看，第一眼要能看到迁移结论");
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    [Fact]
    public void SecondRun_CopiesNothingNew()
    {
        var legacy = BuildLegacyRoot();
        var target = NewTempRoot("target");

        try
        {
            var first = DataRootMigration.TryMigrate(legacy, target);
            var second = DataRootMigration.TryMigrate(legacy, target);

            first.FilesCopied.Should().BeGreaterThan(0);
            second.Migrated.Should().BeFalse("第二次启动目标已有 config.json，必须整体跳过");
            second.FilesCopied.Should().Be(0);
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    /// <summary>
    /// 白名单曾经漏掉的那批条目（2026-11-30 深度审计发现）。每一条都是"代码真的会写、
    /// 但升级后检查白名单时被漏下"的东西 —— 用户一旦用过，升级就是静默丢失。
    /// </summary>
    [Fact]
    public void MigratesEntries_ThatWereMissingFromWhitelist()
    {
        var legacy = NewTempRoot("legacy-audit");
        var target = NewTempRoot("target-audit");

        // 单个文件
        foreach (var f in new[]
                 {
                     "agent-hooks.json",
                     "agent-console-session.json",
                     "agent-console-sessions.json",
                     "quick_phrases.json",
                     "session_state.json",
                     "subagent-tasks.json",
                     "userinfo-memory.json",
                 })
            Write(Path.Combine(legacy, f), "x");

        // 按会话落盘的文件（不能逐个列举，靠前缀通配）
        Write(Path.Combine(legacy, "agent-console-session-20261130.json"), "x");

        // 整个目录
        foreach (var d in new[] { "Downloads", "pandoc", "pending-queue", "workflow-checkpoints" })
            Write(Path.Combine(legacy, d, "keep.txt"), "x");

        try
        {
            var report = DataRootMigration.TryMigrate(legacy, target);

            report.Migrated.Should().BeTrue();
            File.Exists(Path.Combine(target, "agent-hooks.json")).Should().BeTrue("hooks 规则丢了等于自动化失效");
            File.Exists(Path.Combine(target, "userinfo-memory.json")).Should().BeTrue("用户长期记忆丢了 Agent 就'忘了'用户");
            File.Exists(Path.Combine(target, "agent-console-sessions.json")).Should().BeTrue();
            File.Exists(Path.Combine(target, "agent-console-session-20261130.json")).Should().BeTrue("按会话的文件靠前缀通配");
            File.Exists(Path.Combine(target, "pending-queue", "keep.txt")).Should().BeTrue();
            File.Exists(Path.Combine(target, "workflow-checkpoints", "keep.txt")).Should().BeTrue();
            File.Exists(Path.Combine(target, "Downloads", "keep.txt")).Should().BeTrue();
            File.Exists(Path.Combine(target, "pandoc", "keep.txt")).Should().BeTrue();
        }
        finally
        {
            TryDelete(legacy);
            TryDelete(target);
        }
    }

    /// <summary>
    /// 便携模式的数据丢失场景：用户原先用普通模式（数据在 %USERPROFILE%\TestStudio），
    /// 后来在 exe 旁放了 <c>portable.txt</c> ⇒ 数据根变成 exe 旁的空目录。
    /// 旧实现在"同根"分支直接返回「无需迁移」，于是配置/历史全部凭空消失。
    /// 现在要求反向补齐（仍然只复制、不移动）。
    /// </summary>
    [Fact]
    public void PortableRoot_PullsDataBackFromUserProfile()
    {
        var portable = NewTempRoot("portable");
        var home = NewTempRoot("home");
        Write(Path.Combine(home, "config.json"), "{\"from\":\"home\"}");
        Write(Path.Combine(home, "Workspaces", "ws1", "case.json"), "case");

        try
        {
            var report = DataRootMigration.TryMigrate(portable, portable, fallbackRoot: home);

            report.Migrated.Should().BeTrue();
            File.Exists(Path.Combine(portable, "config.json")).Should().BeTrue();
            File.Exists(Path.Combine(portable, "Workspaces", "ws1", "case.json")).Should().BeTrue();
            Directory.Exists(home).Should().BeTrue("只复制不移动，旧现场必须还在");
        }
        finally
        {
            TryDelete(portable);
            TryDelete(home);
        }
    }

    /// <summary>
    /// 防漂移：扫源码里所有「数据根 + 一级条目」的写法，逐个对照白名单。
    ///
    /// <para>这是本次审计的根因锁 —— 白名单是手工维护的，代码里新增一个
    /// <c>Path.Combine(DataRoot.Resolve(), "xxx.json")</c> 却没加进白名单，
    /// 表现就是"升级后该功能配置凭空消失"，没有任何报错。只靠人工 review 挡不住。</para>
    /// </summary>
    [Fact]
    public void EveryDataRootEntryInSource_IsWhitelisted()
    {
        var src = Path.Combine(RepoRoot(), "src");
        if (!Directory.Exists(src)) return; // 脱离仓库运行（只带二进制）时跳过

        var known = DataRootMigration.KnownUserDataEntries.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 发行资产：故意不迁移（跟着 exe 走），出现在这里不算漏
        var releaseAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "defaultskills", "defaultagents", "defaulttemplates", "defaultcase",
            "agents.md", "sop.md", "tools", "web", "model-tools",
        };

        var pattern = new System.Text.RegularExpressions.Regex(
            @"(?:DataRoot\.Resolve\(\)|AppDataRoot|StudioRoot)\s*,\s*""([^""]+)""");

        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file).Replace('\\', '/');

            // 只跳过独立进程的验证夹具（src/*/tools/verify-*、run-sut-suite 之类）：
            // 它们是单独跑的 harness，不读产品数据根。
            // ⚠ 不能按 "任何 /tools/ 目录" 跳过 —— src/Agent/Tools 是产品代码（工具实现）。
            if (rel.Contains("/tools/verify", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/tools/run-", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("verify-", StringComparison.OrdinalIgnoreCase))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var m = pattern.Match(lines[i]);
                if (!m.Success) continue;

                var name = m.Groups[1].Value;
                // 插值字符串（$"...{id}..."）与相对路径段不是"一级条目"，跳过
                if (name.Contains('{') || name.Contains("..", StringComparison.Ordinal)) continue;
                if (releaseAssets.Contains(name) || known.Contains(name)) continue;

                missing.Add($"{rel}:{i + 1} => \"{name}\"");
            }
        }

        missing.Should().BeEmpty(
            "数据根条目必须同时进 DataRootMigration 的白名单，否则升级迁移会把它漏下（静默丢数据）。"
            + "缺的是：" + string.Join("；", missing));
    }

    /// <summary>仓库根：本文件在 <c>&lt;repo&gt;/Tests/StudioTest/</c> 下。</summary>
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>
    /// D1：产品路径重定位的判据（纯函数）。这三条边界就是本次修复的全部约定 ——
    /// 改错任何一条都会把用户指向错误目录（空目录或别人的数据）。
    /// </summary>
    [Fact]
    public void RebaseProductPath_RewritesOnlyWhenTargetExists()
    {
        var newRoot = NewTempRoot("ws-new");
        try
        {
            const string oldPath = @"C:\Old\Install\TestStudio\Workspaces\ws1\产品A\V1.0";

            // 新根下还没有这份数据 ⇒ 保持原值（不能把用户指向空目录）
            Tools.Services.StorageService.TryRebaseUnderWorkspaces(oldPath, newRoot).Should().BeNull();

            // 新根下有同结构目录 ⇒ 重定位（旧绝对路径跟着数据根走）
            var expected = Path.Combine(newRoot, "ws1", "产品A", "V1.0");
            Directory.CreateDirectory(expected);
            Tools.Services.StorageService.TryRebaseUnderWorkspaces(oldPath, newRoot)
                .Should().Be(Path.GetFullPath(expected));

            // 已经在当前根下 ⇒ 不动（幂等，避免每次加载都改）
            Tools.Services.StorageService.TryRebaseUnderWorkspaces(expected, newRoot).Should().BeNull();

            // 空值 / 路径里没有 Workspaces 段 ⇒ 不动
            Tools.Services.StorageService.TryRebaseUnderWorkspaces("", newRoot).Should().BeNull();
            Tools.Services.StorageService.TryRebaseUnderWorkspaces(@"C:\Other\Thing", newRoot).Should().BeNull();
        }
        finally { TryDelete(newRoot); }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* 临时目录清不掉不影响结论 */ }
    }
}

/// <summary>
/// 数据根**布局归一**（2026-12-02）：改名 + 根级日志并进 logs。
///
/// <para>用户裁决了两处改名：<c>Screenshots → agent-screenshots</c>（根级那份是 Agent 取证，
/// 与版本级用例截图同名不同义）、<c>Docs → KnowledgeBase</c>（它其实是 RAG 知识库源文档）。
/// 改名只改代码是半截活：老目录还在原地，程序按新名字建空目录 ⇒ 用户看到"截图/知识库全没了"。</para>
///
/// <para>这套测试盯四件事：① 老目录真的搬过去且内容不丢；② 两个都在时**不动**（自动合并会吃掉一份）；
/// ③ 根级 ToolCallLogs 并进 logs（同名不覆盖）；④ 幂等（第二次调用什么都不做）。</para>
/// </summary>
public class DataRootLayoutNormalizeTests
{
    private static string NewRoot() => Path.Combine(Path.GetTempPath(), $"ts-layout-{Guid.NewGuid():N}"[..20]);

    private static void Write(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void RenamesScreenshotsAndDocs()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "screenshots", "fail_a.png"), "png");
            Write(Path.Combine(root, "Docs", "spec.docx"), "docx");

            var notes = DataRootMigration.NormalizeLayout(root);

            Directory.Exists(Path.Combine(root, "agent-screenshots")).Should().BeTrue();
            File.Exists(Path.Combine(root, "agent-screenshots", "fail_a.png")).Should().BeTrue("改名不能丢内容");
            Directory.Exists(Path.Combine(root, "screenshots")).Should().BeFalse();

            Directory.Exists(Path.Combine(root, "KnowledgeBase")).Should().BeTrue();
            File.Exists(Path.Combine(root, "KnowledgeBase", "spec.docx")).Should().BeTrue();

            notes.Should().NotBeEmpty();
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void BothNamesPresent_LeavesThemAlone()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "screenshots", "old.png"), "a");
            Write(Path.Combine(root, "agent-screenshots", "new.png"), "b");

            var notes = DataRootMigration.NormalizeLayout(root);

            File.Exists(Path.Combine(root, "screenshots", "old.png")).Should().BeTrue(
                "两个都在 = 用户自己建过，自动合并会吃掉其中一份");
            File.Exists(Path.Combine(root, "agent-screenshots", "new.png")).Should().BeTrue();
            notes.Should().Contain(n => n.Contains("同时存在"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void RootToolCallLogs_MergesIntoLogs_WithoutOverwriting()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "ToolCallLogs", "20260703.log"), "old");
            Write(Path.Combine(root, "ToolCallLogs", "20261104.log"), "root-version");
            Write(Path.Combine(root, "logs", "ToolCallLogs", "20261104.log"), "logs-version");

            DataRootMigration.NormalizeLayout(root);

            File.Exists(Path.Combine(root, "logs", "ToolCallLogs", "20260703.log")).Should().BeTrue("老日志要并进 logs");
            File.ReadAllText(Path.Combine(root, "logs", "ToolCallLogs", "20261104.log"))
                .Should().Be("logs-version", "同名不覆盖：logs 下那份是现行写入目标");

            // 同名被保留 ⇒ 根目录里还剩那一份，目录不能删（删了就是丢数据）
            File.Exists(Path.Combine(root, "ToolCallLogs", "20261104.log")).Should().BeTrue(
                "同名文件不覆盖，也不丢：留在原地等人工确认");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void RootToolCallLogs_NoCollision_DirectoryIsRemoved()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "ToolCallLogs", "20260703.log"), "old");

            DataRootMigration.NormalizeLayout(root);

            File.Exists(Path.Combine(root, "logs", "ToolCallLogs", "20260703.log")).Should().BeTrue();
            Directory.Exists(Path.Combine(root, "ToolCallLogs")).Should().BeFalse("搬空后目录要收掉");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void IsIdempotent()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "screenshots", "a.png"));

            DataRootMigration.NormalizeLayout(root).Should().NotBeEmpty();
            DataRootMigration.NormalizeLayout(root).Should().BeEmpty("第二次已经没有可搬的东西");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void MissingRoot_DoesNotThrow()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ts-layout-missing-{Guid.NewGuid():N}");

        var act = () => DataRootMigration.NormalizeLayout(root);

        act.Should().NotThrow("启动旁路：根还没建出来时不能把产品带崩");
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}

/// <summary>
/// 根级诊断日志归位（2026-12-02）。`electrical_diag.log` / `plc_comm_diag.log` 早已经
/// <c>AppLogFiles</c> 写进 <c>logs/</c>，根下那两份是旧版残留 —— 不清掉的话
/// "根目录只放 json/db"这条规则过一夜就被日志破功。
/// </summary>
public class DataRootLegacyLogTests
{
    private static string NewRoot() => Path.Combine(Path.GetTempPath(), $"ts-legacylog-{Guid.NewGuid():N}"[..22]);

    private static void Write(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void StrayLog_WhenLogsHasNewer_IsArchived()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "electrical_diag.log"), "old-and-bigger");
            Write(Path.Combine(root, "logs", "electrical_diag.log"), "live");

            DataRootMigration.NormalizeLayout(root);

            File.Exists(Path.Combine(root, "electrical_diag.log")).Should().BeFalse("根目录不该再有日志");
            File.ReadAllText(Path.Combine(root, "logs", "electrical_diag.log"))
                .Should().Be("live", "logs 下那份是现行写入目标，不能被旧版覆盖");
            File.ReadAllText(Path.Combine(root, "logs", "archive", "legacy-root", "electrical_diag.log"))
                .Should().Be("old-and-bigger", "旧版内容更全时归档，不丢");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void StrayLog_WhenLogsMissing_IsMovedIn()
    {
        var root = NewRoot();
        try
        {
            Write(Path.Combine(root, "plc_comm_diag.log"), "only-copy");

            DataRootMigration.NormalizeLayout(root);

            File.Exists(Path.Combine(root, "plc_comm_diag.log")).Should().BeFalse();
            File.ReadAllText(Path.Combine(root, "logs", "plc_comm_diag.log")).Should().Be("only-copy");
        }
        finally { TryDelete(root); }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
