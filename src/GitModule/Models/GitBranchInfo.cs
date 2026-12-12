using System;

namespace GitModule.Models;

/// <summary>
/// 分支信息。本地分支与远程跟踪分支（CanonicalName 以 refs/remotes/ 开头）统一用本模型表达。
/// Upstream 为空表示没有配置上游；AheadBy/BehindBy 仅在配置了上游时有意义
/// （基于本地已知的远程引用计算，未 Fetch 时与 git 行为一致，不是"实时"计数）。
/// </summary>
public sealed record GitBranchInfo(
    string Name,
    string CanonicalName,
    string? TipSha,
    bool IsRemote,
    bool IsCurrent,
    string? UpstreamName,
    string? UpstreamTipSha,
    int AheadBy,
    int BehindBy)
{
    /// <summary>远程跟踪分支对应的远程名（本地分支为 null）。</summary>
    public string? RemoteName
    {
        get
        {
            if (!IsRemote) return null;
            // refs/remotes/origin/main → origin
            var span = CanonicalName.AsSpan("refs/remotes/".Length);
            var slash = span.IndexOf('/');
            return slash <= 0 ? null : span.Slice(0, slash).ToString();
        }
    }

    /// <summary>是否配置了上游分支。</summary>
    public bool HasUpstream => !string.IsNullOrEmpty(UpstreamName);

    /// <summary>同步状态文字；没有上游时为空（不显示误导性同步状态）。</summary>
    public string SyncText
    {
        get
        {
            if (!HasUpstream) return string.Empty;
            if (AheadBy == 0 && BehindBy == 0) return "已同步";
            if (BehindBy == 0) return $"领先 {AheadBy} 个提交";
            if (AheadBy == 0) return $"落后 {BehindBy} 个提交";
            return $"领先 {AheadBy} / 落后 {BehindBy}";
        }
    }

    /// <summary>列表显示名：远程分支去掉 refs/remotes/ 前缀。</summary>
    public string DisplayName => IsRemote
        ? CanonicalName.Length > "refs/remotes/".Length ? CanonicalName.Substring("refs/remotes/".Length) : Name
        : Name;
}
