using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Shared.Services;
using Core.Services;

namespace ChatModule.Helpers;

/// <summary>
/// ★ 2026-10-20：剪贴板图片 → 聊天附件 的可测助手（从 ChatPanel 代码后置抽出，
/// 供 verify-paste-image 在 STA 环境直接验证整条链）。
///
/// 两条拦截路径（互斥不双挂）：
/// ① 命令层（主）：<see cref="CommandManager.AddPreviewExecutedHandler"/> 拦
///    ApplicationCommands.Paste——Ctrl+V 与右键菜单「粘贴」都走这个命令。
///    ⚠ 为何不在 KeyDown 拦 Ctrl+V：CommandManager 在 PreProcessInput 阶段就把
///    手势翻译成命令并**先于 KeyDown** 执行，KeyDown 拦截永远慢一步（线上两连败）。
/// ② <see cref="DataObject.AddPastingHandler"/>（兜底）：拦直接调用 TextBox.Paste()。
///
/// 可测性：剪贴板读取器可注入（<paramref name="clipboardReader"/>），默认读 OS 剪贴板
/// （带占用重试）；解码逻辑独立成 <see cref="TryDecodeImage"/>，可用内存 DataObject 直接测。
/// </summary>
public static class ClipboardImagePaste
{
    /// <summary>
    /// 给输入框挂粘贴图片拦截。
    /// </summary>
    /// <param name="input">输入框（ChatPanel 的 ChatInputTextBox）。</param>
    /// <param name="onImagePath">图片已存为文件后的回调（VM.AddFiles）。</param>
    /// <param name="clipboardReader">剪贴板读取器（测试注入内存 DataObject；null = OS 剪贴板+重试）。</param>
    public static void AttachPasteInterceptor(
        TextBox input,
        Action<string> onImagePath,
        Func<System.Windows.IDataObject?>? clipboardReader = null)
    {
        if (input == null || onImagePath == null) return;

        void OnPreviewExecute(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Command != ApplicationCommands.Paste) return;

            var imagePath = TrySaveClipboardImage(clipboardReader);
            if (imagePath == null) return;   // 无图片 → 放行正常文本粘贴
            onImagePath(imagePath);
            e.Handled = true;                // 阻止 TextBox 执行粘贴（图片已进附件区）
        }

        void OnPasting(object sender, DataObjectPastingEventArgs e)
        {
            var imagePath = TrySaveClipboardImage(clipboardReader);
            if (imagePath == null) return;
            onImagePath(imagePath);
            e.CancelCommand();
        }

        CommandManager.AddPreviewExecutedHandler(input, OnPreviewExecute);
        DataObject.AddPastingHandler(input, OnPasting);
    }

    /// <summary>
    /// 把剪贴板里的图片保存为 PNG，返回文件路径；无图片或失败返回 null。
    /// 落点：{bin}/TestStudio/ChatAttachments/paste_yyyyMMdd_HHmmss_fff.png。
    ///
    /// 格式兼容（线上两连败的教训，逐级兜底）：
    /// ① 标准位图（CF_BITMAP）；
    /// ② **全格式扫描**：截图工具（微信/QQ/Snipaste/系统截图）只放 "PNG"/"image/png"
    ///    等自定义格式，且各工具命名不一——对每个返回 MemoryStream 的格式都尝试
    ///    BitmapFrame 解码，解出即用（不再枚举白名单，杜绝「又是一种新格式」）；
    /// ③ 剪贴板被占用（ExternalException 0x800401D0）时**短重试**再放弃——
    ///    线上复现：本机常有进程占着剪贴板，单次读取失败 = 粘贴无反应。
    /// </summary>
    public static string? TrySaveClipboardImage(Func<System.Windows.IDataObject?>? clipboardReader = null)
    {
        const int MaxAttempts = 4;

        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                var data = clipboardReader != null ? clipboardReader() : Clipboard.GetDataObject();
                if (data == null) return null;

                LogService.Instance.AddLog("ClipboardImagePaste",
                    $"粘贴拦截：剪贴板格式 [{string.Join(", ", SafeFormats(data))}]", "notice");

                var image = TryDecodeImage(data);
                if (image == null)
                {
                    LogService.Instance.AddLog("ClipboardImagePaste",
                        "剪贴板中未找到可解码的图片", "warning");
                    return null;
                }

                var dir = Path.Combine(Core.Services.DataRoot.Resolve(), "ChatAttachments");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"paste_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var fs = new FileStream(path, FileMode.Create);
                encoder.Save(fs);
                LogService.Instance.AddLog("ClipboardImagePaste",
                    $"剪贴板图片已存为附件: {path}（{image.PixelWidth}x{image.PixelHeight}）", "step");
                return path;
            }
            catch (Exception ex) when (attempt < MaxAttempts)
            {
                // 剪贴板被其他进程占用（CLIPBRD_E_CANT_OPEN 等）：立即重试，不做同步退避。
                // ★ 2026-11-15（P0）：本方法跑在 UI 线程的粘贴事件处理器里，原先按次数
                //   线性休眠最多累计约 480ms，用户看到的就是「按 Ctrl+V 界面卡一下」。
                //   剪贴板占用通常是瞬时的，连续重试即可；不改成 async 是为了保持同步签名
                //   （两处事件处理器与 verify-paste-image 契约都依赖它）。
                LogService.Instance.AddLog("ClipboardImagePaste",
                    $"剪贴板读取失败，第 {attempt}/{MaxAttempts - 1} 次重试（{ex.GetType().Name}）", "warning");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ClipboardImagePaste",
                    $"读取剪贴板图片失败: {ex.GetType().Name}: {ex.Message}", "warning");
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// 从任意 IDataObject 解码图片：标准位图 → 全格式 MemoryStream 扫描。
    /// 返回 null 表示没有可解码的图片（绝不抛）。
    /// </summary>
    public static BitmapFrame? TryDecodeImage(System.Windows.IDataObject data)
    {
        if (data == null) return null;

        // ① 标准位图（OS 剪贴板与内存 DataObject 都能按 Bitmap 取出 BitmapSource）
        try
        {
            if (data.GetDataPresent(DataFormats.Bitmap)
                && data.GetData(DataFormats.Bitmap) is BitmapSource bmp)
            {
                return BitmapFrame.Create(bmp);
            }
        }
        catch { /* 继续尝试其他格式 */ }

        // ② 全格式扫描：任何能按 MemoryStream 取出并解码成位图的格式都算
        string[] formats;
        try { formats = data.GetFormats(); }
        catch { return null; }

        foreach (var fmt in formats)
        {
            try
            {
                if (data.GetData(fmt) is not MemoryStream ms || ms.Length == 0) continue;
                ms.Position = 0;
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                if (frame.PixelWidth > 0 && frame.PixelHeight > 0)
                {
                    LogService.Instance.AddLog("ClipboardImagePaste",
                        $"图片解码成功（格式: {fmt}, {frame.PixelWidth}x{frame.PixelHeight}）", "step");
                    return frame;
                }
            }
            catch { /* 该格式不是图片数据，试下一个 */ }
        }
        return null;
    }

    private static string[] SafeFormats(System.Windows.IDataObject data)
    {
        try { return data.GetFormats(); }
        catch { return Array.Empty<string>(); }
    }
}
