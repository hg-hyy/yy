using Agent.Tools;
using Core.Enums;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// QA-ICM 落地第一步（2026-12-08）：`QaWorkspace` 分类 + `CreateFile` 建父目录。
///
/// <para><b>为什么需要</b>：ICM 的目录是"文件夹即架构"（`cycles/CYCLE-001/01_requirements/…`），
/// 而 `CreateFile` 此前只 `Path.Combine` 后直接写 —— 父目录不存在就抛
/// `DirectoryNotFoundException`，模型只能改用 shell 去 mkdir（多一次审批、多一次往返）。
/// 同时需要一个"只装过程与门禁"的分类，否则过程文件会散落在正式产物目录里。</para>
/// </summary>
[Collection("AppDataRoot")]
public class QaWorkspaceCategoryTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;
    private readonly StorageService _storage;

    public QaWorkspaceCategoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-qa-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _originalRoot = Core.Services.DataRoot.Override;
        Core.Services.DataRoot.Override = _root;

        _storage = new StorageService(new Lazy<Core.Interfaces.IDocumentService>(() => null!), new EventAggregator());
    }

    public void Dispose()
    {
        Core.Services.DataRoot.Override = _originalRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    // ── 分类注册 ──────────────────────────────────────────────────────────

    [Fact]
    public void QaWorkspace_is_a_real_category_visible_to_the_agent()
    {
        BuiltinTools.AllCategoryNames.Should().Contain("QaWorkspace",
            "模型要靠这个字符串把文件写进 QA 工作区（category 参数）");
        BuiltinTools.AllCategoryNames.Should().NotContain("Tasks",
            "Tasks 是任务账列示，不是可写分类 —— 这个先例必须保持");
    }

    [Fact]
    public void QaWorkspace_folder_lives_under_the_version_root()
    {
        var dir = _storage.GetFolder("WS_QA", "产品A", "V1.0", FolderCategory.QaWorkspace);

        Directory.Exists(dir).Should().BeTrue();
        Path.GetFileName(dir).Should().Be("QaWorkspace");
        // 与其它分类同级（同一个版本根），不是数据根下的全局目录
        Path.GetDirectoryName(dir).Should().Be(
            Path.GetDirectoryName(_storage.GetFolder("WS_QA", "产品A", "V1.0", FolderCategory.TestCases)));
    }

    [Fact]
    public void QaWorkspace_has_a_step_number_for_the_resource_tree()
    {
        _storage.FolderStepMapping.Should().ContainKey("QaWorkspace",
            "资源树按这张表取步骤号；缺了会回落到父节点编号，节点看起来像'不属于任何步骤'");
        _storage.FolderStepMapping["QaWorkspace"].Should().Be(29);
    }

    [Fact]
    public void InitializeProductStructure_creates_it()
    {
        _storage.InitializeProductStructure("WS_INIT", "产品B", "V2.0");

        Directory.Exists(_storage.GetFolder("WS_INIT", "产品B", "V2.0", FolderCategory.QaWorkspace))
            .Should().BeTrue("新分类必须随产品/版本初始化一起建出来，否则 agent 第一次写就失败");
    }

    // ── 深层路径 ──────────────────────────────────────────────────────────

    [Fact]
    public void EnsureParentDirectory_creates_the_whole_chain()
    {
        var target = Path.Combine(_root, "TestCases", "cycles", "CYCLE-001", "01_requirements", "REQ-014.md");

        BuiltinTools.EnsureParentDirectory(target);

        Directory.Exists(Path.GetDirectoryName(target)).Should().BeTrue();
        File.Exists(target).Should().BeFalse("它只建目录，不碰文件");
    }

    [Fact]
    public void EnsureParentDirectory_tolerates_a_bare_file_name()
    {
        // 回归保护：GetDirectoryName("a.md") 是空串，CreateDirectory("") 会抛
        BuiltinTools.EnsureParentDirectory("a.md");
        BuiltinTools.EnsureParentDirectory(Path.Combine(_root, "b.md"));
    }

    // ── 分类/文件名 解析（2026-12-08 无人值守实测踩到）──────────────────

    [Theory]
    [InlineData("QaWorkspace", "cycles/CYCLE-001/01_requirements/requirements.md",
                "QaWorkspace", "cycles/CYCLE-001/01_requirements/requirements.md")]
    [InlineData("", "TestCases/登录.json", "TestCases", "登录.json")]
    [InlineData("QaWorkspace", "TestCases/登录.json", "TestCases", "登录.json")]
    [InlineData("QaWorkspace", "check.md", "QaWorkspace", "check.md")]
    public void Category_path_is_only_split_when_the_first_segment_is_a_real_category(
        string category, string path, string expectedCategory, string expectedFile)
    {
        // ★ 旧实现无条件拆第一段 ⇒ category=QaWorkspace + path="cycles/…" 被解析成
        //   category="cycles"，报"无法解析目录分类"，子目录永远写不进去。
        var (cat, file) = BuiltinTools.SplitCategoryPath(category, path);

        cat.Should().Be(expectedCategory);
        file.Should().Be(expectedFile);
    }

    [Fact]
    public void CreateFile_wires_the_helper()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"));

        // 光有 helper 不算修好：必须在 create_file 的写盘路径上真的调用它。
        var createIdx = src.IndexOf("toolName == \"create_file\"", StringComparison.Ordinal);
        var callIdx = src.IndexOf("EnsureParentDirectory(filePath);", StringComparison.Ordinal);

        createIdx.Should().BeGreaterThan(0);
        callIdx.Should().BeGreaterThan(createIdx, "调用点必须在 create_file 分支内、写盘之前");
    }
}
