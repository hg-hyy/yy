using Microsoft.Playwright;

namespace Agent.Services;

/// <summary>
/// 网络档位（CDP <c>Network.emulateNetworkConditions</c>）。
///
/// <para><b>为什么需要</b>：现在的巡检只在"本机局域网"下测，用户抱怨的"卡"往往发生在弱网。
/// 不给一个可选的限速档，"页面 3 秒"到底算合格还是不合格根本没法判定（内网 3 秒已经很差，
/// 3G 下 3 秒反而正常）。</para>
///
/// <para><b>为什么默认不限速</b>：限速会**改变测得的数**。默认改数等于悄悄换口径，
/// 历史曲线与基线全部失效 —— 所以必须由调用方显式要求。</para>
///
/// <para>档位参照 Lighthouse 的常用预设（RTT / 下行 / 上行）。</para>
/// </summary>
public static class PerfNetworkThrottle
{
    /// <summary>一个档位。吞吐单位 kbps（CDP 要 bytes/s，转换在 <see cref="ApplyAsync"/> 里做）。</summary>
    public sealed record Profile(string Key, string Display, int LatencyMs, int DownKbps, int UpKbps)
    {
        public double DownBytesPerSec => DownKbps * 1024d / 8d;
        public double UpBytesPerSec => UpKbps * 1024d / 8d;
    }

    public static IReadOnlyList<Profile> All { get; } = new List<Profile>
    {
        new("4g",      "4G（20ms / 4Mbps / 3Mbps）",        20,  4096, 3072),
        new("3g",      "3G（150ms / 1.6Mbps / 750kbps）",    150, 1638, 750),
        new("slow3g",  "弱网（400ms / 400kbps / 400kbps）",  400, 400,  400),
    };

    /// <summary>null / 空 / "off" ⇒ 不限速。档位名不认识也返回 null（不猜）。</summary>
    public static Profile? Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        string key = name.Trim().ToLowerInvariant();
        if (key is "off" or "none" or "unlimited" or "不限速") return null;

        return All.FirstOrDefault(p => p.Key == key);
    }

    /// <summary>所有可用档位（给工具描述与报错提示用）。</summary>
    public static string DescribeAll()
        => "off（不限速，默认） / " + string.Join(" / ", All.Select(p => $"{p.Key}（{p.Display}）"));

    /// <summary>
    /// 施加限速并返回一个 <see cref="IAsyncDisposable"/>：<c>await using</c> 结束即还原。
    /// <para>用它而不是手工 try/finally，是因为还原点必须**必然**执行到（包括异常与取消），
    /// 而限速不还原会把后面所有功能测试一起拖慢，且没人会想到是这个原因。</para>
    /// </summary>
    public static async Task<IAsyncDisposable> AcquireAsync(IPage page, Profile? profile)
        => new Guard(await ApplyAsync(page, profile).ConfigureAwait(false));

    private sealed class Guard(Func<Task> restore) : IAsyncDisposable
    {
        private bool _done;

        public async ValueTask DisposeAsync()
        {
            if (_done) return;
            _done = true;
            await restore().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 施加限速，返回**还原动作**。调用方必须在 finally 里执行它 ——
    /// 限速是挂在 CDP 会话/上下文上的，不还原会把后面所有功能测试一起变慢。
    /// </summary>
    public static async Task<Func<Task>> ApplyAsync(IPage page, Profile? profile)
    {
        if (page is null || profile is null) return () => Task.CompletedTask;

        ICDPSession? session = null;
        try
        {
            session = await page.Context.NewCDPSessionAsync(page).ConfigureAwait(false);
            await session.SendAsync("Network.enable").ConfigureAwait(false);
            await session.SendAsync("Network.emulateNetworkConditions", new Dictionary<string, object>
            {
                ["offline"] = false,
                ["latency"] = profile.LatencyMs,
                ["downloadThroughput"] = profile.DownBytesPerSec,
                ["uploadThroughput"] = profile.UpBytesPerSec,
                ["connectionType"] = "cellular3g",
            }).ConfigureAwait(false);
        }
        catch
        {
            // 限速施加不上就继续测（结果按"未限速"记），不要因此中止整轮
            return () => Task.CompletedTask;
        }

        return async () =>
        {
            try
            {
                await session!.SendAsync("Network.emulateNetworkConditions", new Dictionary<string, object>
                {
                    ["offline"] = false,
                    ["latency"] = 0,
                    ["downloadThroughput"] = -1,
                    ["uploadThroughput"] = -1,
                }).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch { }
        };
    }
}
