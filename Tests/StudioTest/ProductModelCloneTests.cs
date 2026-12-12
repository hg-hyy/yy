using Core.Models;
using Xunit;

namespace StudioTest;

/// <summary>
/// <see cref="ProductModel.CloneWith"/>（2026-11-22）。
///
/// <para>为 Web / 无 UI 宿主准备的会话副本：那种会话没有任何界面去设
/// <c>ActiveVersionModel</c>，生成链第一句 <c>ActiveVersionModel.VersionNumber</c> 就会
/// NullReferenceException —— 而客户端只看到"生成调用报错"。副本必须**带上版本**，
/// 且**不能改原件**（原件是 config.json 里的进程级对象，改它会连带改掉用户的"上次打开"，
/// 多会话之间还会互相覆盖）。</para>
/// </summary>
public class ProductModelCloneTests
{
    private static ProductModel NewProduct(out VersionModel v1, out VersionModel v2)
    {
        v1 = new VersionModel { VersionNumber = "V1.0" };
        v2 = new VersionModel { VersionNumber = "V2.0" };

        return new ProductModel
        {
            ProductId = 7,
            ProductName = "AE数据存储扩展项目",
            ProductDescription = "报警数据",
            ProductPath = @"D:\Data\AE",
            RunCount = 3,
            LastActiveVersion = "V1.0",
            ProductVersions = new System.Collections.ObjectModel.ObservableCollection<VersionModel> { v1, v2 },
        };
    }

    [Fact(DisplayName = "副本带上了指定版本，原件仍然是空的（不污染 config）")]
    public void CloneWith_BindsVersion_WithoutTouchingSource()
    {
        var source = NewProduct(out var v1, out var v2);
        Assert.Null(source.ActiveVersionModel);   // 前提：无 UI 的宿主里它就是 null

        var clone = source.CloneWith(v2);

        Assert.Same(v2, clone.ActiveVersionModel);
        Assert.Equal("V2.0", clone.LastActiveVersion);

        // ★ 关键：原件一个字都不能变
        Assert.Null(source.ActiveVersionModel);
        Assert.Equal("V1.0", source.LastActiveVersion);
    }

    [Fact(DisplayName = "其余字段照抄，版本集合共享引用（下游只读）")]
    public void CloneWith_CopiesFields_AndSharesVersions()
    {
        var source = NewProduct(out _, out var v2);

        var clone = source.CloneWith(v2);

        Assert.Equal(source.ProductId, clone.ProductId);
        Assert.Equal(source.ProductName, clone.ProductName);
        Assert.Equal(source.ProductDescription, clone.ProductDescription);
        Assert.Equal(source.ProductPath, clone.ProductPath);
        Assert.Equal(source.RunCount, clone.RunCount);
        Assert.Same(source.ProductVersions, clone.ProductVersions);
    }

    [Fact(DisplayName = "两个会话各绑各的版本，互不覆盖")]
    public void CloneWith_TwoSessions_DoNotInterfere()
    {
        var source = NewProduct(out var v1, out var v2);

        var a = source.CloneWith(v1);
        var b = source.CloneWith(v2);

        Assert.Equal("V1.0", a.ActiveVersionModel.VersionNumber);
        Assert.Equal("V2.0", b.ActiveVersionModel.VersionNumber);
        Assert.Null(source.ActiveVersionModel);
    }
}
