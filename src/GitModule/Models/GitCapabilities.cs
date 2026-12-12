using System.Collections.Generic;

namespace GitModule.Models;

/// <summary>
/// 仓库兼容性边界：未纳入支持范围的能力在这里明确暴露，界面据此给提示，而不是静默失败。
/// </summary>
public sealed record GitCapabilities(
    bool HasRemotes,
    bool HasSubmodules,
    bool UsesLfs,
    bool SignCommits)
{
    public static readonly GitCapabilities Empty = new(false, false, false, false);

    /// <summary>需要向用户明示的限制说明（为空表示没有已知限制）。</summary>
    public IReadOnlyList<string> Limitations
    {
        get
        {
            var list = new List<string>(4);
            if (UsesLfs) list.Add("检测到 Git LFS：LFS 文件的拉取/推送不在支持范围内，请先用 Git CLI 完成 LFS 操作。");
            if (HasSubmodules) list.Add("检测到子模块：子模块的初始化与更新不在支持范围内。");
            if (SignCommits) list.Add("仓库配置了 commit.gpgsign：LibGit2Sharp 不支持创建签名提交，本应用产生的提交将不带签名。");
            return list;
        }
    }
}
