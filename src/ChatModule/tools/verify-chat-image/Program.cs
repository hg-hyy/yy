using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ChatModule.ViewModels;
using Core.Models;
using Markdig;

// ─────────────────────────────────────────────────────────────────────────────
// verify-chat-image —— 「chat 发图片 / 看图片」三个线上问题的回归
//
// 用户报障（2026-10-21）：
//   ① 截图发送后消息中看不到；
//   ② 只有图片无法发送；
//   ③ AI 已经识别图片，但是服务异常 400。
//
// 根因：
//   ①② 是**同一个缺陷的两面**：
//       (a) 附件被拼成文本 "[附件]: paste_x.png" 追加进 ChatItem.Content，
//           而 ChatItem.ContainsMarkdown 判断 Markdown 的依据里含 "[" → 命中 →
//           用户气泡从 TextBox 切到 MarkdownViewer → markdig 把 "[附件]: xxx"
//           当成**链接引用定义**（link reference definition）整段吞掉 →
//           有文字的消息只剩正文、纯图片的消息整条气泡为空 = ①。
//       (b) SendChatCommand 的 CanExecute 只认 ChatText 非空 → 只贴一张截图时
//           发送按钮恒为禁用 = ②。
//   ③ 需要线上取证（verify-multimodal 抓包），本 harness 守护改动的正确性。
//
// 反向验证（手工）：把 SendChatCommand 的 CanExecute 改回只判 ChatText → I5 立刻 FAIL。
//
// I9 是 2026-11-04 的新一组：拖进来的 docx/pdf/xlsx 以前既不读也不报错，落进空 else 被静默丢掉
// → 用户看到气泡上有文件名，AI 却回「请提供需求文档的内容或路径」。现在分派表在
// AttachmentPromptBuilder（四类出口：正文内联 / 抽不出来说明原因+给路径 / 老格式点名另存为 /
// 不认识也交代），VM 只剩薄委托 —— I9i 那条「零静默丢弃」是这组的根。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;
void Check(string name, bool ok, string? detail = null)
{
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(ok || detail == null ? "" : $"  [{detail}]")}");
    if (ok) pass++; else fail++;
}

string repoRoot;
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "TestStudio.slnx"))) d = d.Parent;
    if (d == null) { Console.WriteLine("FAIL  找不到仓库根"); return 1; }
    repoRoot = d.FullName;
}
string vm = File.ReadAllText(Path.Combine(repoRoot, "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs"));
string xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "ChatModule", "Views", "ChatPanel.xaml"));

// ── I1 附件模型：图片扩展名判定（气泡缩略图与发图共用同一份集合）─────────────
Check("I1a ChatAttachment.IsImageFile 覆盖截图/图片常用格式",
    new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" }.All(e => ChatAttachment.IsImageFile("C:/x/a" + e))
    && new[] { ".py", ".txt", ".md", ".json", ".cs", "" }.All(e => !ChatAttachment.IsImageFile("C:/x/a" + e))
    && !ChatAttachment.IsImageFile(null!) && !ChatAttachment.IsImageFile("") && !ChatAttachment.IsImageFile("   "),
    "扩展名集合与旧 ImageExts 不一致");

Check("I1b ChatAttachment.From 带上文件名与 IsImage",
    ChatAttachment.From("C:/tmp/paste_20261021_093327_292.png") is { FileName: "paste_20261021_093327_292.png", IsImage: true }
    && !ChatAttachment.From("C:/tmp/hello.py").IsImage,
    "From 未正确填充 FileName / IsImage");

// ── I2 ChatItem.Attachments：附件承载通道 ───────────────────────────────────
{
    var item = new ChatItem { Role = "User", Content = "这段代码什么意思？" };
    Check("I2a 没有附件时 HasAttachments=False", !item.HasAttachments);

    item.Attachments = new System.Collections.ObjectModel.ObservableCollection<ChatAttachment>
    {
        ChatAttachment.From("C:/tmp/a.png"),
        ChatAttachment.From("C:/tmp/b.py"),
    };
    Check("I2b 赋附件后 HasAttachments=True 且集合内容正确",
        item.HasAttachments && item.Attachments.Count == 2 && item.Attachments[0].IsImage && !item.Attachments[1].IsImage);

    // 集合实例必须保持稳定（XAML 绑定与 CollectionChanged 订阅挂在原实例上）
    var instance = item.Attachments;
    item.Attachments = [ChatAttachment.From("C:/tmp/c.png")];
    Check("I2c 重新赋值保持同一集合实例（不停掉 XAML 绑定）",
        ReferenceEquals(instance, item.Attachments) && item.Attachments.Count == 1);

    Check("I2d 附件不污染正文 Content（气泡正文仍是纯用户文本）",
        item.Content == "这段代码什么意思？", item.Content);
}

// ── I3 ★ 核心回归：旧写法 "[附件]: xxx" 必然被 markdig 吞掉 ──────────────────
{
    // 这是线上「截图发送后消息中看不到」的直接物证：markdig 把方括号链接引用定义
    // 解析成空。不管 UI 怎么摆，只要把附件拼进正文，它就一定不显示。
    string html = Markdown.ToHtml("[附件]: paste_20261021_093327_292.png").Trim();
    Check("I3a 旧写法（正文拼 \"[附件]: xxx\"）经 MarkdownViewer 渲染后为空 = 用户什么都看不到",
        string.IsNullOrWhiteSpace(html.Replace("<p>", "").Replace("</p>", "")),
        $"markdig 产出: <{html}>");

    // 纯图片消息（用户没打字，正文只有附件行）——整条气泡会渲染成空
    string html2 = Markdown.ToHtml("[附件]: paste_20261021_093327_292.png").Trim();
    Check("I3b 纯图片消息（正文只有附件行）渲染后整条为空 = 气泡直接消失",
        !html2.Contains("附件") && !html2.Contains("paste_"),
        $"markdig 产出: <{html2}>");

    // 文字 + 附件：文字活着、附件行被吞（用户只看见问题，看不见自己发了图）
    string html3 = Markdown.ToHtml("这段代码什么意思？\n\n[附件]: paste_20261021_093327_292.png").Trim();
    Check("I3b2 文字+附件混合时：正文在、附件行被吞 = 用户看不到自己发的图",
        html3.Contains("这段代码什么意思") && !html3.Contains("附件") && !html3.Contains("paste_"),
        $"markdig 产出: <{html3}>");

    // 修复后的承载方式：附件走独立通道，正文不再出现会被吞的标记
    Check("I3c 源码里已不再把附件拼进正文（无 \"[附件]: \" 拼接）",
        !vm.Contains("\"[附件]: \""), "ChatPanelViewModel 仍在拼 [附件] 文本");
}

// ── I4 XAML：附件条（缩略图 / 文件标签）已接进用户气泡 ──────────────────────
Check("I4a UserMessageTemplate 里有绑定 Attachments 的附件条",
    xaml.Contains("ItemsSource=\"{Binding Attachments}\"")
    && xaml.Contains("ItemTemplate=\"{StaticResource UserAttachmentTemplate}\"")
    && xaml.Contains("<DataTrigger Binding=\"{Binding HasAttachments}\" Value=\"True\">"),
    "附件条未接到 Attachments");

Check("I4b UserAttachmentTemplate 区分图片（缩略图）与非图片（文件标签）",
    xaml.Contains("<DataTemplate x:Key=\"UserAttachmentTemplate\"")
    && xaml.Contains("<Setter TargetName=\"ImagePart\" Property=\"Visibility\" Value=\"Collapsed\" />")
    && xaml.Contains("<Setter TargetName=\"FilePart\" Property=\"Visibility\" Value=\"Collapsed\" />"),
    "附件模板缺少 IsImage 分支");

// ★ 2026-11-15（P0）：等价不变式升级 —— 绑定源仍必须是 FilePath，
//   但现在要经过按显示尺寸解码的缩略图转换器（旧写法全尺寸解码会占满 UI 线程）。
Check("I4c 缩略图绑文件路径并经缩略图转换器（把截图真正画出来）",
    xaml.Contains("Source=\"{Binding FilePath") && xaml.Contains("AttachmentThumbnailConverter"),
    "缩略图未绑 FilePath 或未走按尺寸解码");

// ── I5 发送按钮：只有图片也必须能发 ────────────────────────────────────────
Check("I5a SendChatCommand 的 CanExecute 允许「有附件但没打字」",
    vm.Contains("(!string.IsNullOrWhiteSpace(ChatText) || UploadedFiles.Count > 0)"),
    "CanExecute 仍只认 ChatText");

Check("I5b CanExecute 的变化由 HasUploadedFiles 触发（ObservesProperty）",
    vm.Contains(".ObservesProperty(() => HasUploadedFiles)"),
    "缺 HasUploadedFiles 的属性观察——粘贴图片后按钮不会刷新可用性");

// ── I6 服务异常诊断：400 必须带服务端原文 ─────────────────────────────────
{
    var t = typeof(ChatModule.ViewModels.ChatPanelViewModel).GetMethod("DescribeServiceError",
        BindingFlags.NonPublic | BindingFlags.Static);
    Check("I6a DescribeServiceError 存在（私有静态）", t != null);

    if (t != null)
    {
        var plain = t.Invoke(null, new object?[] { new InvalidOperationException("boom") }) as string;
        Check("I6b 普通异常直接透传 Message", plain == "boom", plain);

        var inner = new AggregateException(new InvalidOperationException("root cause"));
        var wrapped = t.Invoke(null, new object?[] { inner }) as string;
        Check("I6c 聚合异常也能给出可读信息", !string.IsNullOrWhiteSpace(wrapped), wrapped);
    }
    Check("I6d 诊断实现对 ClientResultException 特判（抠服务端响应体）",
        vm.Contains("System.ClientModel.ClientResultException")
        && vm.Contains("GetRawResponse()"),
        "未处理 ClientResultException —— 400 的原因拿不到");
}

// ── I7 图片降级重试（400 不再让整轮对话死掉）──────────────────────────────
Check("I7a 带图发送失败会自动去掉图片重试一次",
    vm.Contains("if (!ok && imagePaths.Count > 0")
    && vm.Contains("Array.Empty<string>()"),
    "缺少降级重试分支");

Check("I7b SendStreaming/SendNormal 返回是否成功（上层据此降级）",
    vm.Contains("private async Task<bool> SendStreamingAsync")
    && vm.Contains("private async Task<bool> SendNormalAsync"),
    "发送方法未返回成功标志");

// ── I9 ★ 拖进来的文档必须真的送到模型（2026-11-04 用户报障：拖需求 docx 让 AI 出测试方案，
//        AI 回「请提供需求文档的内容或路径」）────────────────────────────────
//
// 旧实现的 PrepareMultimodalPrompt 只认两类：纯文本白名单（.txt/.md/.json/.py/.cs/.js）与图片。
// .docx/.pdf/.xlsx 既不读也不报错，落进空 else **静默丢掉** —— 气泡上文件名明明在，
// 模型收到的却只有用户那句话，于是只能反问用户要内容。
// 分派表现为抽成 AttachmentPromptBuilder（脱离 WPF/DI 可单测），下面用**真文件**实测四类出口。
static UploadedFileModel Att(string p) => new() { FilePath = p, FileName = Path.GetFileName(p) };

string attDir = Path.Combine(Path.GetTempPath(), "verify-chat-image-att");
Directory.CreateDirectory(attDir);
try
{
    // 真 docx：zip 里放一个 word/document.xml（抽取器只认这个成员）
    string docxPath = Path.Combine(attDir, "登录需求.docx");
    {
        const string wNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        string xml = $"<w:document xmlns:w=\"{wNs}\"><w:body>"
            + "<w:p><w:r><w:t>用户连续三次密码错误必须锁定账号十分钟</w:t></w:r></w:p>"
            + "<w:p><w:r><w:t>锁定期间登录按钮置灰并提示剩余秒数</w:t></w:r></w:p>"
            + "</w:body></w:document>";
        using var fs = File.Create(docxPath);
        using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);
        using var w = new StreamWriter(zip.CreateEntry("word/document.xml").Open());
        w.Write(xml);
    }

    string mdPath = Path.Combine(attDir, "接口说明.md");
    File.WriteAllText(mdPath, "# 下单接口\n必填字段：userId、skuId、count");

    string bigMdPath = Path.Combine(attDir, "超长需求.md");
    File.WriteAllText(bigMdPath, new string('字', AttachmentPromptBuilder.MaxInlineChars + 5_000));

    string brokenPdf = Path.Combine(attDir, "扫描版.pdf");
    File.WriteAllText(brokenPdf, "%PDF-1.4 这不是一个真正的 pdf\n");

    string legacyDoc = Path.Combine(attDir, "老文档.doc");
    File.WriteAllBytes(legacyDoc, [1, 2, 3, 4, 5]);

    string zipPath = Path.Combine(attDir, "附件包.zip");
    File.WriteAllText(zipPath, "dummy");

    var pngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    string pngPath = Path.Combine(attDir, "截图.png");
    File.WriteAllBytes(pngPath, pngBytes);

    var r1 = await AttachmentPromptBuilder.BuildAsync("帮我出测试方案", [Att(docxPath)], false);
    Check("I9a docx 抽出正文并内联（不再静默丢）",
        r1.Prompt.Contains("用户连续三次密码错误必须锁定账号十分钟")
        && r1.Prompt.Contains("[文件: 登录需求.docx]")
        && r1.Unread.Count == 0 && r1.Images.Count == 0,
        r1.Prompt);

    var r2 = await AttachmentPromptBuilder.BuildAsync("看这个", [Att(mdPath)], false);
    Check("I9b 纯文本类（.md）行为不变：正文原样内联",
        r2.Prompt.Contains("必填字段：userId、skuId、count") && r2.Unread.Count == 0, r2.Prompt);

    var r3 = await AttachmentPromptBuilder.BuildAsync("看这个", [Att(bigMdPath)], false);
    Check("I9c 超长正文截断到上限并说明还有后续（否则一次请求挤爆上下文）",
        r3.Prompt.Contains("此处只送到") && !r3.Prompt.Contains(new string('字', AttachmentPromptBuilder.MaxInlineChars + 1)),
        $"len={r3.Prompt.Length}");

    var r4 = await AttachmentPromptBuilder.BuildAsync("看这个", [Att(brokenPdf)], false);
    Check("I9d 抽不出正文的文档：交代原因 + 给出本地路径，不许默默消失",
        r4.Prompt.Contains("未能读出正文") && r4.Prompt.Contains(brokenPdf)
        && r4.Unread.Contains("扫描版.pdf"), r4.Prompt);

    var r5 = await AttachmentPromptBuilder.BuildAsync("看这个", [Att(legacyDoc)], false);
    Check("I9e 97-2003 老格式（.doc/.ppt）点名「另存为」，不落到未知分支",
        r5.Prompt.Contains("暂不支持") && r5.Prompt.Contains("另存为"), r5.Prompt);

    var r6 = await AttachmentPromptBuilder.BuildAsync("看这个", [Att(zipPath)], false);
    Check("I9f 完全不认识的类型：至少把文件名与路径交给模型",
        r6.Prompt.Contains("附件包.zip") && r6.Prompt.Contains(zipPath)
        && r6.Unread.Contains("附件包.zip"), r6.Prompt);

    var r7 = await AttachmentPromptBuilder.BuildAsync("图里是什么", [Att(pngPath)], false);
    Check("I9g 图片走多模态通道（进 Images，不进正文文本）",
        r7.Images.Count == 1 && r7.Images[0] == pngPath && !r7.Prompt.Contains("[文件: 截图.png]"), r7.Prompt);

    var r8 = await AttachmentPromptBuilder.BuildAsync("图里是什么", [Att(pngPath)], true);
    Check("I9h GLM（端点不收图片）→ 图片降级为文字说明并计入 SkippedImageCount",
        r8.Images.Count == 0 && r8.SkippedImageCount == 1
        && r8.Prompt.Contains("GLM") && r8.Prompt.Contains("截图.png"), r8.Prompt);

    var mixed = await AttachmentPromptBuilder.BuildAsync("一起看",
        [Att(docxPath), Att(mdPath), Att(brokenPdf), Att(zipPath), Att(pngPath)], false);
    Check("I9i ★ 混合附件零静默丢弃：每个非图片附件的文件名都必须出现在送出去的 prompt 里",
        new[] { "登录需求.docx", "接口说明.md", "扫描版.pdf", "附件包.zip" }
            .All(n => mixed.Prompt.Contains(n))
        && mixed.Images.Count == 1,
        "有附件没被交代");

    var empty = await AttachmentPromptBuilder.BuildAsync("纯文字", [], false);
    Check("I9j 无附件时正文一字不改（不掺「附件上下文」标题）",
        empty.Prompt == "纯文字" && empty.Images.Count == 0 && empty.Unread.Count == 0, empty.Prompt);

    string builder = File.ReadAllText(Path.Combine(repoRoot, "src", "ChatModule", "ViewModels", "AttachmentPromptBuilder.cs"));
    Check("I9k 分派表只在 builder 一处；VM 已改成薄委托（防止分支又被加回 VM）",
        vm.Contains("AttachmentPromptBuilder.BuildAsync(")
        && !vm.Contains("--- 附件上下文 ---")
        && builder.Contains("IsDocumentExt(ext)") && builder.Contains("SosTextExtractor.Extract("),
        "VM 里还留着附件分派逻辑");
}
finally
{
    try { Directory.Delete(attDir, true); } catch { }
}

// ── I8 ★ 真实渲染：附件条不许遮住消息时间（布局回归）────────────────────────
//
// 2026-10-21 用户报障「用户消息时间被缩略图遮住了」：附件条被直接塞进 UserMessageTemplate
// 那个只有单格的 Grid，和「时间 + 正文」落在同一格 → 互相叠放。
// 这类缺陷静态看 XAML 完全看不出来，只能真渲染后比对几何位置。
void RunLayoutProbe()
{
    var imgDir = Path.Combine(repoRoot, "src", "TestStudio", "bin", "Debug",
        "net10.0-windows10.0.19041.0", "TestStudio", "PastedImages");
    bool forceProbe = Environment.GetEnvironmentVariable("VERIFY_CHAT_IMAGE_FORCE_PROBE") == "1";
    string? png = forceProbe
        ? null
        : Directory.Exists(imgDir)
            ? Directory.GetFiles(imgDir, "*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
            : null;
    if (png == null)
    {
        // ★ 2026-11-15：布局探针只关心「有张图可渲染」，不该依赖真机 bin 里
        //   用户恰好贴过截图。没有素材就自己画一张 64×48 的 PNG，环境无关。
        try
        {
            string probe = Path.Combine(Path.GetTempPath(), "verify-chat-image-probe.png");
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawRectangle(Brushes.CornflowerBlue, null, new Rect(0, 0, 64, 48));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                64, 48, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = File.Create(probe)) encoder.Save(fs);
            png = probe;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  FAIL  I8a 探针图片生成失败: {ex.Message}"); fail++; return;
        }
    }

    var imgPath = png;
    var item = new ChatItem { Role = "User", Content = "这段代码什么意思？", Time = new DateTime(2026, 10, 21, 9, 33, 43) };
    item.Attachments = new System.Collections.ObjectModel.ObservableCollection<ChatAttachment>
    {
        ChatAttachment.From(imgPath),
        ChatAttachment.From(Path.ChangeExtension(imgPath, ".py")),
    };

    // ChatPanel 需要 Prism DI 才能 new（ViewModelLocator.AutoWireViewModel 会抛），
    // 所以改成「取真实 XAML 里的模板片段 + 自建 ResourceDictionary」渲染：
    // 完全等价于产品里那份 DataTemplate，只是不依赖容器。
    string xamlText = File.ReadAllText(Path.Combine(repoRoot, "src", "ChatModule", "Views", "ChatPanel.xaml"));
    string attachTpl = ExtractElement(xamlText, "<DataTemplate x:Key=\"UserAttachmentTemplate\"");
    string userTpl = ExtractElement(xamlText, "<DataTemplate x:Key=\"UserMessageTemplate\"");
    Check("I8a 能从真实 ChatPanel.xaml 抽出两个模板", attachTpl.Length > 0 && userTpl.Length > 0,
        $"attachTpl={attachTpl.Length}B userTpl={userTpl.Length}B");

    string xmlns = string.Join(" ", Regex.Matches(xamlText.Substring(0, xamlText.IndexOf('>')), "xmlns:[a-z]+=\"[^\"]*\"")
        .Select(m => QualifyClrNamespace(m.Value)));
    bool hasMcIgnorable = xamlText.Contains("mc:Ignorable");
    string doc =
        "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " + xmlns
        + (hasMcIgnorable ? " mc:Ignorable=\"d\"" : "") + ">" +
        // ★ 2026-11-15：补齐模板实际引用的资源。旧探针只放了 VmProxy，
        //   BooleanToVisibilityConverter 在模板应用时按 StaticResource 解析不到 ⇒
        //   I8 布局探针一直报 StaticResourceHolder 异常（既有破损，与本次改动无关）。
        "<helpers:BindingProxy x:Key=\"VmProxy\" />" +
        "<BooleanToVisibilityConverter x:Key=\"BooleanToVisibilityConverter\" />" +
        "<conv:AttachmentThumbnailConverter x:Key=\"AttachmentThumbnailConverter\" />" +
        attachTpl + userTpl +
        "</ResourceDictionary>";

    var dict = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(doc);
    var template = dict["UserMessageTemplate"] as DataTemplate;
    Check("I8b 真实模板可被 XamlReader 解析并渲染", template != null);
    if (template == null) return;

    var host = new ContentControl { Content = item, ContentTemplate = template };
    host.Measure(new Size(600, 2000));
    host.Arrange(new Rect(0, 0, 600, host.DesiredSize.Height));
    host.UpdateLayout();

    T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t && t.Name == name) return t;
            var r = Find<T>(child, name);
            if (r != null) return r;
        }
        return null;
    }

    var timeText = Find<System.Windows.Controls.TextBox>(host, "TimeText");
    var attach = Find<System.Windows.Controls.ItemsControl>(host, "Attachments");
    Check("I8c 渲染后能找到时间文本与附件条", timeText != null && attach != null,
        timeText == null ? "没找到 TimeText" : "没找到 Attachments");
    if (timeText == null || attach == null) return;

    var pTime = timeText.TranslatePoint(new Point(0, 0), host);
    var pAttach = attach.TranslatePoint(new Point(0, 0), host);

    // 附件条必须在时间文本**上方且不重叠**：attach 底部 ≤ time 顶部。
    // 注意不能加 IsVisible —— 离屏 Measure/Arrange 的 IsVisible 恒为 false，
    // 只能用「实际布局尺寸 > 0」判断元素真的参与了布局。
    bool noOverlap = attach.ActualHeight > 0 && timeText.ActualHeight > 0
        && pAttach.Y + attach.ActualHeight <= pTime.Y + 0.5;
    Check("I8d 附件条在时间文本上方且不重叠（时间不被缩略图遮住）", noOverlap,
        $"附件条 y={pAttach.Y:F1} h={attach.ActualHeight:F1} 底部={pAttach.Y + attach.ActualHeight:F1}；" +
        $"时间 y={pTime.Y:F1} h={timeText.ActualHeight:F1}（应满足 附件底部 ≤ 时间顶部）");

    // 反向守护：两个矩框不得相交（含垂直方向的重叠都算）
    var attachRect = new Rect(pAttach, new Size(attach.ActualWidth, attach.ActualHeight));
    var timeRect = new Rect(pTime, new Size(timeText.ActualWidth, timeText.ActualHeight));
    Check("I8d2 附件矩形与时间矩形不相交", !attachRect.IntersectsWith(timeRect),
        $"附件={attachRect} 时间={timeRect}");

    Check("I8e 附件条高度 > 0（缩略图真的渲染出来了）", attach.ActualHeight > 10,
        $"附件条高度={attach.ActualHeight:F1}");
}

/// <summary>
/// 给「不带 assembly 的 clr-namespace 映射」补上程序集名。
///
/// <para>★ 2026-12-02：ChatPanel.xaml 里的 <c>xmlns:chat="clr-namespace:ChatModule.Helpers"</c>
/// 故意不带 <c>assembly=</c>（同项目 XAML 不需要）。探针把这段 xmlns 原样搬进自己新建的
/// ResourceDictionary，解析上下文就变成了 verify-chat-image 这个程序集 ⇒
/// <c>chat:MarkdownFontScale.Scale</c> 解析不到，I8 直接抛「无法设置未知成员」。
/// 这类映射按"哪个程序集里真的存在这个命名空间"补全，不写死程序集名
/// （写死会在拆分/改名后悄悄失效）。</para>
/// </summary>
static string QualifyClrNamespace(string xmlnsAttr)
{
    var m = Regex.Match(xmlnsAttr, "^xmlns:[A-Za-z0-9_]+=\"clr-namespace:([^\";]+)\"$");
    if (!m.Success) return xmlnsAttr;          // 非 clr-namespace，或本来就带 assembly=

    string ns = m.Groups[1].Value;
    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
    {
        if (asm.IsDynamic) continue;
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).ToArray()!; }
        catch { continue; }

        if (types.Any(t => t is not null && t.Namespace == ns))
            return xmlnsAttr[..^1] + ";assembly=" + asm.GetName().Name + "\"";
    }
    return xmlnsAttr;
}

/// <summary>按标签配对从 XML 文本里抠出完整元素（跳过注释；容错属性里的尖括号不可用时返回空）。</summary>
static string ExtractElement(string xml, string startTagPrefix)
{
    try
    {
        int start = xml.IndexOf(startTagPrefix, StringComparison.Ordinal);
        if (start < 0) return "";
        int depth = 0, i = start;
        while (i < xml.Length)
        {
            int lt = xml.IndexOf('<', i);
            if (lt < 0) break;
            if (xml.AsSpan(lt).StartsWith("<!--"))
            {
                int end = xml.IndexOf("-->", lt, StringComparison.Ordinal);
                i = end < 0 ? xml.Length : end + 3;
                continue;
            }
            int gt = xml.IndexOf('>', lt);
            if (gt < 0) break;
            var raw = xml[(lt + 1)..gt];
            // 属性值里的 '>' 不在本项目模板中出现；真出现则放弃（宁可跳过也不误判）
            if (raw.Contains('<')) { i = gt + 1; continue; }
            string tag = raw.Trim();
            bool selfClosing = tag.EndsWith("/");
            if (selfClosing) tag = tag[..^1].Trim();
            bool closing = tag.StartsWith("/");
            if (closing)
            {
                depth--;
                if (depth == 0) return xml[start..(gt + 1)];
            }
            else if (!tag.StartsWith("!") && !tag.StartsWith("?") && !selfClosing)
            {
                depth++;
            }
            i = gt + 1;
        }
    }
    catch { /* 解析失败返回空，由调用方降级 */ }
    return "";
}

var layoutThread = new Thread(() =>
{
    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    try { RunLayoutProbe(); }
    catch (Exception ex)
    {
        var chain = new List<string>();
        for (Exception? e = ex; e != null; e = e.InnerException) chain.Add(e.Message);
        Console.WriteLine($"  FAIL  I8 布局探针异常: {string.Join(" ← ", chain)}");
        fail++;
    }
    finally { try { app.Shutdown(); } catch { } }
});
layoutThread.SetApartmentState(ApartmentState.STA);
layoutThread.Start();
layoutThread.Join();

Console.WriteLine();
Console.WriteLine($"========== 汇总: {pass} PASS / {fail} FAIL ==========");
return fail == 0 ? 0 : 1;
