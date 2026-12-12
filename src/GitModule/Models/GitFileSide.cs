namespace GitModule.Models;

/// <summary>文件在 UI 中所处的区域。同一文件可以同时出现在 Staged 和 Unstaged 两个区域。</summary>
public enum GitFileSide
{
    Staged,
    Unstaged,
    Conflict
}
