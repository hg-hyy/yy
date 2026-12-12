namespace GitModule.Models;

/// <summary>
/// Diff 一侧的文件内容。<see cref="Content"/> 已是可展示文本（UTF-8 解码，失败时按 Latin-1 兜底并置 <see cref="IsBinary"/>）。
/// 文件在该版本中不存在时 <see cref="Exists"/> 为 false，<see cref="Content"/> 为空字符串。
/// </summary>
public sealed record GitFileContent(
    string? Path,
    bool Exists,
    string Content,
    bool IsBinary,
    long SizeBytes)
{
    public static readonly GitFileContent Missing = new(null, false, string.Empty, false, 0);

    /// <summary>界面标签：如 "HEAD"、"Index"、"工作区"、"提交 a1b2c3d"。</summary>
    public string Label { get; init; } = string.Empty;
}

/// <summary>
/// 一次差异读取结果。左右内容严格对应请求声明的比较基准；
/// 二进制、超大文件或读取失败时不伪装成文本 Diff，而是给出 <see cref="Notice"/> 或 <see cref="ErrorMessage"/>。
/// </summary>
public sealed record GitDiffResult(
    GitDiffRequest Request,
    GitFileContent Left,
    GitFileContent Right,
    string Language,
    string LeftLabel,
    string RightLabel,
    string? Notice,
    string? ErrorMessage)
{
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>是否可以直接渲染双栏文本 Diff。</summary>
    public bool CanRenderTextDiff => !HasError
        && string.IsNullOrEmpty(Notice)
        && !Left.IsBinary
        && !Right.IsBinary;
}
