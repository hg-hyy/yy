namespace GitModule.Models;

/// <summary>
/// 单个文件的变化。暂存状态(HEAD→Index)和工作区状态(Index→Worktree)相互独立，
/// 同一文件可以同时有已暂存修改和未暂存修改。路径统一使用 Git 风格的 '/' 分隔、相对仓库根目录。
/// </summary>
/// <param name="Path">当前路径（重命名时为新路径）。</param>
/// <param name="StagedOldPath">暂存区重命名的旧路径，非重命名为 null。</param>
/// <param name="UnstagedOldPath">工作区重命名的旧路径，非重命名为 null。</param>
public sealed record GitFileChange(
    string Path,
    string? StagedOldPath,
    string? UnstagedOldPath,
    GitChangeKind StagedKind,
    GitChangeKind UnstagedKind,
    bool IsConflicted)
{
    public bool HasStagedChange => StagedKind != GitChangeKind.None;

    public bool HasUnstagedChange => UnstagedKind != GitChangeKind.None;

    public string FileName
    {
        get
        {
            var i = Path.LastIndexOf('/');
            return i < 0 ? Path : Path.Substring(i + 1);
        }
    }

    /// <summary>所在目录（相对仓库根），根目录下的文件为空字符串。</summary>
    public string DirectoryPath
    {
        get
        {
            var i = Path.LastIndexOf('/');
            return i < 0 ? string.Empty : Path.Substring(0, i);
        }
    }
}
