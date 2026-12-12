using System.Text.RegularExpressions;
using Core.Models;
using Xunit;

namespace StudioTest;

/// <summary>
/// 断言成败的判读（2026-11-19）。
///
/// <para><b>为什么要测 + 为什么要扫源码</b>：这条判定原来依赖"结果里括号含『成功』二字"，
/// 而那段文案在 <c>PlaywrightTools.SmartAssert</c> 里写了 15 处。改一个措辞（比如统一成
/// 「断言通过」）就会让**所有断言判失败**，症状是"整批用例突然全红"，看起来像被测系统崩了。
/// 所以除了判读函数本身，还要把"SmartAssert 的每个用户可见返回都带标签"这条契约钉住。</para>
/// </summary>
public class AssertVerdictTests
{
    [Fact]
    public void 成功与失败标签各判一边()
    {
        Assert.True(AssertVerdict.Of("[主页面] [断言成功]: 页面包含 '登录'"));
        Assert.False(AssertVerdict.Of("[IFrame] [断言失败]: 期望包含 'x'，实际未包含"));
    }

    [Fact]
    public void 前缀符号也认()
    {
        // 有些工具（非 assert）用 ✓/✗ 前缀，语义相同
        Assert.True(AssertVerdict.Of("✓ 已点击"));
        Assert.False(AssertVerdict.Of("✗ 元素不存在"));
    }

    [Fact]
    public void 不是断言结果时返回null交给调用方()
    {
        Assert.Null(AssertVerdict.Of("已执行 3 步"));
        Assert.Null(AssertVerdict.Of(""));
        Assert.Null(AssertVerdict.Of(null));
    }

    [Fact]
    public void 两条标签同时出现时按失败算()
    {
        // 嵌套断言/结果被拼接的场景：宁可假红让人去查，也不能假绿放走真缺陷
        Assert.False(AssertVerdict.Of("[断言成功] 内层\n[断言失败] 外层"));
    }

    /// <summary>
    /// 源码契约：<c>SmartAssert</c> 里每个带 <c>contextName</c> 的 return（= 给用户看的结论）
    /// 都必须包含成功或失败标签。少一个，那条分支的成败就只能靠猜文案。
    /// </summary>
    [Fact]
    public void SmartAssert的每个结论型返回都必须带成败标签()
    {
        var root = FindRepoRoot();
        if (root is null) return;   // 产物被单独拷走时不制造假红

        var file = Path.Combine(root, "src", "Agent", "Tools", "PlaywrightTools.cs");
        Assert.True(File.Exists(file), "找不到 " + file);
        var source = File.ReadAllText(file);

        var start = source.IndexOf("public async Task<string> SmartAssert(", StringComparison.Ordinal);
        Assert.True(start > 0, "SmartAssert 方法签名变了，请同步更新这条测试");

        var next = source.IndexOf("public async Task<string>", start + 10, StringComparison.Ordinal);
        Assert.True(next > start, "找不到 SmartAssert 的结束边界");

        var body = source[start..next];
        var concludes = Regex.Matches(body, @"return\s+[^;]+;")
                             .Select(m => m.Value)
                             .Where(r => r.Contains("contextName", StringComparison.Ordinal))
                             .ToList();

        Assert.True(concludes.Count >= 10, $"结论型 return 只有 {concludes.Count} 个，切分可能失效");

        var missing = concludes
            .Where(r => !r.Contains(AssertVerdict.PassTag, StringComparison.Ordinal)
                     && !r.Contains(AssertVerdict.FailTag, StringComparison.Ordinal))
            .ToList();

        Assert.True(missing.Count == 0,
            "这些返回没带成败标签，该分支的判定会退化成猜文案：\n"
            + string.Join("\n", missing.Select(m => "  " + m.Replace("\n", " ").Trim())));
    }

    /// <summary>
    /// 标签常量必须与源码里的实际文案一致 —— 否则判读函数永远认不出来（静默失效）。
    /// </summary>
    [Fact]
    public void 标签常量必须与SmartAssert实际文案一致()
    {
        var root = FindRepoRoot();
        if (root is null) return;

        var source = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "PlaywrightTools.cs"));

        Assert.Contains(AssertVerdict.PassTag, source);
        Assert.Contains(AssertVerdict.FailTag, source);
    }

    /// <summary>
    /// 菜单兜底重入闸必须是 AsyncLocal（2026-11-29）。
    /// ThreadStatic 在 await 前后跨线程，finally 复位清错线程 ⇒ 闸永久卡在 true ⇒
    /// 该线程上所有菜单兜底静默失效（"用一阵子后某些菜单点不动"，不报错）。
    /// </summary>
    [Fact]
    public void 菜单兜底重入闸必须是AsyncLocal()
    {
        var root = FindRepoRoot();
        if (root is null) return;

        var source = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "PlaywrightTools.cs"));

        Assert.Contains("private static readonly AsyncLocal<bool> _inMenuFallback", source);
        Assert.Contains("_inMenuFallback.Value = true", source);
        Assert.Contains("_inMenuFallback.Value = false", source);
        Assert.False(source.Contains("[ThreadStatic]", StringComparison.Ordinal),
            "ThreadStatic 闸在 await 后复位到别的线程，会永久卡住菜单兜底");
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "TestModule", "DefaultCase")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
