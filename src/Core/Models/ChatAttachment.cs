namespace Core.Models;

/// <summary>
/// ★ 2026-10-21：聊天气泡里的附件（截图 / 拖进来的文件）。
/// 为什么单独一个模型：旧的实现把附件拼进 <see cref="ChatItem.Content"/> 的文本
/// （"[附件]: paste_x.png"），而 <see cref="ChatItem.ContainsMarkdown"/> 因为串里有
/// "[" 判定为 Markdown → 用户气泡切到 MarkdownViewer → markdig 把
/// "[附件]: xxx" 当作**链接引用定义**吞掉 → 气泡里什么都看不见（纯图片消息时
/// 整条气泡直接为空）。附件必须走独立通道，不能混进正文。
/// </summary>
public class ChatAttachment
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    /// <summary>是否按图片渲染（决定气泡里显示缩略图还是文件标签）。</summary>
    public bool IsImage { get; set; }

    private static readonly HashSet<string> ImageExts =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };

    /// <summary>按扩展名判定是否图片（与 <c>ChatPanelViewModel.PrepareMultimodalPrompt</c> 同一份集合的唯一真源）。</summary>
    public static bool IsImageFile(string? path)
        => !string.IsNullOrWhiteSpace(path) && ImageExts.Contains(Path.GetExtension(path));

    public static ChatAttachment From(string path)
        => new() { FilePath = path, FileName = Path.GetFileName(path), IsImage = IsImageFile(path) };
}
