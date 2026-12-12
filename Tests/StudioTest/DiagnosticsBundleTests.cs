using System.IO;
using System.IO.Compression;
using Core.Services;
using FluentAssertions;
using Core.Diagnostics;
using Shared.Helpers;
using Core.Helpers;
using Xunit;

namespace StudioTest;

/// <summary>
/// 脱敏诊断包 + 日志容量策略（2026-11-29，MAF 方案 §4.4）。
///
/// <para>这些断言的目的是钉住**不可退让的边界**：凭据一定打码、数据库与对话正文一定不进包、
/// 而 IP/URL 一定保留（排障刚需）。任何一条放松都等于把诊断包变成隐私事故或废纸。</para>
/// </summary>
[Collection("AppDataRoot")]
public class DiagnosticsBundleTests
{
    // ── 脱敏规则 ──────────────────────────────────────────────────────────

    [Fact]
    public void Scrub_MasksCredentials_InEveryCommonShape()
    {
        var text = """
            "ApiKey": "sk-abcdef1234567890abcdef"
            api_key = plaintextvalue123
            password=hunter2pass
            Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig
            """;

        var scrubbed = DiagnosticScrub.Scrub(text);

        scrubbed.Should().NotContain("sk-abcdef1234567890abcdef", "JSON 键值形态的密钥必须打码");
        scrubbed.Should().NotContain("plaintextvalue123", "下划线键名 + 空格等号也要认");
        scrubbed.Should().NotContain("hunter2pass", "口令不能留原值");
        scrubbed.Should().NotContain("eyJhbGciOiJIUzI1NiJ9", "Bearer 令牌不能留原值");
        scrubbed.Should().Contain("***");
    }

    [Fact]
    public void Scrub_MasksPii_ButKeepsNetworkEndpoints()
    {
        var text = "手机 13812345678 邮箱 someone@corp.local 身份证 110101199001011234 "
                 + "端点 http://192.168.3.40:5008/sse 主机 gateway.internal";

        var scrubbed = DiagnosticScrub.Scrub(text);

        scrubbed.Should().NotContain("13812345678");
        scrubbed.Should().NotContain("someone@corp.local");
        scrubbed.Should().NotContain("110101199001011234");

        // ★ 有意保留：排障第一个问题永远是"连的是哪个地址、通不通"
        scrubbed.Should().Contain("192.168.3.40", "IP 是排障首要信息，打码会让包失去价值");
        scrubbed.Should().Contain("gateway.internal", "内网域名同理");
    }

    [Fact]
    public void Scrub_IsAlwaysOn_WithoutAnySwitch()
    {
        // 这套规则没有 Enabled 开关（与 PiiRedactor 不同）：诊断包一旦漏打码就是永久泄露。
        // 断言"同一个输入连续两次都打码"，防止以后有人加个"默认关"的开关。
        var once = DiagnosticScrub.Scrub("token=abcdef123456");
        var twice = DiagnosticScrub.Scrub(once);

        once.Should().NotContain("abcdef123456");
        twice.Should().NotContain("abcdef123456");
    }

    // ── 端到端：包里有什么、没什么 ────────────────────────────────────────

    [Fact]
    public void Create_ExcludesDatabaseAndConversationBodies_AndScrubsConfig()
    {
        var original = DataRoot.Override;
        var root = NewTempRoot();
        try
        {
            DataRoot.Override = root;
            BuildFakeDataRoot(root);

            var zipPath = Path.Combine(root, "diag.zip");
            var result = DiagnosticsBundle.Create(zipPath);

            result.Ok.Should().BeTrue(result.Message);
            File.Exists(zipPath).Should().BeTrue();

            using var zip = ZipFile.OpenRead(zipPath);
            var names = zip.Entries.Select(e => e.FullName).ToList();

            names.Should().NotContain(n => n.EndsWith(".db", StringComparison.OrdinalIgnoreCase),
                "数据库里是用户全部聊天正文，一律不进包");
            names.Should().NotContain(n => n.Contains("messages.jsonl", StringComparison.OrdinalIgnoreCase),
                "对话正文不进包（只统计条数）");
            names.Should().Contain("config.scrubbed.json");
            names.Should().Contain("env.json");
            names.Should().Contain("manifest.json");

            ReadEntry(zip, "config.scrubbed.json").Should()
                .NotContain("sk-live-1234567890abcdef", "配置摘要里的密钥必须已打码");

            ReadEntry(zip, "logs/agent.log").Should()
                .NotContain("tok-abcdef123456", "日志里的令牌必须已打码");

            var manifest = ReadEntry(zip, "manifest.json");
            manifest.Should().Contain("messages.jsonl", "清单要写明排除了什么，否则下一个人会顺手加回来");
            manifest.Should().Contain("chat_history", "同上");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void Create_SessionSummary_CountsWithoutCopyingContent()
    {
        var original = DataRoot.Override;
        var root = NewTempRoot();
        try
        {
            DataRoot.Override = root;
            BuildFakeDataRoot(root);

            var zipPath = Path.Combine(root, "diag2.zip");
            DiagnosticsBundle.Create(zipPath).Ok.Should().BeTrue();

            using var zip = ZipFile.OpenRead(zipPath);
            var summary = ReadEntry(zip, "sessions.summary.json");

            summary.Should().Contain("session_count", "会话摘要要给出条数");
            summary.Should().NotContain("用户的私密对话内容", "摘要绝不能带正文");
            summary.Should().NotContain("超级机密的助手回答");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    // ── 日志容量策略 ──────────────────────────────────────────────────────

    [Fact]
    public void EnforceRetention_DeletesArchivesOlderThanRetentionDays_ButNeverActiveFiles()
    {
        var original = DataRoot.Override;
        var root = NewTempRoot();
        try
        {
            DataRoot.Override = root;

            var logs = Path.Combine(root, "logs");
            var expired = Path.Combine(logs, "archive",
                DateTime.Now.AddDays(-(AppLogFiles.RetentionDays + 5)).ToString("yyyyMMdd"));
            var fresh = Path.Combine(logs, "archive",
                DateTime.Now.AddDays(-1).ToString("yyyyMMdd"));

            Directory.CreateDirectory(expired);
            Directory.CreateDirectory(fresh);
            File.WriteAllText(Path.Combine(expired, "a.log"), "old");
            File.WriteAllText(Path.Combine(fresh, "a.log"), "new");
            File.WriteAllText(Path.Combine(logs, "active.log"), "active");

            AppLogFiles.EnforceRetention();

            Directory.Exists(expired).Should().BeFalse(
                $"超过 {AppLogFiles.RetentionDays} 天的归档必须清掉，否则磁盘会被慢慢吃满");
            Directory.Exists(fresh).Should().BeTrue("未到期的归档不能删");
            File.Exists(Path.Combine(logs, "active.log")).Should().BeTrue("活动文件永不动");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    [Fact]
    public void EnforceRetention_TrimsByTotalSize_FromOldestArchiveFirst()
    {
        var original = DataRoot.Override;
        var root = NewTempRoot();
        try
        {
            DataRoot.Override = root;

            var logs = Path.Combine(root, "logs");
            // 造两个"未过期"的归档，但总量超过 64MB 预算 —— 天数挡不住，必须靠总量兜
            var older = Path.Combine(logs, "archive", DateTime.Now.AddDays(-3).ToString("yyyyMMdd"));
            var newer = Path.Combine(logs, "archive", DateTime.Now.AddDays(-2).ToString("yyyyMMdd"));
            Directory.CreateDirectory(older);
            Directory.CreateDirectory(newer);

            var big = new byte[40L * 1024 * 1024];
            var olderFile = Path.Combine(older, "big.log");
            var newerFile = Path.Combine(newer, "big.log");
            File.WriteAllBytes(olderFile, big);
            File.WriteAllBytes(newerFile, big);
            File.SetLastWriteTimeUtc(olderFile, DateTime.UtcNow.AddDays(-3));
            File.SetLastWriteTimeUtc(newerFile, DateTime.UtcNow.AddDays(-2));

            AppLogFiles.EnforceRetention();

            File.Exists(olderFile).Should().BeFalse("超预算时从最旧的归档开始删");
            File.Exists(newerFile).Should().BeTrue("删到目标比例就停，不该清空全部历史");
        }
        finally
        {
            DataRoot.Override = original;
            TryDelete(root);
        }
    }

    // ── 辅助 ──────────────────────────────────────────────────────────────

    private static void BuildFakeDataRoot(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "sessions"));

        // 配置里带真密钥
        File.WriteAllText(Path.Combine(root, "Config.json"),
            """{"AiModels":{"m1":{"ApiKey":"sk-live-1234567890abcdef","Model":"GLM-5"}}}""");

        // 日志里带令牌与内网 IP
        File.WriteAllText(Path.Combine(root, "logs", "agent.log"),
            "2026-11-29 10:00:00 登录 token=tok-abcdef123456\n"
            + "2026-11-29 10:00:01 连接 http://192.168.3.40:5008/sse\n");

        // 事件日志（可统计）+ 消息正文（绝不可外带）
        File.WriteAllText(Path.Combine(root, "sessions", "s1.jsonl"),
            """{"at":"2026-11-29T10:00:00+08:00","kind":"turn/start"}""" + "\n"
            + """{"at":"2026-11-29T10:00:05+08:00","kind":"turn/end"}""" + "\n");
        File.WriteAllText(Path.Combine(root, "sessions", "s1.messages.jsonl"),
            """{"role":"user","text":"用户的私密对话内容"}""" + "\n"
            + """{"role":"assistant","text":"超级机密的助手回答"}""" + "\n");

        // 数据库与凭据文件
        File.WriteAllBytes(Path.Combine(root, "chat_history.db"), new byte[4096]);
        File.WriteAllText(Path.Combine(root, "identity.json"), """{"token":"personal-secret-token"}""");
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry is null) return "";
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string NewTempRoot()
        => Path.Combine(Path.GetTempPath(), "ts-diag-" + Guid.NewGuid().ToString("N")[..8]);

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
