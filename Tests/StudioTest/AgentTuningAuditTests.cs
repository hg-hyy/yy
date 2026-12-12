using Agent.Middlewares;
using FluentAssertions;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// G15：<c>logs/*.txt</c> 的统一校验（2026-12-07）。
///
/// <para><b>要防的失效</b>：配置打错一个字 → 该行被 parser 静默忽略 → 用户"明明改了啊"。
/// 校验本身如果键表写错，会变成更糟的东西：**对正确的配置告警、对拼错的键放行**，
/// 把人训练到忽略全部 warning 之后，真问题也就看不见了。</para>
///
/// <para>所以这里既钉"该报的要报"，也钉"不该报的不能报"——后者才是旧表的病。
/// 旧表 9 个文件里 7 个键是错的（<c>continuation</c> 写 <c>limit</c>、
/// <c>tool-retry</c> 写 <c>attempts</c>、<c>sandbox</c> 写 <c>on</c>/<c>off</c>…），
/// 下面每条 "…_is_not_reported" 都是当时会误报的写法。</para>
/// </summary>
public class AgentTuningAuditTests : IDisposable
{
    private readonly string _dir;

    public AgentTuningAuditTests()
    {
        // 独立临时目录：绝不能让测试读到（更不能写到）真实数据根的 logs
        _dir = Path.Combine(Path.GetTempPath(), "ts-tuning-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    private IReadOnlyList<string> Audit(string file, string content)
    {
        var path = Path.Combine(_dir, file.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return AgentTuning.AuditLegacyTexts(_dir);
    }

    // ── 旧表的错：正确的写法不能被报 ──────────────────────────────────────

    [Theory]
    [InlineData("continuation.txt", "auto=2")]
    [InlineData("model-retry.txt", "max=3\nbase=800\ncap=20000")]
    [InlineData("tool-retry.txt", "delays=1s,5s,30s\nmutating=off")]
    [InlineData("tool-cache.txt", "ttl=120")]
    [InlineData("tool-routing.txt", "cap=20\nmonotonic=off\nttl=6")]
    [InlineData("sandbox.txt", "mode=workspace-write\nenforce=on\nfailclosed=on\nmemory=4096\nprocesses=32")]
    [InlineData("history-source.txt", "source=log")]
    public void Real_keys_of_previously_wrong_tables_are_not_reported(string file, string content)
    {
        Audit(file, content).Should().BeEmpty(
            "旧表把这些**正确**的键当成未知键告警了 —— 假告警会让人忽略所有 warning");
    }

    [Fact]
    public void Sandbox_roots_accepts_semicolon_list()
    {
        Audit("sandbox.txt", @"roots=D:\work;E:\tmp").Should().BeEmpty();
    }

    [Fact]
    public void Plan_policy_is_free_text_and_never_line_audited()
    {
        // 旧表把它当 key=value 逐行校验：下面这段正常的中文会被告警三次
        Audit("plan-policy.txt", "先给结论再给依据。\n不要编造命令。\n超过三步先写方案。")
            .Should().BeEmpty("plan-policy 是整份自由文本，不是 key=value");
    }

    [Fact]
    public void Plan_policy_over_limit_is_reported()
    {
        // 超过 4000 字会被整份丢弃（TryLoadPolicyFrom 返回 false）—— 这是真静默失效
        Audit("plan-policy.txt", new string('x', 4001))
            .Should().ContainSingle().Which.Should().Contain("超过上限");
    }

    [Fact]
    public void Model_prices_key_is_a_model_prefix()
    {
        Audit("model-prices.txt", "glm-4.6=3,4,1\ndeepseek-chat=1,2").Should().BeEmpty(
            "键是任意模型名前缀；旧表写的 input/output/cache 是列含义，不是键");
    }

    // ── 该报的必须报 ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("continuation.txt", "limit=2")]        // 旧表以为它是对的
    [InlineData("tool-retry.txt", "attempts=3")]       // 同上：attempts 只在 json 里
    [InlineData("history-source.txt", "enabled=log")]  // 键名靠猜
    public void Misspelled_keys_are_reported(string file, string content)
    {
        Audit(file, content).Should().ContainSingle().Which.Should().Contain("未知键");
    }

    [Fact]
    public void Model_prices_bad_value_is_reported()
    {
        // 两段都在但有一段不是数字 —— 与"段数不够"分开钉，两种错因给的建议不同
        Audit("model-prices.txt", "glm=abc,def").Should().ContainSingle().Which.Should().Contain("不是数字");
    }

    [Fact]
    public void Model_prices_missing_column_is_reported()
    {
        Audit("model-prices.txt", "glm=abc").Should().ContainSingle().Which.Should().Contain("至少两段");
    }

    [Theory]
    [InlineData("plan-approval.txt", "mode=blcok")]     // 落回默认 ask，用户以为设成了 block
    [InlineData("test-exec.txt", "unattended=singlee")]
    [InlineData("browser-codrive.txt", "codrive=ofl")]  // 非 off 即开 ⇒ 静默变成开
    [InlineData("sandbox.txt", "mode=workspace-rite")]
    [InlineData("otlp.txt", "endpoint=ftp://x")]
    public void Bad_values_are_reported(string file, string content)
    {
        Audit(file, content).Should().ContainSingle();
    }

    // ── 2026-12-07 新收进来的配置：真实键不能被报 ─────────────────────────

    [Theory]
    [InlineData("browser-codrive.txt", "codrive=off")]
    [InlineData("browser-engine.txt", "engine=moli\nmoliPath=C:\\Tools\\moli.exe")]
    [InlineData("local-exec.txt", "readonly=once")]
    [InlineData("test-exec.txt", "unattended=single")]
    [InlineData("run-budget.txt", "iterations=40\ntools=120\ncost=0.5")]
    [InlineData("stuck-detector.txt", "window=12\nrepeat=3\nfails=50")]
    [InlineData("otlp.txt", "enabled=on\nendpoint=http://127.0.0.1:4318/v1/traces\nheader=Authorization:Bearer x")]
    [InlineData("plan-approval.txt", "mode=strict\ntimeoutsec=600")]
    [InlineData("agents-md.txt", "budget=6000\ndepth=1")]
    [InlineData("tool-approval.txt", "timeoutsec=600")]
    [InlineData("ask-user.txt", "mode=auto\ntimeout=120")]
    [InlineData("notification.txt", "sound=off")]
    [InlineData("security/report-translator.txt", "dir=D:\\tools\nmodel=qwen3-14b\nconcurrency=2")]
    public void Newly_audited_files_accept_their_real_keys(string file, string content)
    {
        Audit(file, content).Should().BeEmpty();
    }

    [Theory]
    [InlineData("stuck-detector.txt", "off")]
    [InlineData("continuation.txt", "on")]
    [InlineData("tool-cache.txt", "off")]
    [InlineData("agents-md.txt", "off")]
    [InlineData("tool-routing.txt", "off")]      // 文件头 off = 关整套路由
    [InlineData("local-exec.txt", "always")]     // parser 把裸值当成 readonly=always
    public void Bare_switch_lines_are_accepted(string file, string content)
    {
        Audit(file, content).Should().BeEmpty();
    }

    // ── 门禁：登记表 ↔ 真实代码 ───────────────────────────────────────────

    [Fact]
    public void Every_registered_file_is_actually_read_somewhere()
    {
        var source = SourceText();
        var literals = TxtLiterals(source).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in AgentTuning.LegacyFileNames)
        {
            var name = Path.GetFileName(file);
            literals.Should().Contain(name,
                $"{file} 登记了但源码里找不到同名 .txt —— 白占一行，还会让人以为这份配置受支持");
        }
    }

    [Fact]
    public void Every_logs_txt_read_by_code_is_registered()
    {
        // 扫"含 logs 的行里的 .txt 字面量"。漏登记的后果是：用户改这份配置写错了，
        // 永远不会有任何提示 —— 而这类文件恰恰是最需要提示的（全是手改的排障开关）。
        var offenders = new List<string>();

        foreach (var line in SourceText().Split('\n'))
        {
            if (!line.Contains("logs", StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var literal in TxtLiterals(line))
            {
                // 快照是**输出**不是输入；它不该被当成配置校验
                if (literal.Equals("agent-tuning.effective.txt", StringComparison.OrdinalIgnoreCase)) continue;

                var registered = AgentTuning.LegacyFileNames
                    .Select(Path.GetFileName)
                    .Contains(literal, StringComparer.OrdinalIgnoreCase);

                if (!registered) offenders.Add(literal);
            }
        }

        offenders.Should().BeEmpty(
            "logs 下被读取的 .txt 必须登记进 AgentTuning.LegacySpecs，否则写错了没人知道："
            + string.Join(" / ", offenders.Distinct()));
    }

    // ── 助手 ──────────────────────────────────────────────────────────────

    /// <summary>把 <c>src</c> 下所有 .cs 拼起来（一次性，测试用）。</summary>
    private static string SourceText()
    {
        var root = TestRepo.Root();
        var sb = new StringBuilder();

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;

            // ★★★ 必须排除登记表自己：它的 key 就是 "xxx.txt" 字面量，
            //   把 AgentTuning.cs 算进来会让"登记了但没人读"这条断言**自我满足** ——
            //   塞一个 ghost-config.txt 进去也照样绿（负向验证时实测到了）。
            if (Path.GetFileName(file).Equals("AgentTuning.cs", StringComparison.OrdinalIgnoreCase)) continue;

            sb.AppendLine(File.ReadAllText(file));
        }

        return sb.ToString();
    }

    /// <summary>取文本里所有 <c>"xxx.txt"</c> 形态的字面量。</summary>
    private static IEnumerable<string> TxtLiterals(string text)
    {
        foreach (var m in System.Text.RegularExpressions.Regex.Matches(text, "\"([A-Za-z0-9._-]+\\.txt)\""))
            yield return ((System.Text.RegularExpressions.Match)m).Groups[1].Value;
    }
}
