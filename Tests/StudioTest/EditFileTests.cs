using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// A1：`edit_file` 精确替换工具（2026-12-08）。
///
/// <para><b>要解决的</b>：改一个已存在文件此前只有三条路 —— `CreateFile` 整文件覆盖
/// （模型被迫重写整篇：输出预算被吃满、容易截断、还会改坏没打算动的段落）、
/// 写脚本去替换（多一次 shell 审批 + 多一轮往返）、追加模式（改不了中间）。
/// 这是 Claude Code 13 项工具覆盖核对里唯一的体验缺口。</para>
///
/// <para><b>判据（缺一条就不算做对）</b>：
/// ① `oldText` 必须**唯一匹配** —— 多处命中默认拒绝并报行号（本文件 2 条负向验证钉死）；
/// ② 换行差异不算差异 —— `read_file` 回给模型的是 LF 规范化文本，原文可能是 CRLF；
/// ③ 不做整篇重写 —— 只改命中处，其余字节保持不变。</para>
/// </summary>
public class EditFileTests
{
    // ── 正常替换 ──────────────────────────────────────────────────────────

    [Fact]
    public void Unique_match_is_replaced_and_the_rest_is_untouched()
    {
        var content = "# 标题\n\n第一段。\n\n第二段。\n";

        var (updated, error, count, line) = BuiltinTools.ApplyTextEdit(
            content, "第一段。", "第一段（已改）。", replaceAll: false);

        error.Should().BeEmpty();
        count.Should().Be(1);
        line.Should().Be(3);
        updated.Should().Be("# 标题\n\n第一段（已改）。\n\n第二段。\n");
    }

    [Fact]
    public void Multiline_block_is_replaced_as_a_whole()
    {
        var content = "a\nb\nc\nd\n";

        var (updated, _, count, line) = BuiltinTools.ApplyTextEdit(
            content, "b\nc", "b\nB\nc", replaceAll: false);

        count.Should().Be(1);
        line.Should().Be(2);
        updated.Should().Be("a\nb\nB\nc\nd\n");
    }

    [Fact]
    public void Empty_new_text_deletes_the_matched_block()
    {
        var (updated, error, _, _) = BuiltinTools.ApplyTextEdit(
            "keep\nDROP ME\nkeep\n", "DROP ME\n", "", replaceAll: false);

        error.Should().BeEmpty();
        updated.Should().Be("keep\nkeep\n");
    }

    [Fact]
    public void Replace_all_covers_every_occurrence_when_asked()
    {
        var (updated, error, count, _) = BuiltinTools.ApplyTextEdit(
            "x\nx\nx\n", "x", "y", replaceAll: true);

        error.Should().BeEmpty();
        count.Should().Be(3);
        updated.Should().Be("y\ny\ny\n");
    }

    // ── 负向验证：歧义匹配必须红 ──────────────────────────────────────────

    [Fact]
    public void Ambiguous_match_is_refused_by_default_and_reports_line_numbers()
    {
        // ★ 这条是"改错位置"的唯一防线：默认不允许多处命中。
        var content = "line1\nTODO\nline3\nTODO\nline5\n";

        var (updated, error, count, line) = BuiltinTools.ApplyTextEdit(
            content, "TODO", "DONE", replaceAll: false);

        updated.Should().BeNull("歧义匹配必须拒绝，绝不能猜一处改");
        count.Should().Be(2);
        line.Should().Be(2);
        error.Should().Contain("命中 2 处");
        error.Should().Contain("replaceAll=true");
    }

    [Fact]
    public void Missing_old_text_is_refused_and_tells_the_model_to_re_read()
    {
        var (updated, error, count, _) = BuiltinTools.ApplyTextEdit(
            "只有这一段\n", "另一段", "x", replaceAll: false);

        updated.Should().BeNull();
        count.Should().Be(0);
        error.Should().Contain("找不到");
        error.Should().Contain("read_file", "必须把模型引回'重新读一遍再复制'，否则它会换着写法重试");
    }

    [Fact]
    public void Empty_old_text_is_refused()
    {
        var (updated, error, _, _) = BuiltinTools.ApplyTextEdit("abc", "", "x", replaceAll: false);

        updated.Should().BeNull();
        error.Should().Contain("oldText 为空");
        error.Should().Contain("CreateFile", "空 oldText 的意图通常是新建/整篇重写，要指路");
    }

    [Fact]
    public void Identical_old_and_new_text_is_refused()
    {
        var (updated, error, _, _) = BuiltinTools.ApplyTextEdit("abc", "b", "b", replaceAll: false);

        updated.Should().BeNull();
        error.Should().Contain("相同");
    }

    // ── 换行/空白容错 ────────────────────────────────────────────────────

    [Fact]
    public void Crlf_file_matches_lf_old_text_from_read_file()
    {
        // read_file 把内容规范化成 LF 再交给模型；文件本体可能仍是 CRLF。
        // 不做这层归一，模型"照抄"的 oldText 永远匹配不上 —— 工具会变成永远失败。
        var content = "第一行\r\n第二行\r\n第三行\r\n";

        var (updated, error, count, line) = BuiltinTools.ApplyTextEdit(
            content, "第二行\n第三行", "第二行（改）\n第三行", replaceAll: false);

        error.Should().BeEmpty();
        count.Should().Be(1);
        line.Should().Be(2);
        updated.Should().Be("第一行\n第二行（改）\n第三行\n", "纯逻辑输出统一 LF，行尾由 IO 层按原文恢复");
    }

    [Fact]
    public void Word_style_cr_only_newlines_still_match()
    {
        var content = "a\rb\rc";

        var (updated, error, _, _) = BuiltinTools.ApplyTextEdit(
            content, "b", "B", replaceAll: false);

        error.Should().BeEmpty();
        updated.Should().Be("a\nB\nc");
    }

    [Fact]
    public void Line_number_counts_the_first_match_only()
    {
        var content = "1\n2\n3\n4\n5\n6\n";

        var (_, _, _, line) = BuiltinTools.ApplyTextEdit(content, "5", "x", replaceAll: false);

        line.Should().Be(5);
    }

    // ── 接线（防回潮）────────────────────────────────────────────────────

    [Fact]
    public void EditFile_is_registered_with_approval()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));

        // 写盘工具必须走审批：裸 Create 会让红线判定/分类器/Auto 三档全部绕过。
        src.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.EditFile))");
    }

    [Fact]
    public void EditFile_is_in_the_file_write_route_group()
    {
        var catalog = ToolRoutingCatalog.Groups[IntentLexicon.RouteFileWrite];

        catalog.Should().Contain("EditFile",
            "不收录 ⇒ 走「目录不认识一律常挂」兜底，每轮白付 schema");
    }

    [Fact]
    public void EditFile_is_known_to_the_routing_catalog()
    {
        ToolRoutingCatalog.AllKnownNames().Should().Contain("EditFile");
    }

    [Fact]
    public void EditFile_is_marked_mutating_so_timeout_never_retries_it()
    {
        // 未登记 ⇒ 被当成只读 ⇒ 超时自动重试一次 = 同一个替换做两遍
        //（第二遍还会因为找不到 oldText 报错，看起来像工具坏了）。
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Middlewares", "ReadOnlyCallCache.cs"));

        src.Should().Contain("\"EditFile\"");
    }

    [Fact]
    public void EditFile_backs_up_before_writing()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"));

        var captureIdx = src.IndexOf("FileHistory.Capture(filePath, null, \"edit_file", StringComparison.Ordinal);
        var writeIdx = src.IndexOf("await File.WriteAllTextAsync(filePath, output, writeEncoding)", StringComparison.Ordinal);

        captureIdx.Should().BeGreaterThan(0, "改坏文件必须能回退");
        writeIdx.Should().BeGreaterThan(captureIdx, "留底必须在写盘**之前**");
    }
}
