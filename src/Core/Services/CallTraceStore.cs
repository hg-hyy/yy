using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Core.Services;

/// <summary>
/// ★★★ 2026-12-09（P0，字节级 calltrace）：把「这一次请求**真正发出去的内容**」按内容寻址落盘。
///
/// <para><b>它解决的具体问题</b>：现有的 <c>turn/request</c> 只记三段 16 位指纹
/// （instr / toolSchema / msg），能回答「变没变」，**不能回答「变成什么了」**。
/// 一旦出现「模型说没看到某个工具」「压缩后它好像忘了约束」这类争议，
/// 手里只有 16 位 hex，没有任何可复原的证据。这里补的就是**可复原**：
/// 请求发出前的 messages + tools + instructions 序列化成一份不可变快照，
/// 用 SHA256 内容寻址存盘，日志里只留 hash 与索引。</para>
///
/// <para><b>为什么是「内容寻址」而不是「按 seq 存」</b>：同一轮工具循环里，
/// 重试（<c>ModelRetry</c>）与「只改了一个字段的重发」会产出**逐字节相同**的请求。
/// 按 seq 存就是同一份几十 KB 的 JSON 写 N 遍；按 hash 存则天然去重，
/// 而且 hash 本身就是「两份请求是否完全相同」的判据——不必再比正文。</para>
///
/// <para><b>三条硬约束</b>（改前请先读）：
/// ① <b>绝不抛</b>：跑在每一次模型请求的路径上，落盘失败只能退化成「没留证据」，不能挡用户发消息；
/// ② <b>只记 hash + 索引</b>：事件日志里只有 hash/字节数/是否落盘，正文一律在 blob 里，
///    否则事件日志会被几十 KB 的请求撑爆（那里是每轮整体读一遍给 UI 用的）；
/// ③ <b>不新增对外面</b>：blob 与索引都落在 <c>logs/sessions/calltrace/</c> 下，
///    与既有会话日志同一目录、同一权限边界；本类不提供任何网络入口。</para>
///
/// <para><b>与脱敏的关系</b>：调用方必须传**已经脱敏**的消息（ChatClientMiddleware 里就是
/// <c>PiiRedactor.RedactMessagesWithMap</c> 的产物）；<c>instructions</c> 由调用方按
/// <see cref="PiiRedactionHint"/> 传入替换后的文本。落盘内容因此与「实际发出的字节」在
/// 未启用脱敏时逐字节一致，启用时一致到占位符为止——隐私优先于保真，这是刻意的。</para>
/// </summary>
public static class CallTraceStore
{
    /// <summary>快照格式版本。加字段时递增；读老快照按版本降级。</summary>
    public const int Schema = 1;

    /// <summary>是否启用（由 AgentFactory 按配置设置）。默认开：本地存储，且已有会话正文日志同源。</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>单条快照上限：超过就不落 blob（hash 与字节数照样记，索引里 <c>stored=false</c>）。</summary>
    internal static long MaxBlobBytes { get; private set; } = 8L * 1024 * 1024;

    /// <summary>单会话快照总量上限；超过后按「最旧优先」淘汰到 <see cref="PruneTargetRatio"/>。</summary>
    internal static long MaxSessionBytes { get; private set; } = 64L * 1024 * 1024;

    /// <summary>淘汰目标 = 上限的 3/4（留出余量，避免每次请求都触发一轮淘汰）。</summary>
    private const double PruneTargetRatio = 0.75;

    /// <summary>
    /// 每会话的**估算**体积（键 = 会话快照目录全路径）。只在真的新写了一份 blob 时累加。
    ///
    /// <para>★ 为什么不用"每 N 次捕获扫一遍目录"：单条上限 8MB，N=64 意味着最坏情况
    /// 要写到 500MB 才会第一次检查——上限形同虚设。累加是 O(1)，真正超限时才扫盘。</para>
    /// </summary>
    private static readonly Dictionary<string, long> SessionBytes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object PruneGate = new();

    /// <summary>一次捕获的结论（日志与 <c>turn/request</c> 共用）。</summary>
    public readonly record struct Entry(
        string Hash,
        long Bytes,
        bool Stored,
        int MessageCount,
        int ToolCount,
        int InstructionsChars);

    /// <summary>
    /// 捕获一次请求。返回 <c>null</c> 表示「没留证据」（未启用 / 没有会话 / 序列化失败），
    /// 调用方不得因此改变请求行为。
    /// </summary>
    /// <param name="sessionId">UI 会话 id；为空直接放弃（没有会话就没有可归属的目录）。</param>
    /// <param name="runId">本轮 run id，写进索引事件，便于按轮取回。</param>
    /// <param name="rootDir">测试用：覆盖 <c>sessions</c> 根目录。生产调用方不传。</param>
    /// <param name="messages">**已脱敏**的消息序列（调用方负责，见类注释）。</param>
    /// <param name="options">请求参数；<c>Instructions</c>/<c>Tools</c> 从这里取。</param>
    /// <param name="streaming">流式还是非流式（同一份内容两条路径的线协议不同，要能分辨）。</param>
    /// <param name="tag">调用来源（Chat / Compaction / Memory）。</param>
    /// <param name="instructionsText">覆盖 <c>options.Instructions</c>（脱敏后的版本）；<c>null</c> 表示原样。</param>
    /// <param name="redacted">落盘内容是否经过脱敏替换（索引里留痕，读者才知道 hash 未必等于线缆字节）。</param>
    /// <param name="seq">本轮第几次请求（从 1 起；0 = 不记序号）。</param>
    public static Entry? Capture(
        string? sessionId,
        string? runId,
        string? rootDir,
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        bool streaming,
        string tag = "Chat",
        string? instructionsText = null,
        bool redacted = false,
        int seq = 0)
    {
        if (!Enabled) return null;
        if (string.IsNullOrWhiteSpace(sessionId)) return null;

        try
        {
            var instructions = instructionsText ?? options?.Instructions ?? "";
            var bytes = BuildSnapshot(messages, options, instructions, streaming, tag, redacted);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            var stored = false;
            if (bytes.LongLength <= MaxBlobBytes)
                stored = TryWriteBlob(sessionId, hash, bytes, rootDir);

            var entry = new Entry(
                hash,
                bytes.LongLength,
                stored,
                messages.Count,
                options?.Tools?.Count ?? 0,
                instructions.Length);

            // 索引事件：即使后续 <c>turn/request</c> 因为异常没写成，这一条也足以定位快照。
            AgentSessionLog.RecordTrace(sessionId, new AgentTurnRecord
            {
                RunId = runId,
                At = DateTimeOffset.Now,
                Seq = seq > 0 ? seq : null,
                TraceHash = entry.Hash,
                TraceBytes = entry.Bytes,
                TraceStored = entry.Stored,
                Model = options?.ModelId,
                Streaming = streaming,
                MsgCount = entry.MessageCount,
                InstrChars = entry.InstructionsChars,
                ToolCount = entry.ToolCount,
                TraceTag = tag,
                TraceRedacted = redacted,
            }, rootDir);

            MaybePrune(sessionId, rootDir, stored ? bytes.LongLength : 0);
            return entry;
        }
        catch
        {
            // 旁路证据：失败只意味着"这次没有快照"，绝不影响模型调用。
            return null;
        }
    }

    /// <summary>读回一份快照（UTF-8 原文）。不存在返回 <c>null</c>。</summary>
    public static string? ReadSnapshot(string? sessionId, string? hash, string? rootDir = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sessionId) || !IsHash(hash)) return null;
            var path = BlobPathOf(sessionId, hash!, rootDir);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch { return null; }
    }

    /// <summary>快照根目录：<c>&lt;sessions&gt;/calltrace</c>。</summary>
    public static string RootOf(string? rootDir = null)
        => Path.Combine(AgentSessionLog.DirectoryOf(rootDir), "calltrace");

    /// <summary>某会话的快照目录（键规则与事件日志**完全一致**，否则长 id 会分叉）。</summary>
    public static string SessionDirOf(string? sessionId, string? rootDir = null)
        => Path.Combine(RootOf(rootDir), AgentSessionLog.KeyOf(sessionId));

    /// <summary>blob 路径：<c>&lt;sid&gt;/&lt;hash 前 2 位&gt;/&lt;hash&gt;.json</c>（两级散列，避免单目录上万文件）。</summary>
    public static string BlobPathOf(string? sessionId, string hash, string? rootDir = null)
        => Path.Combine(SessionDirOf(sessionId, rootDir), hash[..2], hash + ".json");

    /// <summary>删除一个会话的全部快照（删除会话时调用）。返回删掉的文件数。</summary>
    public static int PurgeSession(string? sessionId, string? rootDir = null)
    {
        try
        {
            var dir = SessionDirOf(sessionId, rootDir);
            if (!Directory.Exists(dir)) return 0;

            // 只删本类自己建的目录：路径由 Sanitize 过的会话键拼出，不可能带出分隔符。
            var count = Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Count();
            Directory.Delete(dir, recursive: true);
            lock (PruneGate) SessionBytes.Remove(dir);   // 别让体积估算表跟着会话一起泄漏
            return count;
        }
        catch { return 0; }
    }

    // ── 测试用作用域：把上限压小，验证「超限不落盘 / 超量淘汰」 ──────────────
    internal static IDisposable UseLimitsForTests(long maxBlobBytes, long maxSessionBytes)
    {
        var (blob, session) = (MaxBlobBytes, MaxSessionBytes);
        MaxBlobBytes = maxBlobBytes;
        MaxSessionBytes = maxSessionBytes;
        return new RestoreLimits(blob, session);
    }

    private readonly struct RestoreLimits(long blob, long session) : IDisposable
    {
        public void Dispose()
        {
            MaxBlobBytes = blob;
            MaxSessionBytes = session;
        }
    }

    // ── 序列化 ───────────────────────────────────────────────────────────────

    /// <summary>
    /// 生成**确定性**快照字节：同一份请求永远得到同一串字节（否则内容寻址失效，
    /// 「这两次请求一样吗」这个问题就退化成猜）。
    ///
    /// <para>刻意手写 <see cref="Utf8JsonWriter"/> 而不是序列化 MEAI 对象：
    /// ① 那类对象带 <c>RawRepresentation</c>/<c>AdditionalProperties</c>，会混进与请求无关的
    /// 运行时状态（甚至不可序列化）；② 属性的写出顺序必须由我们定，才能保证逐字节可比。</para>
    /// </summary>
    internal static byte[] BuildSnapshot(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        string instructions,
        bool streaming,
        string tag,
        bool redacted)
    {
        using var buffer = new MemoryStream(64 * 1024);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", Schema);
            w.WriteString("tag", tag);
            w.WriteBoolean("streaming", streaming);
            w.WriteBoolean("redacted", redacted);
            w.WriteString("instructions", instructions);

            w.WriteStartArray("tools");
            if (options?.Tools is { Count: > 0 } tools)
            {
                foreach (var tool in tools)
                {
                    w.WriteStartObject();
                    w.WriteString("name", tool.Name ?? "");
                    w.WriteString("description", tool.Description ?? "");

                    // 与 MeasureRequest 同口径：JsonSchema 只能反射取（跨 M.E.AI 版本类型不一致）。
                    string? schema = null;
                    try { schema = tool.GetType().GetProperty("JsonSchema")?.GetValue(tool)?.ToString(); }
                    catch { }

                    if (!string.IsNullOrEmpty(schema))
                    {
                        w.WritePropertyName("schema");
                        w.WriteRawValue(schema, skipInputValidation: true);
                    }

                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            w.WriteStartObject("options");
            if (!string.IsNullOrEmpty(options?.ModelId)) w.WriteString("modelId", options!.ModelId);
            if (options?.Temperature is { } temperature) w.WriteNumber("temperature", temperature);
            if (options?.TopP is { } topP) w.WriteNumber("topP", topP);
            if (options?.MaxOutputTokens is { } maxOutput) w.WriteNumber("maxOutputTokens", maxOutput);
            if (options?.Seed is { } seed) w.WriteNumber("seed", seed);
            if (options?.AllowMultipleToolCalls is { } multi) w.WriteBoolean("allowMultipleToolCalls", multi);
            if (options?.StopSequences is { Count: > 0 } stops)
            {
                w.WriteStartArray("stopSequences");
                foreach (var stop in stops) w.WriteStringValue(stop);
                w.WriteEndArray();
            }
            w.WriteEndObject();

            w.WriteStartArray("messages");
            foreach (var message in messages) WriteMessage(w, message);
            w.WriteEndArray();

            w.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteMessage(Utf8JsonWriter w, ChatMessage message)
    {
        w.WriteStartObject();
        w.WriteString("role", message.Role.Value ?? "");
        if (!string.IsNullOrEmpty(message.AuthorName)) w.WriteString("author", message.AuthorName);
        if (!string.IsNullOrEmpty(message.MessageId)) w.WriteString("id", message.MessageId);

        w.WriteStartArray("contents");
        foreach (var content in message.Contents) WriteContent(w, content);
        w.WriteEndArray();

        w.WriteEndObject();
    }

    private static void WriteContent(Utf8JsonWriter w, AIContent content)
    {
        switch (content)
        {
            case TextContent text:
                w.WriteStartObject();
                w.WriteString("type", "text");
                w.WriteString("text", text.Text ?? "");
                w.WriteEndObject();
                break;

            // 推理内容在发送前就被 SanitizeMessagesForEndpoint 摘掉了；万一漏过来也只记长度，
            // 不把模型的草稿链落盘（既无审计价值，又是最容易夹带用户原文的一段）。
            case TextReasoningContent reasoning:
                w.WriteStartObject();
                w.WriteString("type", "reasoning");
                w.WriteNumber("chars", reasoning.Text?.Length ?? 0);
                w.WriteEndObject();
                break;

            case FunctionCallContent call:
                w.WriteStartObject();
                w.WriteString("type", "tool_call");
                w.WriteString("callId", call.CallId ?? "");
                w.WriteString("name", call.Name ?? "");
                w.WritePropertyName("arguments");
                if (call.Arguments is null)
                {
                    w.WriteNullValue();
                }
                else
                {
                    w.WriteRawValue(JsonSerializer.Serialize(call.Arguments), skipInputValidation: true);
                }
                w.WriteEndObject();
                break;

            case FunctionResultContent result:
                w.WriteStartObject();
                w.WriteString("type", "tool_result");
                w.WriteString("callId", result.CallId ?? "");
                w.WritePropertyName("result");
                WriteLooseValue(w, result.Result);
                w.WriteEndObject();
                break;

            // 二进制不内联：体积大且对「两次请求是否相同」没有增量信息，摘要足够。
            case DataContent data:
                w.WriteStartObject();
                w.WriteString("type", "data");
                w.WriteString("mediaType", data.MediaType ?? "");
                w.WriteNumber("bytes", data.Data.Length);
                w.WriteString("sha256", HashOf(data.Data.Span));
                w.WriteEndObject();
                break;

            case UriContent uri:
                w.WriteStartObject();
                w.WriteString("type", "uri");
                w.WriteString("mediaType", uri.MediaType ?? "");
                w.WriteString("uri", uri.Uri?.ToString() ?? "");
                w.WriteEndObject();
                break;

            case ErrorContent error:
                w.WriteStartObject();
                w.WriteString("type", "error");
                w.WriteString("message", error.Message ?? "");
                w.WriteEndObject();
                break;

            default:
                w.WriteStartObject();
                w.WriteString("type", "other");
                w.WriteString("clr", content.GetType().Name);
                w.WriteEndObject();
                break;
        }
    }

    /// <summary>工具结果/参数这类 <c>object?</c>：字符串按字符串写，JsonElement 按原始 JSON 写，其余按文本。</summary>
    private static void WriteLooseValue(Utf8JsonWriter w, object? value)
    {
        switch (value)
        {
            case null:
                w.WriteNullValue();
                break;
            case string text:
                w.WriteStringValue(text);
                break;
            case JsonElement element:
                w.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonDocument document:
                w.WriteRawValue(document.RootElement.GetRawText(), skipInputValidation: true);
                break;
            default:
                w.WriteStringValue(value.ToString() ?? "");
                break;
        }
    }

    private static string HashOf(ReadOnlySpan<byte> bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ── 落盘 ─────────────────────────────────────────────────────────────────

    private static bool TryWriteBlob(string sessionId, string hash, byte[] bytes, string? rootDir)
    {
        try
        {
            var path = BlobPathOf(sessionId, hash, rootDir);
            if (File.Exists(path)) return true;          // 内容寻址：同 hash 即同内容，无需重写

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // 先写临时文件再原子改名：读者永远看不到半截 JSON（进程被杀时最多留一个 .tmp）。
            var tmp = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 体积闸门：单会话超过上限就按写入时间淘汰最旧的 blob。
    /// <para>淘汰只删 blob，不改索引——索引里指向已删 blob 的行读回 <c>null</c>，
    /// 语义是「这条证据已被轮转」，比「悄悄改写历史索引」诚实。</para>
    /// </summary>
    private static void MaybePrune(string sessionId, string? rootDir, long addedBytes)
    {
        try
        {
            var dir = SessionDirOf(sessionId, rootDir);
            long estimated;

            lock (PruneGate)
            {
                SessionBytes.TryGetValue(dir, out var current);
                estimated = current + addedBytes;
                SessionBytes[dir] = estimated;
            }

            if (estimated <= MaxSessionBytes) return;

            // 超限才扫盘：以磁盘实际占用为准（估算值会因为淘汰/外部删除而漂移）。
            var files = new DirectoryInfo(dir).EnumerateFiles("*.json", SearchOption.AllDirectories).ToList();
            var total = files.Sum(f => f.Length);
            var target = (long)(MaxSessionBytes * PruneTargetRatio);

            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                try
                {
                    var length = file.Length;
                    file.Delete();
                    total -= length;
                }
                catch { /* 单个删不掉不影响其余 */ }

                if (total <= target) break;
            }

            lock (PruneGate) SessionBytes[dir] = total;
        }
        catch { /* 轮转失败只意味着磁盘继续涨，不影响请求 */ }
    }

    private static bool IsHash(string? hash)
        => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);
}
