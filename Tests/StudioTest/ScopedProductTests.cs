using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话级「当前产品 / 版本」（2026-11-22）。
///
/// <para>背景：工作区隔离之后，产品仍然是全局的（<c>CurrentWorkspace.LastProductName</c> 存在 config.json）。
/// 两个会话在同一工作区选不同产品时，后写的覆盖前者 —— A 的下一次生成把产物写进 B 的产品目录，
/// **而且不报错**。这里钉住 <see cref="ScopedProduct"/> 的作用域语义。</para>
/// </summary>
public class ScopedProductTests
{
    [Fact]
    public void 没有作用域时为空_调用方回落到工作区的上次打开()
    {
        ScopedProduct.Current.Should().BeNull();
    }

    [Fact]
    public void Use_之后生效_Dispose_之后恢复()
    {
        using (ScopedProduct.Use("AE数据存储扩展项目", "V2.0"))
        {
            ScopedProduct.Current.Should().Be(("AE数据存储扩展项目", "V2.0"));
        }

        ScopedProduct.Current.Should().BeNull();
    }

    [Fact]
    public void 嵌套时内层覆盖_退出内层回到外层()
    {
        using (ScopedProduct.Use("产品A", "V1.0"))
        {
            using (ScopedProduct.Use("产品B", "V2.0"))
            {
                ScopedProduct.Current.Should().Be(("产品B", "V2.0"));
            }

            ScopedProduct.Current.Should().Be(("产品A", "V1.0"));
        }
    }

    [Fact]
    public void 产品为空视为不指定_避免拼出空段路径()
    {
        using (ScopedProduct.Use("   ", "V2.0"))
        {
            // 空产品名会拼出 Workspaces\<ws>\\V2.0 这种路径，必须归一成 null（回落全局）
            ScopedProduct.Current.Should().BeNull();
        }
    }

    [Fact]
    public void 只给产品不给版本时保留空版本_由上层决定回落()
    {
        using (ScopedProduct.Use("产品A", null))
        {
            ScopedProduct.Current.Should().Be(("产品A", ""));
        }
    }

    [Fact]
    public async Task 并发任务之间互不污染()
    {
        using (ScopedProduct.Use("产品A", "V1.0"))
        {
            var inside = (string.Empty, string.Empty);

            var task = Task.Run(() =>
            {
                var inherited = ScopedProduct.Current;
                using (ScopedProduct.Use("产品B", "V2.0"))
                {
                    inside = ScopedProduct.Current!.Value;
                }

                return inherited;
            });

            var inherited = await task;

            inherited.Should().Be(("产品A", "V1.0"));
            inside.Should().Be(("产品B", "V2.0"));

            // ★ 关键：子任务里的切换不能改到外层（否则"另一个人的会话"会改掉我的产品）
            ScopedProduct.Current.Should().Be(("产品A", "V1.0"));
        }
    }
}
