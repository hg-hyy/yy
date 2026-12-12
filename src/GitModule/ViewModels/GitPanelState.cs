namespace GitModule.ViewModels;

public enum GitPanelState
{
    /// <summary>没有打开仓库：显示引导。</summary>
    NoRepository,

    /// <summary>仓库已打开但状态读取失败（损坏、权限不足等）：显示错误和重试，不显示可能过期的列表。</summary>
    RepositoryError,

    /// <summary>仓库已打开且没有任何更改。</summary>
    Clean,

    /// <summary>有更改（或合并进行中），显示提交框和文件列表。</summary>
    HasChanges
}
