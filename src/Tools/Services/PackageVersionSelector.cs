using Core.Models;

namespace Tools.Services;

/// <summary>
/// 包列表的版本筛选：同名包（忽略版本号）只保留版本号最大的一份。
///
/// ⚠ 当前未被 UI 使用：安装包列表已改为“只扫描仓库最新的版本目录”，
/// 直接对扫描结果按包名去重会把 linux/arm、linux/x86 下同名的 install.sh / install.env 误删。
///
/// 背景：仓库根目录下按版本分了很多子目录，递归扫描会把所有历史版本都列出来，
/// 列表里同名包很多。这里在进入 UI 前做一次“只留最新版”，避免用户误选旧包，
/// 也减少列表体积。
/// </summary>
public static class PackageVersionSelector
{
    /// <summary>
    /// 同名包只保留版本号最大的一份；没有任何版本信息时原样保留（避免误删）。
    /// 版本号相同时保留修改时间最新的一份。返回保留项，并通过 <paramref name="dropped"/> 返回丢弃数量。
    /// </summary>
    public static IReadOnlyList<PackageModel> KeepLatest(IEnumerable<PackageModel> packages, out int dropped)
    {
        var all = packages.ToList();
        var kept = new List<PackageModel>(all.Count);
        dropped = 0;

        foreach (var group in all.GroupBy(
                     p => RemotePathHelper.GetPackageBaseName(p.FileName),
                     StringComparer.OrdinalIgnoreCase))
        {
            var items = group.ToList();

            if (items.Count == 1)
            {
                kept.Add(items[0]);
                continue;
            }

            var versioned = items
                .Select(p => new
                {
                    Package = p,
                    Version = RemotePathHelper.ExtractVersionText(p.RelativeDirectory, p.FileName)
                })
                .Where(x => x.Version is not null)
                .ToList();

            // 一个包名都没解析出版本时不做删减，宁可多显示也不误删
            if (versioned.Count == 0)
            {
                kept.AddRange(items);
                continue;
            }

            string bestVersion = versioned[0].Version!;
            foreach (var item in versioned)
            {
                if (RemotePathHelper.CompareVersionText(item.Version, bestVersion) > 0)
                    bestVersion = item.Version!;
            }

            var winner = versioned
                .Where(x => RemotePathHelper.CompareVersionText(x.Version, bestVersion) == 0)
                .OrderByDescending(x => x.Package.Modified)
                .FirstOrDefault();

            if (winner is null)
            {
                kept.AddRange(items);
                continue;
            }

            kept.Add(winner.Package);
            dropped += items.Count - 1;
        }

        return kept;
    }
}
