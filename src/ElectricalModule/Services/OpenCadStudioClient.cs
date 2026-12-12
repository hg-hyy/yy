using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElectricalModule.Services;

/// <summary>
/// OpenCADStudio 服务端业务异常
/// </summary>
public class OpenCadStudioException : Exception
{
    public string? ErrorCode { get; }

    public OpenCadStudioException(string message, string? errorCode = null) : base(message)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// OpenCADStudio REST 自动化客户端 (兼容无头与有界面 GUI 会话)
/// <para>
/// 重要约束：所有带请求体的调用必须走 <see cref="JsonBody"/>（Content-Length 定长）。
/// .NET 10 起 <c>JsonContent.Create</c> 默认以 chunked 发送请求体，而本引擎解析不了
/// chunked（会静默忽略 body），详见 <see cref="JsonBody"/> 的说明。
/// </para>
/// </summary>
public class OpenCadStudioClient : IDisposable, IAsyncDisposable
{
    private Process? _cadProcess;
    private bool _ownsProcess = false;
    private readonly HttpClient _http = new();
    private readonly int _port;
    private readonly string _baseUrl;

    public int? ActiveDocumentId { get; private set; }

    /// <summary>本次客户端是否亲手启动了引擎进程（false 表示连接的是已在运行的服务）。</summary>
    public bool LaunchedThisClient { get; private set; }

    public OpenCadStudioClient(int port = 8090)
    {
        _port = port;
        _baseUrl = $"http://127.0.0.1:{_port}/api/v1";
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    #region 生命周期与连接

    /// <summary>
    /// 启动或连接 OpenCADStudio 服务
    /// </summary>
    /// <param name="cadExePath">OpenCADStudio.exe 所在路径</param>
    /// <param name="dwgFilePath">
    /// 可选：传入图纸直接以桌面 GUI 形式打开，留空为纯无头模式。
    /// <para>
    /// 注意：REST 自动化（导入/提取图元）应传 null（无头）再走
    /// <see cref="EnsureDocumentAsync"/> 单次打开。带文件启动是 GUI 模式，其文档注册
    /// 有延迟且再次 POST /documents 打开同一文件会触发引擎文件锁冲突
    /// （Windows os error 33，引擎写入 recovery_logs 并进入 Recovery 模态，
    /// 随后 /query 只返回降级数据）。确需 GUI 打开时，切勿对同一文件重复打开。
    /// </para>
    /// </param>
    public async Task StartAsync(string cadExePath, string? dwgFilePath = null)
    {
        // 1. 先检测服务是否已经由外部或前次会话启动
        if (await IsServerReadyAsync())
        {
            await RefreshStateAsync();
            return;
        }

        if (!File.Exists(cadExePath))
        {
            throw new FileNotFoundException($"找不到 OpenCADStudio 可执行文件: {cadExePath}");
        }

        // 2. 构造启动参数
        var safeDwg = string.IsNullOrEmpty(dwgFilePath)
            ? ""
            : $"\"{Path.GetFullPath(dwgFilePath).Replace('\\', '/')}\" ";

        var args = $"{safeDwg}--http {_port}";

        var psi = new ProcessStartInfo
        {
            FileName = cadExePath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = string.IsNullOrEmpty(dwgFilePath),
            RedirectStandardError = true
        };

        _cadProcess = Process.Start(psi) ?? throw new InvalidOperationException("启动 OpenCADStudio 进程失败");
        _ownsProcess = true;
        LaunchedThisClient = true;

        // 3. 轮询等待 API 就绪（最多等待 15 秒）
        for (int i = 0; i < 30; i++)
        {
            if (await IsServerReadyAsync())
            {
                await RefreshStateAsync();
                return;
            }
            await Task.Delay(500);
        }

        var err = await _cadProcess.StandardError.ReadToEndAsync();
        throw new TimeoutException($"OpenCADStudio 启动超时。错误详情: {err}");
    }

    private async Task<bool> IsServerReadyAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var resp = await _http.GetAsync($"{_baseUrl}/ready", cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 刷新客户端与服务端的活动文档缓存
    /// </summary>
    public async Task<JsonElement> RefreshStateAsync()
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/state"));
        var root = await ParseResponseAsync(resp);

        // 引擎 state 响应用 document_id 表示活动文档（早期文档写作 active_document_id，两者都兼容）
        if (root.TryGetProperty("active_document_id", out var docIdProp) ||
            root.TryGetProperty("document_id", out docIdProp))
        {
            ActiveDocumentId = docIdProp.ValueKind == JsonValueKind.Number && docIdProp.TryGetInt32(out var docId)
                ? docId
                : null;
        }
        return root;
    }

    #endregion

    #region 文档操作

    /// <summary>
    /// 打开 DWG/DXF 图纸并确保替换/设置为当前活动图纸
    /// </summary>
    public async Task OpenDocumentAsync(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"找不到要加载的 CAD 图纸: {filePath}");
        }

        var normalizedPath = Path.GetFullPath(filePath).Replace('\\', '/');

        // 关键修正：使用 template 参数直接替换当前活动空白文档，
        // 或者发送 path 打开。为了确保当前活动文档就是该图纸，优先采用 template 替换模式。
        //
        // 为什么必须校验 result.total：
        //   /ready 只代表 HTTP 服务就绪，引擎文档子系统可能尚未初始化完，此时
        //   POST /documents 不会报错，而是静默新建一个空文档（响应 result 为 {}、无 total）。
        //   文件被其它进程锁定时同样打不开。因此重试数次，全部失败才抛出明确错误。
        int? total = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/documents")
            {
                Content = JsonBody(new { template = normalizedPath })
            });
            var root = await ParseResponseAsync(resp);
            if (root.TryGetProperty("result", out var res) &&
                res.TryGetProperty("total", out var tot) &&
                tot.TryGetInt32(out var t))
            {
                total = t;
                break;
            }
            if (attempt < 3)
            {
                await Task.Delay(1000);
            }
        }

        if (total is null)
        {
            throw new OpenCadStudioException(
                $"引擎未能加载图纸 {filePath}：多次尝试均未返回图元总数。可能原因：引擎刚启动尚未初始化完成，或文件正被其它进程（如另一个 OpenCADStudio 实例）锁定。",
                "open_failed");
        }

        // GUI 模式下文档打开是异步排入 GUI 线程的（status=waiting_input），
        // 紧接着查询可能打到半加载文档：count 已是文件总数，但实体只有基础坐标、
        // 没有 bounds/properties，也没有 next_offset。等到图元数与几何齐备再返回。
        await WaitForDocumentReadyAsync(total.Value);

        // 刷新状态缓存
        await RefreshStateAsync();
    }

    /// <summary>
    /// 轮询等待活动文档加载完成：图元数量达到 <paramref name="expected"/>（已知时），
    /// 且实体几何已物化（detail=full 的实体带 bounds；空文档视为就绪）。
    /// 引擎 GUI 模式下加载是异步的——REST 就绪后 count 即刻等于文件总数，
    /// 但 bounds/properties 可能滞后数百毫秒到数秒。超时（30s）后放行，不无限阻塞。
    /// </summary>
    private async Task WaitForDocumentReadyAsync(int? expected = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/query")
                {
                    Content = JsonBody(new JsonObject
                    {
                        ["offset"] = 0,
                        ["limit"] = 3,
                        ["detail"] = "full",
                    })
                });
                var probe = await ParseResponseAsync(resp);
                var c = -1;
                var countOk = probe.TryGetProperty("count", out var cnt) &&
                              cnt.TryGetInt32(out c) &&
                              (expected is null || c >= expected.Value);
                if (countOk)
                {
                    var hasEntities = probe.TryGetProperty("entities", out var arr) &&
                                      arr.ValueKind == JsonValueKind.Array &&
                                      arr.GetArrayLength() > 0;
                    // 空文档（count=0）或实体已带 bounds → 几何物化完成
                    if (!hasEntities ||
                        (arr[0].TryGetProperty("bounds", out var b) && b.ValueKind == JsonValueKind.Object))
                    {
                        return;
                    }
                }
            }
            catch
            {
                // 查询异常时继续轮询直到超时
            }
            if (DateTime.UtcNow >= deadline) return;
            await Task.Delay(300);
        }
    }

    /// <summary>
    /// 确保目标图纸是当前活动文档。
    /// <para>
    /// <see cref="StartAsync"/> 在服务已由外部/前次会话启动时会直接返回，不会重新打开
    /// 传入的图纸——此时活动文档可能是任意历史文件，直接提取图元会导入错误的图纸。
    /// 因此这里显式校验文档列表，缺目标文件时才调用 <see cref="OpenDocumentAsync"/>。
    /// </para>
    /// <para>
    /// 匹配依据是文档的 <c>path</c> 字段：引擎给模板打开的文档的 title 可能是
    /// "Drawing1" 这类内部名，按 title 匹配不可靠。带文件参数启动时 GUI 注册文档
    /// 略有延迟，故先短暂轮询再决定是否新开，避免同文件重复打开。
    /// </para>
    /// </summary>
    public async Task EnsureDocumentOpenAsync(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"找不到要加载的 CAD 图纸: {filePath}");
        }

        var alreadyOpen = false;
        if (LaunchedThisClient)
        {
            // 本客户端刚以无头模式启动引擎：文档列表里只会有空白 Start 文档，
            // 无需轮询等待外部注册，直接走单次打开。
            alreadyOpen = false;
        }
        else
        {
            // 连接的是已在运行的服务：目标文件可能刚被注册（GUI 模式略有延迟），
            // 先短暂轮询，命中则跳过打开，避免同文件被重复打开触发文件锁冲突。
            // 列表连续两次不再变化时提前结束——目标文件始终未出现，等满 5 秒纯属浪费
            // （复用运行中引擎的每次导入原先都要白等 5 秒）。
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            string? prevIds = null;
            while (true)
            {
                var docs = await GetDocumentsAsync();
                if (DocumentsContainFile(docs, filePath))
                {
                    alreadyOpen = true;
                    break;
                }
                if (DateTime.UtcNow >= deadline)
                {
                    break;
                }
                var ids = DocumentIdSignature(docs);
                if (prevIds != null && string.Equals(ids, prevIds, StringComparison.Ordinal))
                {
                    break;
                }
                prevIds = ids;
                await Task.Delay(300);
            }
        }

        if (!alreadyOpen)
        {
            await OpenDocumentAsync(filePath);
        }

        // 无论文档是外部注册的还是本方法打开的，都等到几何物化完成再返回，
        // 避免随后立刻查询打到半加载文档（GUI 模式加载异步，见 WaitForDocumentReadyAsync）。
        await WaitForDocumentReadyAsync();
    }

    /// <summary>文档列表里是否已打开指定文件（按 path 全等或文件名包含匹配，容忍分隔符差异）。</summary>
    private static bool DocumentsContainFile(JsonElement docs, string filePath)
    {
        if (!docs.TryGetProperty("documents", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var normalizedTarget = Path.GetFullPath(filePath).Replace('\\', '/');
        var name = Path.GetFileNameWithoutExtension(filePath) ?? "";
        var fileName = Path.GetFileName(filePath) ?? "";

        foreach (var d in arr.EnumerateArray())
        {
            var path = d.TryGetProperty("path", out var p) ? p.GetString() : null;
            if (!string.IsNullOrEmpty(path))
            {
                var normalizedPath = Path.GetFullPath(path).Replace('\\', '/');
                if (string.Equals(normalizedPath, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                    normalizedPath.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            var title = d.TryGetProperty("title", out var t) ? t.GetString() : null;
            if (!string.IsNullOrEmpty(title) &&
                (title.IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                 title.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>文档 ID 签名（用于轮询时判断文档列表是否还在变化）。</summary>
    private static string DocumentIdSignature(JsonElement docs)
    {
        if (!docs.TryGetProperty("documents", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return "";
        }
        var sb = new System.Text.StringBuilder();
        foreach (var d in arr.EnumerateArray())
        {
            if (d.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id))
            {
                sb.Append(id).Append(',');
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 读取数据库集合。若 collection 传 null 则返回数据库支持的所有集合清单
    /// </summary>
    public async Task<JsonElement> GetRecordsAsync(string? collection = null)
    {
        var url = string.IsNullOrEmpty(collection)
            ? $"{_baseUrl}/records"
            : $"{_baseUrl}/records?collection={Uri.EscapeDataString(collection)}";

        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Get, url));
        return await ParseResponseAsync(resp);
    }

    /// <summary>
    /// 获取当前服务端打开的所有图纸
    /// </summary>
    public async Task<JsonElement> GetDocumentsAsync()
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/documents"));
        return await ParseResponseAsync(resp);
    }

    /// <summary>
    /// 关闭指定图纸
    /// </summary>
    public async Task CloseDocumentAsync(int documentId, bool discardChanges = true)
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Delete, $"{_baseUrl}/documents/{documentId}?discard={discardChanges.ToString().ToLower()}"));
        await RefreshStateAsync();
    }

    /// <summary>
    /// 保存或另存为当前图纸
    /// </summary>
    public async Task SaveAsync(string? saveAsPath = null)
    {
        object payload = string.IsNullOrEmpty(saveAsPath)
            ? new { }
            : new { path = Path.GetFullPath(saveAsPath).Replace('\\', '/') };

        await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/save")
        {
            Content = JsonBody(payload)
        });
    }

    /// <summary>
    /// 新建一张空白图纸（POST /documents {}），并切换为当前活动图纸
    /// </summary>
    public async Task NewDocumentAsync()
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/documents")
        {
            Content = JsonBody(new { })
        });
        await RefreshStateAsync();
    }

    /// <summary>
    /// 批量创建图元（POST /entities）。返回服务端分配的 handle 列表（顺序与传入一致）。
    /// </summary>
    /// <param name="entities">实体定义数组，字段遵循 OCS entities_create 规范</param>
    public async Task<List<string>> CreateEntitiesAsync(IEnumerable<JsonNode> entities)
    {
        var arr = new JsonArray();
        foreach (var e in entities) arr.Add(e.DeepClone());

        var payload = new JsonObject { ["entities"] = arr };

        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/entities")
        {
            Content = JsonBody(payload)
        });

        var root = await ParseResponseAsync(resp);
        return ExtractHandles(root, "result", "handles");
    }

    /// <summary>
    /// 平移一批图元（POST /entities/transform action=move）
    /// </summary>
    public async Task MoveEntitiesAsync(IEnumerable<string> handles, double dx, double dy, double dz = 0)
    {
        var hs = new JsonArray();
        foreach (var h in handles) hs.Add(h);

        var payload = new JsonObject
        {
            ["handles"] = hs,
            ["action"] = "move",
            ["vector"] = new JsonArray(dx, dy, dz)
        };

        await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/entities/transform")
        {
            Content = JsonBody(payload)
        });
    }

    /// <summary>
    /// 删除一批图元（DELETE /entities?handles=）
    /// 注意：OCS 路由把 handles 当作<b>单个逗号分隔</b>参数解析（源码中为 v.split(',')），
    /// 传重复的 &amp;handles= 只会生效第一个，因此这里必须拼成 CSV。
    /// </summary>
    public async Task DeleteEntitiesAsync(IEnumerable<string> handles)
    {
        var list = handles.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct().ToList();
        if (list.Count == 0) return;

        var csv = Uri.EscapeDataString(string.Join(",", list));
        var resp = await SendSafeAsync(new HttpRequestMessage(
            HttpMethod.Delete, $"{_baseUrl}/entities?handles={csv}"));
        _ = resp;
    }

    private static List<string> ExtractHandles(JsonElement root, string container, string field)
    {
        var result = new List<string>();
        if (root.TryGetProperty(container, out var c) &&
            c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty(field, out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in arr.EnumerateArray())
            {
                var v = h.ValueKind == JsonValueKind.String ? h.GetString() : h.ToString();
                if (!string.IsNullOrWhiteSpace(v)) result.Add(v!);
            }
        }
        return result;
    }

    /// <summary>
    /// 获取服务端是否已在运行（用于"复用已启动的 CAD"场景）
    /// </summary>
    public Task<bool> IsRunningAsync() => IsServerReadyAsync();

    #endregion

    #region 图元与数据库读取

    /// <summary>
    /// 获取所有顶层图元（自动翻页取尽）。
    /// <para>
    /// 引擎约束（2026.39 实测）：<c>GET /entities</c> 单页硬上限 1000，且
    /// <b>忽略 offset/page/limit 参数</b>——图纸超过 1000 个图元时只能拿回前 1000 个。
    /// 唯一的分页通道是 <c>POST /query</c>：请求体 offset/limit/type/layer 均生效，
    /// 响应 <c>next_offset</c> 为 null 表示取尽（type/layer 过滤作用于全集后再分页）。
    /// </para>
    /// </summary>
    /// <param name="detail">summary / geometry / full（引擎 400 拒绝其它值，如 compact）</param>
    /// <param name="type">可选: 过滤图元类型，如 Line, Circle, Insert, Text</param>
    /// <param name="layer">可选: 过滤图层名</param>
    /// <param name="limit">最多返回的图元总数（默认 50000，超出部分按页序优先取前 limit 个）</param>
    public async Task<JsonElement> GetAllEntitiesAsync(string detail = "full", string? type = null, int limit = 50000, string? layer = null)
    {
        const int pageSize = 2000;
        var merged = new JsonArray();
        var offset = 0;
        var total = 0;

        while (merged.Count < limit)
        {
            var want = Math.Min(pageSize, limit - merged.Count);
            var payload = new JsonObject
            {
                ["offset"] = offset,
                ["limit"] = want,
                ["detail"] = detail,
            };
            if (!string.IsNullOrEmpty(type)) payload["type"] = type;
            if (!string.IsNullOrEmpty(layer)) payload["layer"] = layer;

            var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/query")
            {
                Content = JsonBody(payload)
            });
            var root = await ParseResponseAsync(resp);

            var returned = 0;
            if (root.TryGetProperty("entities", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    merged.Add(e.Clone());
                    returned++;
                }
            }
            if (root.TryGetProperty("count", out var cnt) && cnt.TryGetInt32(out var c))
                total = c;

            // 取尽条件：空页 / 无 next_offset / next_offset 不前进（防御服务端异常导致死循环）
            if (returned == 0) break;
            if (!root.TryGetProperty("next_offset", out var nextEl) ||
                nextEl.ValueKind != JsonValueKind.Number ||
                !nextEl.TryGetInt32(out var next) ||
                next <= offset)
            {
                break;
            }
            offset = next;
        }

        var result = new JsonObject
        {
            ["count"] = total > 0 ? total : merged.Count,
            ["returned"] = merged.Count,
            ["entities"] = merged,
        };
        using var doc = JsonDocument.Parse(result.ToJsonString());
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// 获取指定句柄(Handle)的单个实体详情
    /// </summary>
    public async Task<JsonElement> GetEntityAsync(string handle)
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/entities/{handle}"));
        return await ParseResponseAsync(resp);
    }


    /// <summary>
    /// 查询所有图层
    /// </summary>
    public async Task<JsonElement> GetLayersAsync()
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/layers"));
        return await ParseResponseAsync(resp);
    }

    #endregion

    #region 人机交互 (需要 GUI 桌面窗口)

    /// <summary>
    /// 人机交互：提示用户在界面上单机一个点
    /// </summary>
    public async Task<(bool Cancelled, double X, double Y)> PickPointAsync(string prompt = "请点击点位")
    {
        using var pickClient = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var resp = await pickClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/getpoint")
        {
            Content = JsonBody(new { prompt })
        });
        var root = await ParseResponseAsync(resp);

        var result = root.GetProperty("result");
        if (result.TryGetProperty("cancelled", out var c) && c.GetBoolean())
        {
            return (true, 0, 0);
        }

        var pointArr = result.GetProperty("point");
        return (false, pointArr[0].GetDouble(), pointArr[1].GetDouble());
    }


    /// <summary>
    /// 人机交互：提示用户在界面上多选/框选图元（Enter 确认，Esc 取消）
    /// </summary>
    public async Task<(bool Cancelled, List<string> Handles, JsonElement ResultRaw)> UserSelectAsync(
        string prompt = "请框选或点选图元",
        string? filterType = null,
        string? filterLayer = null)
    {
        using var pickClient = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var payload = new JsonObject
        {
            ["prompt"] = prompt,
            ["clear"] = true,
            ["detail"] = "full"
        };
        if (!string.IsNullOrEmpty(filterType)) payload["type"] = filterType;
        if (!string.IsNullOrEmpty(filterLayer)) payload["layer"] = filterLayer;

        var resp = await pickClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/user_select")
        {
            Content = JsonBody(payload)
        });
        var root = await ParseResponseAsync(resp);

        var result = root.GetProperty("result");
        if (result.TryGetProperty("cancelled", out var c) && c.GetBoolean())
        {
            return (true, new List<string>(), root);
        }

        var handles = new List<string>();
        if (result.TryGetProperty("handles", out var handlesArr))
        {
            foreach (var h in handlesArr.EnumerateArray())
            {
                var val = h.GetString();
                if (val != null) handles.Add(val);
            }
        }

        return (false, handles, root);
    }

    #endregion

    #region 命令行、打印与导出

    /// <summary>
    /// 运行 CAD 原生命令（例如 "LINE 0,0 100,100" 或 "ZOOM E"）
    /// </summary>
    public async Task<JsonElement> RunCommandAsync(string commandLine)
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/commands")
        {
            Content = JsonBody(new { cmd = commandLine })
        });
        return await ParseResponseAsync(resp);
    }

    /// <summary>
    /// 将图纸导出为 PDF
    /// </summary>
    public async Task PlotToPdfAsync(string outputPath, string layout = "Model")
    {
        var payload = new
        {
            path = Path.GetFullPath(outputPath).Replace('\\', '/'),
            layout = layout,
            fit = true,
            center = true
        };
        await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/plot")
        {
            Content = JsonBody(payload)
        });
    }

    /// <summary>
    /// 提取指定图元另存为独立 DWG/DXF (WBLOCK)
    /// </summary>
    public async Task WBlockAsync(string outputPath, IEnumerable<string> handles)
    {
        var payload = new
        {
            path = Path.GetFullPath(outputPath).Replace('\\', '/'),
            handles = handles.ToArray()
        };
        await SendSafeAsync(new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/wblock")
        {
            Content = JsonBody(payload)
        });
    }

    #endregion

    #region 私有辅助方法

    private async Task<HttpResponseMessage> SendSafeAsync(HttpRequestMessage req)
    {
        // ConfigureAwait(false)：库内部 await 不得捕获调用方 SynchronizationContext，
        // 否则任何同步等待本客户端的调用方（WPF UI 线程）都会与 HTTP 续体互等死锁
        var resp = await _http.SendAsync(req).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = "";
            try { errBody = await resp.Content.ReadAsStringAsync(); } catch { }

            string? errCode = null;
            string errMsg = $"CAD API 请求失败 [{(int)resp.StatusCode}]: {errBody}";

            try
            {
                using var doc = JsonDocument.Parse(errBody);
                if (doc.RootElement.TryGetProperty("code", out var codeElem))
                    errCode = codeElem.GetString();
                if (doc.RootElement.TryGetProperty("message", out var msgElem))
                    errMsg = msgElem.GetString() ?? errMsg;
            }
            catch { }

            throw new OpenCadStudioException(errMsg, errCode);
        }
        return resp;
    }

    private static async Task<JsonElement> ParseResponseAsync(HttpResponseMessage resp)
    {
        var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// 构造 JSON 请求体：Content-Length 定长，绝不使用 chunked。
    /// <para>
    /// 背景（2026.10 实测根因）：.NET 的 <c>JsonContent.Create</c> 从 .NET 10 起默认以
    /// <c>Transfer-Encoding: chunked</c> 发送请求体；而 OpenCADStudio 引擎（2026.39）
    /// 解析不了 chunked 请求体——会静默忽略整个 body：
    /// <list type="bullet">
    /// <item>POST /documents 带 template 时表现为 <c>result:{}</c>（新建空白文档、无 total，
    /// HTTP 201 不报错）——曾经表现为"curl 成功而 .NET 客户端确定性失败"的谜题；</item>
    /// <item>POST /query 时表现为忽略 offset/limit/detail，只返回默认首页
    /// （前 1000 条 summary、无 bounds、next_offset=1000）的半加载假象。</item>
    /// </list>
    /// curl、裸 socket、python 均发 Content-Length，所以一路正常。StringContent 可预先
    /// 计算长度，HttpClient 会自动发送 Content-Length，行为与 curl 一致。
    /// </para>
    /// </summary>
    private static HttpContent JsonBody(object payload)
        => new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    #endregion

    public void Dispose()
    {
        if (_ownsProcess && _cadProcess != null && !_cadProcess.HasExited)
        {
            // 必须先丢弃所有文档再结束进程：带脏文档强杀引擎会留下恢复日志，
            // 下一次冷启动进入 Recovery 模态，文档打开/图元提取行为异常
            // （实测：返回半加载的 summary 图元或 0 图元）。
            //
            // ★ 防死锁：同步等待 HTTP 前先 Task.Run 切到无 SynchronizationContext
            // 的线程。若在 WPF UI 线程上直接 GetResult()，HTTP 续体会排到被阻塞的
            // UI 线程后面永远排不到 → 死锁（2026-10-15 实测：CAD 导入成功后
            // UI 永久卡死、而 WebView2 绘图区因独立进程仍可操作）。
            // UI 调用方应优先用 await using 走 DisposeAsync，完全不阻塞。
            try
            {
                Task.Run(DiscardDocumentsBestEffortAsync).Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // 超时/异常都交由后面的强杀兜底
            }

            try
            {
                _cadProcess.Kill();
                _cadProcess.Dispose();
            }
            catch { }
        }
        _http.Dispose();
    }

    /// <summary>
    /// 异步释放：丢弃服务端文档后结束引擎进程（不保存）。
    /// <para>
    /// WPF 等带 SynchronizationContext 的宿主里，<c>using var</c> 会在 UI 线程上
    /// 同步跑完 <see cref="Dispose"/>；同步等待 HTTP（sync-over-async）会死锁。
    /// 因此 UI 调用方必须写 <c>await using var client = ...</c>。
    /// </para>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_ownsProcess && _cadProcess != null && !_cadProcess.HasExited)
        {
            try
            {
                await DiscardDocumentsBestEffortAsync().ConfigureAwait(false);
            }
            catch
            {
                // 忽略：交由强杀兜底
            }

            try
            {
                _cadProcess.Kill();
                _cadProcess.Dispose();
            }
            catch { }
        }
        _http.Dispose();
    }

    /// <summary>尽力丢弃服务端所有文档（discard=true，不保存）。单个文档失败不影响其余。</summary>
    private async Task DiscardDocumentsBestEffortAsync()
    {
        try
        {
            var docs = await GetDocumentsCoreAsync().ConfigureAwait(false);
            if (!docs.TryGetProperty("documents", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (var d in arr.EnumerateArray())
            {
                if (!d.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out var id))
                {
                    continue;
                }
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _http.DeleteAsync($"{_baseUrl}/documents/{id}?discard=true", cts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // 引擎无响应/文档已关闭：忽略，交由进程终止兜底
                }
            }
        }
        catch
        {
            // 引擎已崩溃或无响应：忽略
        }
    }

    /// <summary>文档列表读取（不捕获调用方同步上下文，供同步/异步释放路径安全共用）。</summary>
    private async Task<JsonElement> GetDocumentsCoreAsync()
    {
        var resp = await SendSafeAsync(new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/documents"))
            .ConfigureAwait(false);
        return await ParseResponseAsync(resp).ConfigureAwait(false);
    }
}