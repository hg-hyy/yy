using System.IO;
using Xunit;

namespace StudioTest;

/// <summary>
/// WebView2 Environment 缓存的并发安全（2026-11-29）。
///
/// <para>Cache 是普通 Dictionary，写发生在 InitLock 内并会触发 resize；
/// 若在锁外 TryGetValue，读侧与 resize 并发会偶发 IndexOutOfRange/NullReference，
/// 被各 UI 调用点 catch 吞成"某区域空白/初始化失败"，根因极难追。</para>
/// </summary>
public class WebView2EnvironmentTests
{
    [Fact]
    public void CacheReadsAreAllInsideTheInitLock()
    {
        var file = Path.Combine(TestRepo.Root(), "src", "Shared", "Services", "WebView2EnvironmentProvider.cs");
        Assert.True(File.Exists(file), "找不到 " + file);
        var source = File.ReadAllText(file);

        var methodAt = source.IndexOf("private static async Task<CoreWebView2Environment> GetOrCreateAsync(",
            StringComparison.Ordinal);
        Assert.True(methodAt > 0, "GetOrCreateAsync 签名变了，请同步更新这条测试");

        var lockAt = source.IndexOf("await InitLock.WaitAsync()", methodAt, StringComparison.Ordinal);
        Assert.True(lockAt > methodAt, "找不到 InitLock 获取点");

        var firstRead = source.IndexOf("Cache.TryGetValue", methodAt, StringComparison.Ordinal);
        Assert.True(firstRead > 0, "应当还有锁内双检读");
        Assert.True(firstRead > lockAt,
            "★ Cache 读取必须在 InitLock 内——锁外读与写侧 resize 并发会偶发异常，"
            + "被 UI 的 catch 吞成'区域空白'，看不到根因");
    }
}
