// ─────────────────────────────────────────────────────────────────────────────
// DefaultSkillsIntegrityTests —— 发行库技能的入库契约（2026-11-14）
//
// 背景：从 addyosmani/agent-skills 引入 9 个工程方法论技能到
// src/Agent/Templates/DefaultSkills（随产品发布，所有工作区共享）。
// 这类"复制进来的资产"最容易出的问题不是内容，而是**元数据不兼容**：
//   · frontmatter 写成多行折叠（`description: >`）→ SkillLibrary 的正则只认单行，
//     解析不到 name/description ⇒ 技能在列表里显示成目录名、或干脆不出现；
//   · name 与目录名不一致 ⇒ 覆盖层/内置层去重失效（同名压不住）；
//   · 描述过长 ⇒ 技能清单**每轮注入**，几条就能把上下文吃掉几百 token。
// 这组测试把上面三条钉死，同时守住第三方许可与浏览器技能的本地化改写。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using FluentAssertions;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace StudioTest;

public class DefaultSkillsIntegrityTests
{
    private static string SkillsRoot()
        => Path.Combine(TestRepo.Root(), "src", "Agent", "Templates", "DefaultSkills");

    /// <summary>本次从 addyosmani/agent-skills 引入的 9 个（1 个已按本产品工具改写）。</summary>
    private static readonly string[] Imported =
    [
        "test-driven-development",
        "debugging-and-error-recovery",
        "code-review-and-quality",
        "spec-driven-development",
        "planning-and-task-breakdown",
        "source-driven-development",
        "performance-optimization",
        "security-and-hardening",
        "browser-testing-and-debugging",
    ];

    private static readonly Regex KebabCase = new(@"^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.Compiled);

    private static IEnumerable<(string Dir, string Name, string Markdown)> AllSkills()
    {
        var root = SkillsRoot();
        foreach (var dir in Directory.GetDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith("_")) continue;                       // _third-party 等内部目录
            var file = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(file)) continue;
            yield return (dir, name, File.ReadAllText(file));
        }
    }

    [Fact]
    public void SkillRoot_Exists_AndImportedSkillsArePresent()
    {
        Directory.Exists(SkillsRoot()).Should().BeTrue($"发行库必须存在: {SkillsRoot()}");

        var dirs = Directory.GetDirectories(SkillsRoot())
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var skill in Imported)
            dirs.Should().Contain(skill, $"本次应导入 {skill}");
    }

    [Fact]
    public void EverySkill_HasParseableFrontmatter()
    {
        var skills = AllSkills().ToList();
        skills.Should().NotBeEmpty("发行库不能是空的");

        foreach (var (dir, name, markdown) in skills)
        {
            SkillLibrary.TryParseFrontmatter(markdown, out var parsedName, out var description, out var version)
                .Should().BeTrue($"{name}: frontmatter 必须是单行 name/description（多行折叠解析不到）");

            parsedName.Should().Be(name, $"{name}: frontmatter.name 必须与目录名一致，否则覆盖层去重失效");
            description.Should().NotBeNullOrWhiteSpace();
            version.Should().NotBeNullOrWhiteSpace($"{name}: 必须标 version（缺省的技能没法判断是否升级过）");
            KebabCase.IsMatch(parsedName).Should().BeTrue($"{name}: 技能名必须是 kebab-case");
        }
    }

    [Fact]
    public void ImportedSkills_KeepDescriptionShort()
    {
        // 技能清单每轮注入：单条描述过长，几轮下来就是几百 token 的固定开销。
        // 老技能（mindflow 527 字符）保持原样，只约束本次新增的。
        foreach (var skill in Imported)
        {
            var file = Path.Combine(SkillsRoot(), skill, "SKILL.md");
            var markdown = File.ReadAllText(file);

            var line = markdown.Split('\n').FirstOrDefault(l => l.StartsWith("description:", StringComparison.Ordinal));
            line.Should().NotBeNull($"{skill}: 必须有 description");

            var text = line!["description:".Length..].Trim();
            text.Length.Should().BeLessThanOrEqualTo(300, $"{skill}: 描述过长会抬高每轮的固定 token 成本");
            text.Should().Contain("使用", $"{skill}: 描述要写清「什么时候用」，这是技能被选中的唯一依据");
        }
    }

    [Fact]
    public void BrowserSkill_UsesBuiltInTools_NotChromeDevToolsMcp()
    {
        var file = Path.Combine(SkillsRoot(), "browser-testing-and-debugging", "SKILL.md");
        var markdown = File.ReadAllText(file);

        // 不能留着让模型去装 MCP：本产品没有该 MCP，模型会开始"假装装好了"
        markdown.Should().NotContain(".mcp.json", "不应保留 MCP 配置文件指引");
        markdown.Should().NotContain("npx -y chrome-devtools", "不应保留 npx 安装指令");
        markdown.Should().Contain("无需安装 MCP");
        markdown.Should().Contain("SmartScreenshot", "必须给出本产品对应的浏览器工具");
        markdown.Should().Contain("SmartEvaluate");

        // 拿不到的能力要明说，别让模型编造控制台输出
        markdown.Should().Contain("没有 console 抓取", "必须明确不支持控制台全文");
    }

    [Fact]
    public void ThirdPartyLicense_IsPreserved()
    {
        // MIT 要求保留版权与许可声明：删了就是许可违规
        var dir = Path.Combine(SkillsRoot(), "_third-party");
        Directory.Exists(dir).Should().BeTrue();

        var license = Directory.GetFiles(dir, "*LICENSE*").FirstOrDefault();
        license.Should().NotBeNull("必须保留 addyosmani/agent-skills 的 MIT 许可证");

        File.ReadAllText(license!).Should().Contain("MIT License");
        File.ReadAllText(license!).Should().Contain("Addy Osmani");
    }
}
