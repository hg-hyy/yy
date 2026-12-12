namespace GitModule;

public static class GitViewNames
{
    /// <summary>
    /// 源代码管理面板的导航名：
    /// regionManager.RequestNavigate("ExplorerRegion", GitViewNames.GitControl);
    /// </summary>
    public const string GitControl = "GitControlView";

    /// <summary>差异视图（ContentRegion，Monaco 双栏 Diff）。</summary>
    public const string GitDiff = "GitDiffTabsView";

    /// <summary>提交历史视图（ContentRegion）。</summary>
    public const string GitHistory = "GitHistoryView";

    /// <summary>分支管理视图（ContentRegion，阶段 4）。</summary>
    public const string GitBranches = "GitBranchView";
}
