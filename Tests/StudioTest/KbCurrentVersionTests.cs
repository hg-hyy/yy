using System.Text.Json;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// kb_http_current_version 的格式化判据（2026-12-11）。
/// 判定逻辑在服务端，这里守"结果有没有被完整、诚实地呈现给模型"。
/// </summary>
public class KbCurrentVersionTests
{
    private static JsonElement Release(string version, string date, string title,
        string cite = "kb:d740:rc8fe6bf7:c31693:h1deb439a", string unreleased = "")
    {
        var json = $@"{{
            ""product_name"": ""物联网开发平台"",
            ""version"": ""{version}"",
            ""date"": ""{date}"",
            ""evidence_title"": ""{title}"",
            ""citation_id"": ""{cite}"",
            ""unreleased_note"": ""{unreleased}""
        }}";
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void Formats_release_with_citation_and_evidence()
    {
        var text = KbHttpTools.FormatCurrentVersion([
            Release("V2.38.261125", "2026-11-25", "集成测试_物联网开发平台V2.38.261125_功能测试报告"),
        ]);

        text.Should().Contain("V2.38.261125");
        text.Should().Contain("2026-11-25");
        text.Should().Contain("集成测试_物联网开发平台V2.38.261125_功能测试报告");
        text.Should().Contain("kb:d740:");
        text.Should().Contain("以此版本为准");
    }

    [Fact]
    public void Carries_unreleased_warning_so_model_wont_call_in_test_latest()
    {
        // 这条护栏是核心：261216 在测，必须让模型看到"未定版"提示
        var text = KbHttpTools.FormatCurrentVersion([
            Release("V2.38.261125", "2026-11-25", "功能测试报告",
                unreleased: "（更新的 261216 版本尚在测试阶段、未定版，不作为当前版本）"),
        ]);

        text.Should().Contain("261216");
        text.Should().Contain("尚在测试阶段、未定版");
        text.Should().Contain("注意：");
    }

    [Fact]
    public void Empty_releases_says_no_formal_version_does_not_guess()
    {
        var text = KbHttpTools.FormatCurrentVersion([]);

        text.Should().Contain("没有定版版本");
        text.Should().Contain("不要把在测版本当最新");
    }

    [Fact]
    public void Multiple_releases_are_all_listed()
    {
        var text = KbHttpTools.FormatCurrentVersion([
            Release("V2.38.261125", "2026-11-25", "物联网报告"),
            Release("V2.36.251130", "2025-11-30", "数采网关报告", cite: "kb:d999:"),
        ]);

        text.Should().Contain("V2.38.261125");
        text.Should().Contain("V2.36.251130");
    }
}
