using GitModule.Models;

namespace GitModule.ViewModels;

internal static class GitDisplay
{
    public static string BranchText(GitStatusSnapshot? s)
    {
        if (s is null) return string.Empty;
        if (s.IsDetachedHead)
            return $"HEAD 游离 ({(string.IsNullOrEmpty(s.HeadSha) ? "无提交" : s.HeadSha.Substring(0, 7))})";
        if (s.IsUnborn)
            return $"{s.BranchName}（尚无提交）";
        return s.BranchName ?? string.Empty;
    }
}
