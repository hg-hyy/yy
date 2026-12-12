using Agent.Providers;
using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 知识库（RAG 文档库）与知识型技能注入（2026-11-20）。
///
/// <para>要证明五件事：</para>
/// <list type="number">
/// <item>知识库目录是 <c>{产品bin}/TestStudio/Docs</c>——用户问"RAG 目录在哪"时的唯一答案；</item>
/// <item>同名不同内容不覆盖（<c>_2</c>），同名同内容不重复收（否则同一个文件会被索引两遍）；</item>
/// <item>知识型技能按 <c>keywords</c> 命中，不靠"描述里随便一个词"；</item>
/// <item>描述兜底是合取——"用于/支持/文档"这类通用词不能把无关知识拉进来；</item>
/// <item>技能包（<c>SKILL.md</c>）不参与知识注入——它的正文归 <c>load_skill</c>，
///       当成知识只会在提示词里塞半段工作流。</item>
/// </list>
/// </summary>
public class KnowledgeBaseTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "ts-kb-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _src = Path.Combine(
        Path.GetTempPath(), "ts-kb-src-" + Guid.NewGuid().ToString("N")[..8]);

    public KnowledgeBaseTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_src);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(_src, true); } catch { }
    }

    private KnowledgeBaseService NewService() => new(null!, null!, null, null, _root);

    [Fact]
    public void 知识库目录固定在产品bin下的TestStudio_KnowledgeBase()
    {
        // 用户问的就是这个：不是仓库里的 src/TestStudio，而是运行时 <bin>/TestStudio/KnowledgeBase
        // （2026-12-02 从 Docs 改名：它是 RAG 知识库源文档，不是"文档产物"）
        KnowledgeBaseService.DefaultRoot
            .Should().EndWith(Path.Combine("TestStudio", "KnowledgeBase"));

        // 清单与文档目录同级（换目录时清单跟着走，避免"同一份索引两遍"）
        new KnowledgeBaseService(null!, null!, null, null).IndexFile
            .Should().EndWith(Path.Combine("TestStudio", "rag-index.json"));
    }

    [Fact]
    public async Task 同名不同内容另存_同名同内容不重复收录()
    {
        var kb = NewService();
        var source = Path.Combine(_src, "测试方案.md");
        File.WriteAllText(source, "第一版：覆盖 12 个模块");

        var first = (await kb.ImportAsync([source])).Single();
        first.Copied.Should().BeTrue();
        File.Exists(first.Target).Should().BeTrue();

        // 同一份再导一次：不能变成 name_2（否则索引里会有两个一模一样的文档）
        var again = (await kb.ImportAsync([source])).Single();
        again.Copied.Should().BeFalse();
        again.Target.Should().Be(first.Target);

        // 内容变了：保留旧版，新版本另存 _2
        File.WriteAllText(source, "第二版：补了 3 个场景");
        var changed = (await kb.ImportAsync([source])).Single();
        changed.Copied.Should().BeTrue();
        changed.Target.Should().EndWith("_2.md");
        File.Exists(first.Target).Should().BeTrue("旧版要留着，覆盖等于销毁上一份结论");
    }

    [Fact]
    public async Task 不支持的后缀不收录且说明原因()
    {
        var kb = NewService();
        var doc = Path.Combine(_src, "旧格式.doc");
        File.WriteAllText(doc, "binary-ish");

        var outcome = (await kb.ImportAsync([doc])).Single();

        outcome.Copied.Should().BeFalse();
        outcome.Note.Should().Contain(".docx");
    }

    [Fact]
    public void 知识型技能按keywords命中()
    {
        var skill = new SkillModel
        {
            Name = "数采网关测试规范",
            Keywords = "网关,数采,modbus,采集周期",
            Description = "用于描述测试时的采集周期与超时口径",
            Content = "……",
        };

        KnowledgeSkillContextProvider.IsSkillRelevant("帮我核对一下数采网关的采集周期", skill)
            .Should().BeTrue("关键词“数采”出现即命中");

        KnowledgeSkillContextProvider.IsSkillRelevant("今天天气怎么样", skill)
            .Should().BeFalse();
    }

    [Fact]
    public void 描述兜底是合取_通用词拉不进无关知识()
    {
        var skill = new SkillModel
        {
            Name = "历史性能基线口径",
            Keywords = "",   // 没有显式关键词，走描述兜底
            Description = "掌握各类测试设计方法，能高质量生成测试用例",
            Content = "……",
        };

        KnowledgeSkillContextProvider.IsSkillRelevant("帮我生成测试用例", skill)
            .Should().BeTrue("“测试/生成/用例”多个片段同时命中");

        KnowledgeSkillContextProvider.IsSkillRelevant("把这个文档复制到桌面，用于归档", skill)
            .Should().BeFalse("“用于/文档”是通用词，不能当作相关性");
    }

    [Fact]
    public void 技能包不当知识注入()
    {
        var package = new SkillModel
        {
            Name = "electrical-schematic-gen",
            FilePath = Path.Combine("C:", "bin", "TestStudio", "DefaultSkills", "electrical-schematic-gen", "SKILL.md"),
            Content = "# 六步工作流…",
        };
        var knowledge = new SkillModel
        {
            Name = "测试方案要点",
            FilePath = Path.Combine("C:", "ws", "Templates", "SkillTemplates", "测试方案要点.md"),
            Content = "# 要点…",
        };

        KnowledgeSkillContextProvider.IsPackageSkill(package).Should().BeTrue();
        KnowledgeSkillContextProvider.IsPackageSkill(knowledge).Should().BeFalse();
    }
}
