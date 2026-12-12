using System.Text;
using AGUI.Abstractions;
using Agent.Media;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Web;

/// <summary>
/// AG-UI 消息里的**非文本 part**（<c>image</c> / <c>audio</c> / <c>video</c> / <c>document</c>）
/// → 模型能吃的 <see cref="MEAI.AIContent"/>（2026-12-01）。
///
/// <para><b>为什么要有这一层</b>：2026-11 迁官方 SDK 时这些 part 只是被"如实告知"了一句
/// "已忽略"—— 调用方以为模型看见了图，模型其实什么都没收到。真正的修法是把它翻成
/// <c>DataContent</c>（内联 base64）/ <c>UriContent</c>（URL）/ <c>TextContent</c>（纯文本文档），
/// 交给 <c>AgentService.BuildUserMessage</c> 拼进本轮 user 消息。</para>
///
/// <para><b>三条来源，三种结局</b>（<c>source.type</c>）：</para>
/// <list type="bullet">
/// <item><c>data</c>（base64 + mimeType）→ 解码成 <c>DataContent</c>，主路径；</item>
/// <item><c>url</c>（http/https）→ <c>UriContent</c>，字节由模型端点自己去取。
/// 只放行 http/https：<c>file://</c> 等于让远端去读本地文件，<c>data:</c> 走 data 分支；</item>
/// <item><c>file</c>（provider 句柄）→ **无法处理**。句柄只有签发它的 provider 能解（OpenAI file id、
/// Gemini file URI…），我们既不知道当前 provider，也不能去 fetch（规范明写 MUST NOT）。如实告知。</item>
/// </list>
///
/// <para><b>不静默丢弃</b>：凡是没送进模型的东西都会进 <see cref="Result.Notes"/>，
/// 由 <c>BuildContextPrefix</c> 拼进本轮输入告诉模型"你少了什么"。这是本类最重要的不变量 ——
/// 静默丢弃正是上一个版本被修掉的 bug。</para>
///
/// <para><b>★ 2026-12-01 审计：这条不变量原来只对"我们自己的分支"成立，对 SDK 不成立</b>。
/// 实测（<c>AgUiMediaEndToEndTests</c> 里逐条钉住）：<c>Microsoft.Extensions.AI.OpenAI</c>
/// 只把 <c>image/*</c>、<c>audio/wav</c>、<c>audio/mpeg</c>、<c>application/pdf</c> 翻成消息 part，
/// 其余（docx / xlsx / text/csv / octet-stream …）以及**所有非图片的 <c>UriContent</c>**
/// 都是整项静默消失。所以放行前必须过 <see cref="IsDeliverableInline"/> / 图片 URL 白名单，
/// 否则"没送进模型"这件事照样是无声的。</para>
///
/// <para><b>音频口径（2026-12-02 收敛成一条线）</b>：</para>
/// <list type="number">
/// <item>模型能直接吃 wav/mp3 ⇒ 只按 180 秒裁剪（<see cref="AudioTranscoder.TryLimitDuration"/>，
/// 不重编码）；</item>
/// <item>webm/ogg(Opus) ⇒ 解成 16k 单声道 wav（<see cref="AudioTranscoder.TryToWav"/>），同样 180 秒；</item>
/// <item>解不出来 ⇒ **不重试**，把原因与"该怎么办"写进 <see cref="Result.Notes"/>，
/// 由 <c>BuildContextPrefix</c> 告诉模型"这段音频听不到，别编"。</item>
/// </list>
/// <para>降噪 / 静音切除 / 说话人分离**刻意不做**：那是识别模型的前端能力（VAD、降噪就在 ASR 侧），
/// 在 16k 单声道上再套一道粗糙处理只会降低可识别性。</para>
/// </summary>
public static class AgUiMediaMapper
{
    /// <summary>单条 part 解码后的上限（base64 膨胀 4/3，10MB 原文约 13.3MB 传输）。</summary>
    public const int MaxPartBytes = 10 * 1024 * 1024;

    /// <summary>一轮最多投喂几个非文本 part（再多就不是"带张图"，而是"上传了一个数据集"）。</summary>
    public const int MaxParts = 8;

    /// <summary>一轮所有 part 的合计字节上限。</summary>
    public const int MaxTotalBytes = 20 * 1024 * 1024;

    /// <summary>纯文本文档内联进上下文的字符上限（与桌面端 AttachmentPromptBuilder.MaxInlineChars 对齐）。</summary>
    public const int MaxDocumentChars = 60_000;

    /// <summary>
    /// 映射结果：进模型的内容 + 没进模型的说明（两条都必须"有话说"才不为空）。
    /// <para><see cref="PartCount"/> 是**见过的非文本 part 个数**，与 <see cref="Contents"/> 分开：
    /// 模型不吃非文本时全部被筛掉，<c>Contents</c> 为空但客户端确实发了附件 ——
    /// 这时不能判"什么都没发"（400 会说成"text 不能为空"，用户完全看不懂）。
    /// </para>
    /// </summary>
    public sealed record Result(IReadOnlyList<MEAI.AIContent> Contents, IReadOnlyList<string> Notes, int PartCount = 0)
    {
        public static readonly Result Empty = new(Array.Empty<MEAI.AIContent>(), Array.Empty<string>());

        public bool IsEmpty => Contents.Count == 0 && Notes.Count == 0;
    }

    /// <summary>
    /// 把一条 user 消息的 content 翻成模型输入。
    /// </summary>
    /// <param name="content">
    /// 消息正文。<c>AGUIContent</c> 是**只读 union 结构体**（不是 class），所以"没有内容"
    /// 用 <c>default</c> 表示：此时 <c>IsText=false</c>、<c>Count=0</c>，直接返回空结果。
    /// 别写成 <c>AGUIContent?</c> —— <c>Nullable&lt;T&gt;</c> 拿不到 <c>IsText/Count</c> 成员，
    /// 而 <c>is null</c> 会触发 union 的预览特性诊断（CS8652）。
    /// </param>
    /// <param name="acceptsMedia">
    /// 当前 Chat 模型是否接受**非文本 part**。false 时二进制内容一律不送（见 <see cref="SupportsMediaInput"/>），
    /// 但纯文本文档仍然内联 —— 那是文本，任何模型都吃。
    /// </param>
    public static Result Map(AGUIContent content, bool acceptsMedia)
    {
        if (content.IsText || content.Count == 0) return Result.Empty;

        var parts = new List<MEAI.AIContent>();
        var notes = new List<string>();
        long totalBytes = 0;
        int mediaCount = 0, skippedByCapability = 0;

        for (var i = 0; i < content.Count; i++)
        {
            var part = content[i];
            if (part is null) continue;

            // 文本 part 由 AgUiRequest.TextOf 负责拼正文，这里不重复取
            if (part is AGUITextInputContent) continue;

            if (part is not AGUIMediaInputContent media)
            {
                notes.Add($"无法识别的内容类型「{part.Type ?? "?"}」");
                continue;
            }

            mediaCount++;
            if (mediaCount > MaxParts)
            {
                notes.Add($"附带内容超过 {MaxParts} 个，其余已忽略");
                break;
            }

            var kind = media.Type ?? "";
            var label = KindLabel(kind);

            switch (media.Source)
            {
                case AGUIInputContentDataSource data:
                    MapInline(data, kind, label, acceptsMedia, parts, notes,
                        ref totalBytes, ref skippedByCapability);
                    break;

                case AGUIInputContentUrlSource url:
                    MapUrl(url, kind, label, acceptsMedia, parts, notes, ref skippedByCapability);
                    break;

                case AGUIInputContentFileSource file:
                    notes.Add($"{label}以 provider 句柄传递"
                              + (string.IsNullOrWhiteSpace(file.Provider) ? "" : $"（provider={file.Provider}）")
                              + "，本服务无法解析别人的句柄，已忽略");
                    break;

                default:
                    notes.Add($"{label}缺少 source（规范要求 data / url / file 之一），已忽略");
                    break;
            }
        }

        if (skippedByCapability > 0)
        {
            notes.Add($"当前模型（GLM coding 端点）只接受纯文本消息，已跳过 {skippedByCapability} 个图片/音视频/文档内容；"
                      + "要看图请切换到支持视觉的模型");
        }

        return new Result(parts, notes, mediaCount);
    }

    // ── 内联字节 ────────────────────────────────────────────────────────────

    private static void MapInline(AGUIInputContentDataSource data, string kind, string label,
        bool acceptsMedia, List<MEAI.AIContent> parts, List<string> notes,
        ref long totalBytes, ref int skippedByCapability)
    {
        var (bytes, error) = DecodeBase64(data.Value);
        if (error is not null)
        {
            notes.Add($"{label}的 base64 内容无法解码（{error}），已忽略");
            return;
        }

        if (bytes.Length == 0)
        {
            notes.Add($"{label}内容为空，已忽略");
            return;
        }

        var mime = NormalizeMime(data.MimeType);
        if (mime is null) mime = SniffMime(bytes, kind);

        var isAudio = IsAudio(kind, mime);

        // ★ 2026-12-02：单条上限对**非音频**在这里就判。音频要放到裁剪/转码之后再判 ——
        //   6 分钟的 16kHz 单声道 wav 是 11MB，按旧顺序会整条丢掉，其实它只多出 3 分钟。
        if (!isAudio && bytes.Length > MaxPartBytes)
        {
            notes.Add($"{label}超过单条上限 {MaxPartBytes / (1024 * 1024)}MB（实际 {Megabytes(bytes.Length)}MB），已忽略");
            return;
        }

        switch (Family(mime, kind))
        {
            case MediaFamily.Text:
                var text = DecodeText(bytes);
                if (text.Length == 0) { notes.Add($"{label}没有可读文本，已忽略"); return; }
                if (!TryReserve(ref totalBytes, bytes.Length, notes, label)) return;
                if (text.Length > MaxDocumentChars) text = text[..MaxDocumentChars] + "\n…（超出长度上限，已截断）";
                // 纯文本文档转成 TextContent：GLM 之类只吃文本的端点也能用，且比二进制便宜得多
                parts.Add(new MEAI.TextContent($"\n\n【调用方附带的{label}正文（{mime}）】\n{text}\n【{label}结束】"));
                return;

            case MediaFamily.Video:
                notes.Add($"{label}（{mime}）当前链路不支持视频输入，已忽略");
                return;
        }

        var truncated = false;
        var totalSeconds = 0.0;

        if (isAudio)
        {
            var native = NormalizeAudioMime(mime);

            if (native is not null)
            {
                mime = native;

                // 已经是模型吃得下的格式：只按 3 分钟裁（不重编码，切在采样/帧边界上）。
                if (acceptsMedia
                    && AudioTranscoder.TryLimitDuration(bytes, mime, out var clipped, out totalSeconds))
                {
                    bytes = clipped;
                    truncated = true;
                }
            }
            else if (!acceptsMedia)
            {
                // 模型根本不收非文本内容 ⇒ 不必浪费 CPU 去解 Opus
                skippedByCapability++;
                return;
            }
            else if (!AudioTranscoder.TryToWav(bytes, mime, out var wav, out var why, out var cut))
            {
                // ★ 2026-12-02：解不出来**不重试** —— 同一段字节重发不会有不同结果，重试只是
                //   多花一次调用。这里把说明写进上下文：模型接下来照样要回答"这段录音说了什么"，
                //   没有这句话它就会按时长、文件名或上下文编一段出来。连"该怎么办"一起说清。
                notes.Add($"{label}（{mime}）没能交给模型：{why}。"
                          + "请如实告诉用户这段音频听不到（不要按时长、文件名或上下文猜内容），"
                          + "并建议改用 wav / mp3，或直接把内容写成文字发过来");
                return;
            }
            else
            {
                // ★ 2026-12-01：webm/ogg(Opus) 在这里真的被解成 PCM 再包成 wav。
                //   不转的话 SDK 会把这一项**静默删掉**，模型只收到一句"这段录音说了什么"。
                bytes = wav;
                mime = "audio/wav";
                truncated = cut;
            }
        }

        if (!acceptsMedia)
        {
            skippedByCapability++;
            return;
        }

        // ★ 2026-12-01 审计修复：**二进制只放 SDK 真的会翻成消息 part 的那几种**（实测）。
        //   `DataContent(application/pdf)` → `{"type":"file","file":{"file_data":…}}` 能过；
        //   而 docx / xlsx / text/csv / application/octet-stream 全部**整项消失**，
        //   不抛异常、请求体里连痕迹都没有。旧实现在这里无条件 parts.Add ⇒ 调用方以为
        //   文档发出去了，模型只收到一句"看看这份文档"（与媒体那批 bug 完全同一类）。
        if (!IsDeliverableInline(mime))
        {
            notes.Add($"{label}（{mime}）这种格式无法投递给模型（当前只支持图片、wav/mp3 音频、PDF 文档），"
                      + "已忽略；请转成 PDF 或纯文本再发");
            return;
        }

        // 裁剪 / 转码都会改变字节数 ⇒ 单条上限只在**最终字节**上判一次。
        if (bytes.Length > MaxPartBytes)
        {
            notes.Add($"{label}超过单条上限 {MaxPartBytes / (1024 * 1024)}MB（实际 {Megabytes(bytes.Length)}MB），已忽略");
            return;
        }

        // ★ 2026-12-01 审计修复：预算检查放在**最终字节**上（转码后的长度），且只有真的要
        //   放进消息里才记账。旧实现是在转码**前**检查、转码后只补差额不复查 —— 8 个附件
        //   各 2.5MB webm 转成 wav 后能到 40MB 以上，20MB 的合计上限形同虚设；
        //   而"转码后超单条上限被丢弃"的那一份，字节也已经白白记进了预算。
        if (!TryReserve(ref totalBytes, bytes.Length, notes, label)) return;

        // 说明放在"确定送进去"之后：被预算拒掉的那一份不该再说"只送了前 3 分钟"
        if (truncated)
        {
            notes.Add($"{label}超过 {AudioTranscoder.MaxSeconds / 60} 分钟"
                      + (totalSeconds > 0 ? $"（共约 {Minutes(totalSeconds)}）" : "")
                      + $"，只把前 {AudioTranscoder.MaxSeconds / 60} 分钟送进了模型，"
                      + "后面的内容没有送进去");
        }

        parts.Add(new MEAI.DataContent(bytes, mime));
    }

    private static string Megabytes(int bytes) => (bytes / 1024.0 / 1024.0).ToString("0.#");

    private static string Minutes(double seconds) => $"{seconds / 60:0.#} 分钟";

    /// <summary>
    /// 内联字节能不能真的到模型手里（2026-12-01 实测结论，见
    /// <c>AgUiMediaEndToEndTests.PdfDocument_IsSentAsFilePart</c> 等用例）。
    /// <para>白名单**必须**是 SDK 的实际行为，不是"理论上合理"：这条链路的失败方式就是
    /// 静默删掉整个 part，调用方零感知。</para>
    /// </summary>
    private static bool IsDeliverableInline(string mime)
        => mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
           || mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
           || mime.Equals("audio/wav", StringComparison.OrdinalIgnoreCase)
           || mime.Equals("audio/mpeg", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 占用本轮合计预算。<paramref name="bytes"/> 是**最终**要送进去的字节数；
    /// 超预算时记一条说明并返回 false（调用方据此跳过这一项）。
    /// </summary>
    private static bool TryReserve(ref long totalBytes, int bytes, List<string> notes, string label)
    {
        if (totalBytes + bytes > MaxTotalBytes)
        {
            notes.Add($"本轮附带内容合计超过 {MaxTotalBytes / (1024 * 1024)}MB，{label}已忽略");
            return false;
        }

        totalBytes += bytes;
        return true;
    }

    // ── URL 引用 ────────────────────────────────────────────────────────────

    private static void MapUrl(AGUIInputContentUrlSource url, string kind, string label,
        bool acceptsMedia, List<MEAI.AIContent> parts, List<string> notes, ref int skippedByCapability)
    {
        if (string.IsNullOrWhiteSpace(url.Value)
            || !Uri.TryCreate(url.Value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            notes.Add($"{label}的 URL「{Truncate(url.Value)}」不是 http/https 地址，已忽略"
                      + "（本机路径与 file:// 不接受：那等于让模型端点去读服务端本地文件）");
            return;
        }

        var mime = NormalizeMime(url.MimeType) ?? GuessFromPath(uri.AbsolutePath) ?? DefaultMime(kind);

        switch (Family(mime, kind))
        {
            case MediaFamily.Text:
                // 不代取正文：取 URL 是我们自己发 HTTP 请求，等于把调用方给什么就访问什么（SSRF）。
                // 文本类内容请走 data 内联，或自己抓下来再发。
                notes.Add($"{label}以 URL 形式给出（{mime}），本服务不代取远端文本，已忽略");
                return;

            case MediaFamily.Video:
                notes.Add($"{label}（{mime}）当前链路不支持视频输入，已忽略");
                return;
        }

        if (IsAudio(kind, mime))
        {
            // ★ 2026-12-01 审计修复：**远端音频一条都送不进去**（实测）。
            //   Microsoft.Extensions.AI.OpenAI 只把 `UriContent(image/*)` 翻成 image_url；
            //   `UriContent(audio/wav)` 是**整项静默消失**（请求体里连 type 都没有，不抛异常）。
            //   旧实现在这里放行 wav/mp3 的 URL，调用方看到的是"发成功了"，模型却什么都没收到。
            //   我们刻意不代取远端字节（那会变成下载代理，还能打内网），所以只能如实说明。
            notes.Add($"{label}以 URL 形式给出（{NormalizeAudioMime(mime) ?? mime}），"
                      + "当前链路不代取远端音频（SDK 不会把远端音频投递给模型）；"
                      + "请把字节内联在 data source 里发过来");
            return;
        }

        if (!acceptsMedia)
        {
            skippedByCapability++;
            return;
        }

        // ★ 2026-12-01 审计修复：URL 只对**图片**有效（实测 `UriContent(image/png)` → image_url；
        //   PDF / 文档 / 任意其他 mime 一律静默消失）。放行等于骗调用方"模型看到了文档"。
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add($"{label}以 URL 形式给出（{mime}），当前链路只能投递远端图片；"
                      + "文档请把字节内联在 data source 里（PDF 支持内联），或直接贴正文");
            return;
        }

        parts.Add(new MEAI.UriContent(uri, mime));
    }

    // ── 能力闸门 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 当前 Chat 模型是否接受非文本 part。
    ///
    /// <para>唯一的**已知**硬约束是 GLM coding 端点：<c>messages[].content</c> 只接受
    /// <c>type="text"</c>，多模态 list 会被拒 <c>400 code 1210</c>（与桌面端
    /// <c>ChatPanelViewModel.IsActiveModelGlm</c> 同一条实测结论）。这里与桌面同口径 ——
    /// 桌面是"发之前就降级成文字说明"，Web 走的是"发之前就不带图"。</para>
    ///
    /// <para><b>解析不出模型时 fail-open</b>：宁可让端点用 400 明确拒绝（调用方看得见、
    /// 能换模型重试），也不要静默把用户的图扔掉 —— 后者正是这次要修的 bug。</para>
    /// </summary>
    public static bool SupportsMediaInput(IStorageService? storage)
    {
        try
        {
            var cfg = storage?.ConfigModel;
            if (cfg is null) return true;

            var active = AiModelResolver.Resolve(cfg.AiModels, AiTaskType.Chat, cfg.LastModelName);
            if (active is null) return true;

            var endpoint = active.Endpoint ?? "";
            var model = active.Model ?? "";

            return !(endpoint.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase)
                     || endpoint.Contains("z.ai", StringComparison.OrdinalIgnoreCase)
                     || model.StartsWith("GLM", StringComparison.OrdinalIgnoreCase)
                     || model.StartsWith("glm-", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return true;
        }
    }

    // ── 带媒体失败的降级判定（2026-12-01）───────────────────────────────────

    /// <summary>
    /// 这一轮失败后能不能"去掉媒体再试一次"。
    ///
    /// <para>桌面端 <c>ChatPanelViewModel</c> 的既有做法：带图发送失败 → 去掉图重发一次。
    /// 400 大多意味着"这个模型/端点不接受这类输入"，重发同一张图没有意义，去掉至少把对话救回来。
    /// Web 通道补上同一条退路，但**多一条硬约束**：</para>
    ///
    /// <para><b>必须"零输出"才重试</b>。SSE 已经把正文吐出客户端了，重试等于把同一段话
    /// 说两遍 —— 客户端无法撤回。桌面能容忍重复（同一个气泡里续写），网页不行。</para>
    ///
    /// <para>取消（用户点停止/断开）不重试：那不是模型拒绝，重试会把"停止"变成"再跑一轮"。</para>
    /// </summary>
    public static bool ShouldRetryWithoutMedia(Exception ex, int mediaCount, bool emittedAnyOutput,
        bool cancelled)
        => mediaCount > 0 && !emittedAnyOutput && !cancelled && ex is not OperationCanceledException;

    // ── 工具 ────────────────────────────────────────────────────────────────

    private enum MediaFamily { Binary, Text, Video }

    private static bool IsAudio(string kind, string mime)
        => kind.Equals("audio", StringComparison.OrdinalIgnoreCase)
           || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 音频 mime 归一化到 <c>input_audio</c> 真正认的两种格式。
    ///
    /// <para><b>为什么必须白名单</b>（2026-12-01 实测，见 <c>AgUiAudioPayloadTests</c>）：
    /// <c>Microsoft.Extensions.AI.OpenAI</c> 只把 <c>audio/wav</c> 与 <c>audio/mpeg</c> 翻成
    /// <c>{"type":"input_audio","input_audio":{"format":"wav|mp3"}}</c>；其余音频 mime
    /// （<c>audio/webm</c>、<c>audio/ogg</c>、<c>audio/flac</c>、<c>audio/mp3</c>…）
    /// **被静默丢掉** —— 请求体里那一项直接消失，消息退化成纯文本，不报错。
    /// 而浏览器的 MediaRecorder 默认产出的正是 <c>audio/webm;codecs=opus</c>。</para>
    ///
    /// <para>所以这里提前把别名归一；解不了的容器（webm/ogg）在同一条路上先转码成 wav
    /// （见 <see cref="AudioTranscoder.TryToWav"/>）。返回 <c>null</c> ＝ 这个格式送进去也是白送。</para>
    /// </summary>
    private static string? NormalizeAudioMime(string mime) => mime.ToLowerInvariant() switch
    {
        "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave" => "audio/wav",
        // ★ SDK 只认 audio/mpeg：audio/mp3（浏览器录音与不少库里都这么写）必须归一，
        //   否则会被整项丢掉 —— 别名归一正是这层存在的理由。
        "audio/mpeg" or "audio/mp3" or "audio/x-mp3" or "audio/mpeg3" or "audio/x-mpeg-3" => "audio/mpeg",
        _ => null,
    };

    private static MediaFamily Family(string mime, string kind)
    {
        // ★ 2026-12-02：**kind=audio 的 part 即使容器是 video/webm，也走音频解码**。
        //   屏幕录制（MediaRecorder 同时录屏与麦克风）产出的正是这种：音轨就在里面，
        //   按"视频"拒掉等于"明明有声音却告诉用户听不了"。Opus 音轨能单独解出来，
        //   视频帧本来就被跳过（见 WebmOpusContainer）。
        if (!kind.Equals("audio", StringComparison.OrdinalIgnoreCase)
            && (kind.Equals("video", StringComparison.OrdinalIgnoreCase)
                || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)))
            return MediaFamily.Video;

        if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mime.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || mime.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
            || mime.EndsWith("+xml", StringComparison.OrdinalIgnoreCase))
            return MediaFamily.Text;

        return MediaFamily.Binary;
    }

    private static string KindLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "image" => "图片",
        "audio" => "音频",
        "video" => "视频",
        "document" => "文档",
        "" => "内容",
        _ => $"内容（{kind}）",
    };

    /// <summary>
    /// 解码 base64，兼容两种真实写法：裸 base64，以及整条 data URI
    /// （<c>data:image/png;base64,iVBOR…</c> —— 浏览器 FileReader 常直接给这个）。
    /// </summary>
    private static (byte[] Bytes, string? Error) DecodeBase64(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (Array.Empty<byte>(), "value 为空");

        var text = value.Trim();
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = text.IndexOf(',');
            if (comma < 0) return (Array.Empty<byte>(), "data URI 缺少逗号分隔");
            text = text[(comma + 1)..];
        }

        // Convert.FromBase64String 对空白与换行宽容，但会在长度不合法时抛 FormatException
        try { return (Convert.FromBase64String(text), null); }
        catch (FormatException ex) { return (Array.Empty<byte>(), ex.Message); }
    }

    private static string? NormalizeMime(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return null;
        var m = mime.Trim();
        if (m.Length == 0) return null;
        // 有些客户端把 "image/png; charset=binary" 整段塞进来
        var semi = m.IndexOf(';');
        return (semi > 0 ? m[..semi] : m).Trim();
    }

    /// <summary>mimeType 缺省时按魔数认图片/音频（认不出就按 kind 给一个保守默认）。</summary>
    private static string SniffMime(byte[] bytes, string kind)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return "image/gif";
        // ★ WEBP 必须在 RIFF 之前判：两者都以 RIFF 开头，只认 RIFF 会把 webp 当 wav
        if (bytes.Length >= 12 && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return "image/webp";
        if (bytes.Length >= 4 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46)
            return "application/pdf";

        // ── 音频：认出来是为了**明确拒绝**（只有 wav/mp3 能进模型），不是为了让它们过去 ──
        if (bytes.Length >= 12 && IsRiff(bytes) && bytes[8] == 0x57 && bytes[9] == 0x41
            && bytes[10] == 0x56 && bytes[11] == 0x45)
            return "audio/wav";
        if (bytes.Length >= 3 && bytes[0] == 0x49 && bytes[1] == 0x44 && bytes[2] == 0x33)   // "ID3"
            return "audio/mpeg";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0)             // MP3 帧同步
            return "audio/mpeg";
        if (bytes.Length >= 4 && bytes[0] == 0x4F && bytes[1] == 0x67 && bytes[2] == 0x67 && bytes[3] == 0x53) // "OggS"
            return "audio/ogg";
        if (bytes.Length >= 4 && bytes[0] == 0x1A && bytes[1] == 0x45 && bytes[2] == 0xDF && bytes[3] == 0xA3) // EBML（webm/mkv）
            return "audio/webm";

        return DefaultMime(kind);
    }

    private static bool IsRiff(byte[] bytes)
        => bytes.Length >= 4 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46;


    private static string DefaultMime(string kind) => kind.ToLowerInvariant() switch
    {
        "image" => "image/png",
        "audio" => "audio/mpeg",
        "video" => "video/mp4",
        "document" => "application/octet-stream",
        _ => "application/octet-stream",
    };

    private static string? GuessFromPath(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return ext.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".pdf" => "application/pdf",
            ".txt" or ".log" or ".md" or ".csv" => "text/plain",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".mp4" => "video/mp4",
            _ => null,
        };
    }

    private static string DecodeText(byte[] bytes)
    {
        try
        {
            // BOM 由 StreamReader 处理；非法字节替换成 U+FFFD 而不是抛
            using var ms = new MemoryStream(bytes);
            using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static string Truncate(string? s, int max = 120)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
