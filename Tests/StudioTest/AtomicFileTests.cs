using System.IO;
using System.Text.Json;
using Core.Helpers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 配置原子写（2026-11-29，离线故障场景）。
///
/// <para>这个类的存在价值只有一条：**任何时刻读到的配置文件都是完整的**。
/// 一旦退化成裸 <c>WriteAllText</c>，症状是"用户配的东西偶发消失"，而且不报错。</para>
/// </summary>
public class AtomicFileTests
{
    [Fact]
    public void WriteAllText_ReplacesContent_AndLeavesNoTempFile()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "Config.json");
            AtomicFile.WriteAllText(path, "{\"a\":1}");
            AtomicFile.WriteAllText(path, "{\"a\":2}");

            File.ReadAllText(path).Should().Be("{\"a\":2}");
            File.Exists(path + ".tmp").Should().BeFalse("临时文件必须被 Move 掉，不能留在配置目录里");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public void WriteAllText_CreatesMissingDirectory()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "nested", "deep", "Config.json");
            AtomicFile.WriteAllText(path, "{}");

            File.Exists(path).Should().BeTrue("配置目录不存在时不能静默失败");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public async Task ConcurrentWrites_NeverExposeAPartialFile()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "Config.json");
            AtomicFile.WriteAllText(path, "{\"seed\":true}");

            var stop = 0;
            var bad = 0;
            var reads = 0;

            var reader = Task.Run(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    var text = AtomicFile.ReadAllTextOrNull(path);
                    if (text is null) continue;   // 替换瞬间读不到：跳过
                    Interlocked.Increment(ref reads);
                    try { using var _ = JsonDocument.Parse(text); }
                    catch { Interlocked.Increment(ref bad); }
                }
            });

            var writers = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                for (var n = 0; n < 10; n++)
                    AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new { w = i, n, pad = new string('y', 2000) }));
            })).ToArray();

            await Task.WhenAll(writers);
            Volatile.Write(ref stop, 1);
            await reader.WaitAsync(TimeSpan.FromSeconds(10));

            bad.Should().Be(0, "读到半截 JSON ⇒ 下次启动静默回默认配置，用户只会觉得\"我配的没了\"");
            reads.Should().BeGreaterThan(50, "读取线程要真的跑起来，否则这条测试什么都没证明");
        }
        finally { TryDelete(dir); }
    }

    [Fact]
    public void ReadAllTextOrNull_ReturnsNullForMissingFile()
        => AtomicFile.ReadAllTextOrNull(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json"))
            .Should().BeNull("文件不存在不是错误，调用方按\"没有配置\"处理");

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-atomic-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
