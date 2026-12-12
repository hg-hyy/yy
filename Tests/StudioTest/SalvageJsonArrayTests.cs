using Agent.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 被截断的用例 JSON 抢救（2026-11-22）。
///
/// <para>非 GLM 模型单次输出上限 8192 token。实测一份中等方案的用例 JSON 有 14,394 字，
/// 断在第 14 条用例的 steps 中间 —— 旧行为是整段反序列化失败、判 0 分、打回重生成 2 次，
/// 每次都在同一位置截断，最后一条用例都没留下。</para>
///
/// <para>抢救原则：**丢掉不完整的最后一条，保留前面完整的**。测试要固定住三件事：
/// ① 数组中间截断时前面的都能救；② 字符串里出现花括号/引号不能把边界算错；
/// ③ 一条完整对象都没有时返回空（不能凭空造）。</para>
/// </summary>
public class SalvageJsonArrayTests
{
    [Fact(DisplayName = "正常数组：全部取出，且不误判")]
    public void CompleteArray_ReturnsAll()
    {
        var text = """
        [
          { "用例名称": "A", "steps": [{ "tool": "read_file" }] },
          { "用例名称": "B", "steps": [{ "tool": "write_file" }] }
        ]
        """;

        var rows = GenerateService.SalvageJsonArray(text);

        Assert.Equal(2, rows.Count);
        Assert.Equal("A", rows[0]["用例名称"]);
        Assert.Equal("B", rows[1]["用例名称"]);
    }

    [Fact(DisplayName = "尾部被截断：保留前两条，丢半截的第三条")]
    public void TruncatedTail_KeepsCompleteObjects()
    {
        // 第三条 steps 中间断掉（真实故障就是这样：Unexpected end … '[13].steps[3]'）
        var text = """
        [
          { "用例名称": "TC_001", "steps": [{ "tool": "a" }] },
          { "用例名称": "TC_002", "steps": [{ "tool": "b" }] },
          { "用例名称": "TC_003", "steps": [{ "tool": "c"
        """;

        var rows = GenerateService.SalvageJsonArray(text);

        Assert.Equal(2, rows.Count);
        Assert.Equal("TC_002", rows[1]["用例名称"]);
    }

    [Fact(DisplayName = "字符串里的花括号与转义引号不算结构边界")]
    public void BracesInsideStrings_DoNotBreakScanning()
    {
        var text = """
        [
          { "用例名称": "含 } 和 { 以及 \" 引号", "steps": [{ "tool": "x" }] },
          { "用例名称": "第二条", "steps": [{ "tool": "y" }] }
        ]
        """;

        var rows = GenerateService.SalvageJsonArray(text);

        Assert.Equal(2, rows.Count);
        Assert.Contains("含 } 和 {", rows[0]["用例名称"]?.ToString());
    }

    [Fact(DisplayName = "一条完整对象都没有：返回空（不造数据）")]
    public void NoCompleteObject_ReturnsEmpty()
    {
        var text = "[ { \"用例名称\": \"半";

        var rows = GenerateService.SalvageJsonArray(text);

        Assert.Empty(rows);
    }

    [Fact(DisplayName = "不是数组（比如模型回了说明文字）：返回空")]
    public void NotAnArray_ReturnsEmpty()
    {
        Assert.Empty(GenerateService.SalvageJsonArray("抱歉，我无法生成。"));
        Assert.Empty(GenerateService.SalvageJsonArray(""));
    }
}
