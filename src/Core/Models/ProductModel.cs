using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;

namespace Core.Models;

public interface IProductResource
{
    string ProductName { get; set; }
    string Version { get; set; }
}


public class ProductModel : BindableBase
{
    private int _productId = 0;
    public int ProductId { get => _productId; set => SetProperty(ref _productId, value); }

    private string _productName = string.Empty;
    public string ProductName { get => _productName; set => SetProperty(ref _productName, value); }


    private string _productDescription = string.Empty;
    public string ProductDescription { get => _productDescription; set => SetProperty(ref _productDescription, value); }

    public string ProductPath { get; set; } = string.Empty;

    private int _runCount  = 0;
    public int RunCount { get => _runCount; set => SetProperty(ref _runCount, value); }

    // 版本集合
    private ObservableCollection<VersionModel> _productVersions = new();
    public ObservableCollection<VersionModel> ProductVersions
    {
        get => _productVersions;
        set => SetProperty(ref _productVersions, value);
    }

    public string LastActiveVersion { get; set; } = "";


    private VersionModel _activeVersionModel;

    [JsonIgnore]
    public VersionModel ActiveVersionModel
    {
        get => _activeVersionModel;
        set
        {
            if (SetProperty(ref _activeVersionModel, value) && value != null)
            {
                LastActiveVersion = value.VersionNumber;
            }
        }
    }

    public override bool Equals(object obj)
    {
        if (obj is ProductModel other)
            return this.ProductName == other.ProductName;
        return false;
    }

    public override int GetHashCode() => ProductName?.GetHashCode() ?? 0;

    /// <summary>
    /// 会话副本：浅拷贝产品字段，并把 <see cref="ActiveVersionModel"/> 绑到指定版本（2026-11-22）。
    ///
    /// <para><b>为什么需要</b>：产品侧是在 UI 里"选产品/切版本"时设 <c>ActiveVersionModel</c>
    /// 的（<c>ConfigViewModel</c> / <c>StartupViewModel</c> / <c>CreateProductVersion</c>）。
    /// 远程（Web/服务）会话没有任何 UI 会去设它，于是生成链第一句
    /// <c>productModel.ActiveVersionModel.VersionNumber</c> 直接 NullReferenceException ——
    /// 客户端只看到"生成调用报错"，完全看不出是版本没绑上。</para>
    ///
    /// <para><b>为什么返回副本而不是改原件</b>：原件是 <c>config.json</c> 反序列化出来的进程级对象，
    /// 改它会连带改掉 <c>LastActiveVersion</c>（用户的"上次打开"），而且多会话互相覆盖。
    /// 副本只活在会话上下文里，随会话释放。</para>
    /// </summary>
    public ProductModel CloneWith(VersionModel version)
    {
        var clone = new ProductModel
        {
            ProductId = ProductId,
            ProductName = ProductName,
            ProductDescription = ProductDescription,
            ProductPath = ProductPath,
            RunCount = RunCount,
            // 版本集合共享引用：下游只读它，不复制可避免几十个版本对象来回同步
            ProductVersions = ProductVersions,
            LastActiveVersion = LastActiveVersion,
        };

        // 用属性赋值（而不是字段）：它会顺带把 clone.LastActiveVersion 对齐到本次选中的版本，
        // 下游读 LastActiveVersion 与 ActiveVersionModel 不会自相矛盾。
        if (version is not null) clone.ActiveVersionModel = version;

        return clone;
    }

}
