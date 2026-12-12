using Core.Enums;
using Core.Interfaces;
using Core.Models;
using ClosedXML.Excel;
using Confluent.Kafka;
using Microsoft.Data.Sqlite;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProtocolKit;
using Npgsql;
using Core.Services;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Core.Helpers;

namespace Tools.Services;

public interface IFlowService
{
    Task ExecuteAsync(FlowModel graph, IProgress<NodeExecutionEvent> progress, CancellationToken ct);
    event EventHandler<NodeExecutionEvent> NodeStateChanged;
}

public class NodeExecutionEvent
{
    public string NodeId { get; set; } = "";
    public NodeStatus Status { get; set; }
    public string Message { get; set; } = "";
    public long ElapsedMs { get; set; }
    public string ActiveConnectionId { get; set; } = "";
}

public class FlowService : IFlowService
{
    private readonly IPromptService? _promptService;
    private readonly IAgentFactory? _agentFactory;
    private readonly IFlowAutomation? _automation;
    private readonly IStorageService? _storage;
    private readonly IFlowScriptRunner? _scriptRunner;
    private readonly MqttClientFactory _mqttFactory = new();

    /// <summary>测试/宿主可通过此属性覆盖系统基础地址；默认读取用户配置的 Url。</summary>
    public string? BaseUrlOverride { get; set; }

    public event EventHandler<NodeExecutionEvent>? NodeStateChanged;

    public FlowService(
        IPromptService? promptService,
        IAgentFactory? agentFactory,
        IFlowAutomation? automation = null,
        IStorageService? storage = null,
        IFlowScriptRunner? scriptRunner = null)
    {
        _promptService = promptService;
        _agentFactory = agentFactory;
        _automation = automation;
        _storage = storage;
        _scriptRunner = scriptRunner;
    }

    public async Task ExecuteAsync(FlowModel graph, IProgress<NodeExecutionEvent> progress, CancellationToken ct)
    {
        OnUi(() =>
        {
            foreach (var conn in graph.Connections) conn.IsActive = false;
            foreach (var n in graph.Nodes)
            {
                n.Status = NodeStatus.Idle;
                n.ResultText = "";
                n.ExecutionMs = 0;
            }
        });

        graph.Status = TestFlowStatus.Running;

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };

        var ctx = new RunContext
        {
            Graph = graph,
            Progress = progress,
            Vars = new Dictionary<string, object>(graph.Variables),
            Ct = ct,
            Http = http,
            Cookies = cookies,
            BaseUrl = ResolveBaseUrl()
        };

        try
        {
            var start = graph.Nodes.FirstOrDefault(n => n.Type == NodeType.Trigger)
                        ?? graph.Nodes.FirstOrDefault(n => n.Type == NodeType.Start);

            // Trigger 未连线时退回 Start，避免空跑
            if (start?.Type == NodeType.Trigger &&
                !graph.Connections.Any(c => c.SourceNodeId == start.Id))
            {
                start = graph.Nodes.FirstOrDefault(n => n.Type == NodeType.Start) ?? start;
            }

            if (start == null)
                throw new InvalidOperationException("流程缺少 Trigger/Start 节点，无法开始执行");

            LogService.Instance.AddLog("Flow", $"开始执行: {graph.Name}", "notice");

            bool ok = await ExecuteSubgraphAsync(ctx, new[] { start.Id }, new HashSet<string>());

            bool passed = ok && !ctx.HasFailure;
            graph.Status = passed ? TestFlowStatus.Passed : TestFlowStatus.Failed;
            LogService.Instance.AddLog(
                "Flow",
                passed ? $"流程执行完成: {graph.Name}" : $"流程执行失败: {graph.Name}",
                passed ? "notice" : "error");
        }
        catch (OperationCanceledException)
        {
            graph.Status = TestFlowStatus.Failed;
            LogService.Instance.AddLog("Flow", "流程执行已取消", "warning");
            throw;
        }
        catch (Exception ex)
        {
            graph.Status = TestFlowStatus.Failed;
            LogService.Instance.AddLog("Flow", $"流程执行异常: {ex.Message}", "error");
            throw;
        }
        finally
        {
            await DisposeProtocolSessionsAsync(ctx);
            graph.LastModifiedDate = DateTime.Now;
        }
    }

    // ────────────────────────────── 图遍历 ──────────────────────────────

    private sealed class RunContext
    {
        public FlowModel Graph { get; set; } = null!;
        public IProgress<NodeExecutionEvent> Progress { get; set; } = null!;
        public Dictionary<string, object> Vars { get; set; } = new();
        public CancellationToken Ct { get; set; }
        public HttpClient Http { get; set; } = null!;
        public CookieContainer Cookies { get; set; } = null!;
        public string BaseUrl { get; set; } = "";
        public bool HasFailure { get; set; }
        public int Depth { get; set; }
        public HashSet<string> ActiveSubFlows { get; } = new();
        public Dictionary<string, MqttSession> MqttSessions { get; set; } = new();
        public Dictionary<string, WsSession> WsSessions { get; set; } = new();
        public Dictionary<string, TcpSession> TcpSessions { get; set; } = new();
        public Dictionary<string, UdpSession> UdpSessions { get; set; } = new();
        public Dictionary<string, KafkaSession> KafkaSessions { get; set; } = new();
        /// <summary>协议会话作用域：一次流程运行里同一条链路只建一次，运行结束整体释放。</summary>
        public IProtocolSessionScope? ProtocolScope { get; set; }
    }

    private readonly record struct NodeOutcome(
        bool Ok,
        string? PortId,
        List<string>? ExplicitTargets);

    /// <summary>
    /// 从给定入口节点执行子图。条件/分支只走匹配端口；遇到 stopIds 中的节点即停止（用于循环体/并行分支）。
    /// </summary>
    private async Task<bool> ExecuteSubgraphAsync(
        RunContext ctx,
        IEnumerable<string> startIds,
        HashSet<string> stopIds,
        int guard = 0)
    {
        if (guard > 2000)
            throw new InvalidOperationException("流程执行层数过深，可能存在环形连线");

        var queue = new Queue<string>(startIds.Where(id => !string.IsNullOrWhiteSpace(id)));
        var visited = new HashSet<string>();
        bool allOk = true;

        while (queue.Count > 0)
        {
            ctx.Ct.ThrowIfCancellationRequested();

            string nodeId = queue.Dequeue();
            if (stopIds.Contains(nodeId)) continue;
            if (!visited.Add(nodeId)) continue;

            var node = ctx.Graph.Nodes.FirstOrDefault(n => n.Id == nodeId);
            if (node == null) continue;

            var outcome = await ExecuteNodeAsync(ctx, node);
            if (!outcome.Ok)
            {
                allOk = false;
                continue;   // 失败节点不向下游传播
            }

            if (outcome.ExplicitTargets != null)
            {
                var targets = outcome.ExplicitTargets
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();
                ActivateConnections(ctx, ctx.Graph.Connections.Where(c =>
                    c.SourceNodeId == node.Id && targets.Contains(c.TargetNodeId)));
                foreach (var target in targets)
                    queue.Enqueue(target);
                continue;
            }

            var outEdges = ctx.Graph.Connections
                .Where(c => c.SourceNodeId == node.Id)
                .ToList();

            if (node.Type is NodeType.Condition or NodeType.Switch)
                outEdges = outEdges.Where(c => c.SourcePortId == outcome.PortId).ToList();

            ActivateConnections(ctx, outEdges);
            foreach (var conn in outEdges)
                queue.Enqueue(conn.TargetNodeId);
        }

        return allOk && !ctx.HasFailure;
    }

    private async Task<NodeOutcome> ExecuteNodeAsync(RunContext ctx, FlowNode node)
    {
        var sw = Stopwatch.StartNew();
        OnUi(() =>
        {
            node.Status = NodeStatus.Running;
            node.ResultText = "";
        });
        Notify(ctx.Progress, node.Id, NodeStatus.Running, "正在执行...", 0);

        try
        {
            if (node.Type == NodeType.Loop)
            {
                var targets = await ExecuteLoopAsync(ctx, node);
                return new NodeOutcome(node.Status == NodeStatus.Success, null, targets);
            }

            if (node.Type == NodeType.Parallel)
            {
                var targets = await ExecuteParallelAsync(ctx, node);
                return new NodeOutcome(node.Status == NodeStatus.Success, null, targets);
            }

            if (node.Type == NodeType.SubFlow)
            {
                bool ok = await ExecuteSubFlowAsync(ctx, node);
                sw.Stop();
                OnUi(() =>
                {
                    node.ExecutionMs = sw.ElapsedMilliseconds;
                    node.Status = ok ? NodeStatus.Success : NodeStatus.Failed;
                });
                if (!ok) ctx.HasFailure = true;
                Notify(ctx.Progress, node.Id, node.Status, node.ResultText, sw.ElapsedMilliseconds);
                return new NodeOutcome(ok, null, null);
            }

            string? portId = await InternalExecuteNodeAsync(ctx, node);

            sw.Stop();
            OnUi(() =>
            {
                node.ExecutionMs = sw.ElapsedMilliseconds;
                node.Status = NodeStatus.Success;
            });
            Notify(ctx.Progress, node.Id, NodeStatus.Success, node.ResultText, sw.ElapsedMilliseconds);

            return new NodeOutcome(true, portId, null);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            OnUi(() =>
            {
                node.Status = NodeStatus.Skipped;
                node.ExecutionMs = sw.ElapsedMilliseconds;
            });
            Notify(ctx.Progress, node.Id, NodeStatus.Skipped, "已取消", sw.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            ctx.HasFailure = true;
            OnUi(() =>
            {
                node.Status = NodeStatus.Failed;
                node.ResultText = ex.Message;
                node.ExecutionMs = sw.ElapsedMilliseconds;
            });
            Notify(ctx.Progress, node.Id, NodeStatus.Failed, ex.Message, sw.ElapsedMilliseconds);
            return new NodeOutcome(false, null, null);
        }
    }

    private async Task<string?> InternalExecuteNodeAsync(RunContext ctx, FlowNode node)
    {
        return node.Type switch
        {
            NodeType.Trigger => await ExecTrigger(node),
            NodeType.Start => await ExecStart(node),
            NodeType.End => await ExecEnd(node),
            NodeType.HttpRequest => await ExecHttpRequest(ctx, node),
            NodeType.Login => await ExecLogin(ctx, node),
            NodeType.Mqtt => await ExecMqtt(ctx, node),
            NodeType.WebSocket => await ExecWebSocket(ctx, node),
            NodeType.FileData => await ExecFileData(ctx, node),
            NodeType.Process => await ExecProcess(ctx, node),
            NodeType.TcpUdp => await ExecTcpUdp(ctx, node),
            NodeType.Kafka => await ExecKafka(ctx, node),
            NodeType.Protocol => await ExecProtocol(ctx, node),
            NodeType.Assertion => await ExecAssertion(ctx, node),
            NodeType.Condition => ExecCondition(ctx, node),
            NodeType.Switch => ExecSwitch(ctx, node),
            NodeType.Delay => await ExecDelay(node, ctx.Ct),
            NodeType.Log => await ExecLog(ctx, node),
            NodeType.Database => await ExecDatabase(ctx, node),
            NodeType.AiStep => await ExecAiStep(ctx, node),
            NodeType.Script => await ExecScript(ctx, node),
            NodeType.SetVariable => await ExecSetVariable(ctx, node),
            NodeType.Extractor => await ExecExtractor(ctx, node),
            NodeType.JsonProcess => await ExecJsonProcess(ctx, node),
            NodeType.Input => await ExecInput(ctx, node),
            NodeType.Form => await ExecForm(ctx, node),

            NodeType.BrowserOpen => await ExecBrowserOpen(ctx, node),
            NodeType.Navigate => await ExecNavigate(ctx, node),
            NodeType.FindElement => await ExecFindElement(ctx, node),
            NodeType.Click => await ExecClick(ctx, node),
            NodeType.Select => await ExecSelect(ctx, node),
            NodeType.UploadFile => await ExecUploadFile(ctx, node),
            NodeType.WaitElement => await ExecWaitElement(ctx, node),
            NodeType.Scroll => await ExecScroll(ctx, node),
            NodeType.GetText => await ExecGetText(ctx, node),
            NodeType.GetAttribute => await ExecGetAttribute(ctx, node),
            NodeType.Screenshot => await ExecScreenshot(ctx, node),
            NodeType.CloseBrowser => await ExecCloseBrowser(ctx, node),
            NodeType.ParallelJoin => null,

            _ => null
        };
    }

    // ────────────────────────────── 循环 / 并行 / 子流程 ──────────────────────────────

    private async Task<List<string>> ExecuteLoopAsync(RunContext ctx, FlowNode loop)
    {
        var outEdges = ctx.Graph.Connections
            .Where(c => c.SourceNodeId == loop.Id)
            .ToList();

        var bodyEdges = outEdges.Where(c => IsLoopBodyEdge(loop, c)).ToList();
        var exitEdges = outEdges.Where(c => !bodyEdges.Contains(c)).ToList();

        // 兼容旧图：未使用 _loop/_out 端口时，第一条连线视为循环体
        if (bodyEdges.Count == 0 && outEdges.Count > 0)
        {
            bodyEdges.Add(outEdges[0]);
            exitEdges = outEdges.Skip(1).ToList();
        }

        var bodyTargets = bodyEdges.Select(c => c.TargetNodeId).Distinct().ToList();
        var exitTargets = exitEdges.Select(c => c.TargetNodeId).Distinct().ToList();
        var stop = new HashSet<string>(exitTargets) { loop.Id };

        var items = TryGetLoopItems(ctx, loop);
        int count = items?.Count ?? Math.Max(0, loop.Config.LoopCount);

        string indexVar = !string.IsNullOrWhiteSpace(loop.Config.LoopVariable)
            ? loop.Config.LoopVariable
            : !string.IsNullOrWhiteSpace(loop.Config.OutputVariable)
                ? loop.Config.OutputVariable
                : "i";

        if (bodyTargets.Count == 0 || count == 0)
        {
            OnUi(() =>
            {
                loop.ResultText = bodyTargets.Count == 0
                    ? "循环体未连线，已跳过"
                    : $"循环次数为 0，已跳过";
                loop.Status = NodeStatus.Success;
            });
            Notify(ctx.Progress, loop.Id, NodeStatus.Success, loop.ResultText, 0);
            return exitTargets;
        }

        for (int i = 0; i < count; i++)
        {
            ctx.Ct.ThrowIfCancellationRequested();

            object indexValue = items != null ? items[i] : i;
            ctx.Vars["__loop_index__"] = i;
            ctx.Vars["__loop_item__"] = indexValue;
            ctx.Vars[indexVar] = indexValue;

            OnUi(() =>
            {
                loop.Status = NodeStatus.Running;
                loop.ResultText = $"第 {i + 1}/{count} 次循环";
            });
            Notify(ctx.Progress, loop.Id, NodeStatus.Running, loop.ResultText, 0);

            ActivateConnections(ctx, bodyEdges);
            bool ok = await ExecuteSubgraphAsync(ctx, bodyTargets, stop);
            if (!ok || ctx.HasFailure)
            {
                OnUi(() =>
                {
                    loop.Status = NodeStatus.Failed;
                    loop.ResultText = $"第 {i + 1} 次循环体执行失败";
                });
                ctx.HasFailure = true;
                Notify(ctx.Progress, loop.Id, NodeStatus.Failed, loop.ResultText, 0);
                return new List<string>();
            }
        }

        OnUi(() =>
        {
            loop.Status = NodeStatus.Success;
            loop.ResultText = $"循环完成: 共 {count} 次";
        });
        Notify(ctx.Progress, loop.Id, NodeStatus.Success, loop.ResultText, 0);
        return exitTargets;
    }

    private static bool IsLoopBodyEdge(FlowNode loop, FlowConnection c)
    {
        string port = c.SourcePortId ?? "";
        if (port.Equals($"{loop.Id}_loop", StringComparison.OrdinalIgnoreCase)) return true;
        if (port.EndsWith("_loop", StringComparison.OrdinalIgnoreCase)) return true;
        if (port.EndsWith("_out", StringComparison.OrdinalIgnoreCase)) return false;
        if (c.Label.Contains("循环") || c.Label.Equals("loop", StringComparison.OrdinalIgnoreCase)
            || c.Label.Equals("body", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static List<object>? TryGetLoopItems(RunContext ctx, FlowNode loop)
    {
        string source = loop.Config.LoopDataSource;
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (!ctx.Vars.TryGetValue(source, out var value)) return null;

        try
        {
            var array = Newtonsoft.Json.Linq.JArray.Parse(value?.ToString() ?? "");
            return array.Select(t => (object)t.ToString()).ToList();
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<string>> ExecuteParallelAsync(RunContext ctx, FlowNode parallel)
    {
        var targets = ctx.Graph.Connections
            .Where(c => c.SourceNodeId == parallel.Id)
            .Select(c => c.TargetNodeId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct()
            .ToList();

        if (targets.Count == 0)
        {
            OnUi(() =>
            {
                parallel.Status = NodeStatus.Success;
                parallel.ResultText = "并行节点没有分支，已跳过";
            });
            return new List<string>();
        }

        var join = FindNearestJoin(ctx.Graph, targets);
        var stop = join != null ? new HashSet<string> { join.Id } : new HashSet<string>();

        ActivateConnections(ctx, ctx.Graph.Connections.Where(c =>
            c.SourceNodeId == parallel.Id && targets.Contains(c.TargetNodeId)));

        bool allOk = true;
        foreach (var target in targets)
        {
            ctx.Ct.ThrowIfCancellationRequested();
            OnUi(() =>
            {
                parallel.Status = NodeStatus.Running;
                parallel.ResultText = $"并行分支执行中 ({targets.IndexOf(target) + 1}/{targets.Count})";
            });
            Notify(ctx.Progress, parallel.Id, NodeStatus.Running, parallel.ResultText, 0);

            bool ok = await ExecuteSubgraphAsync(ctx, new[] { target }, stop);
            allOk &= ok;
        }

        if (!allOk || ctx.HasFailure)
        {
            OnUi(() =>
            {
                parallel.Status = NodeStatus.Failed;
                parallel.ResultText = "并行分支存在失败节点";
            });
            ctx.HasFailure = true;
            Notify(ctx.Progress, parallel.Id, NodeStatus.Failed, parallel.ResultText, 0);
            return new List<string>();
        }

        OnUi(() =>
        {
            parallel.Status = NodeStatus.Success;
            parallel.ResultText = $"{targets.Count} 个并行分支已执行";
        });
        Notify(ctx.Progress, parallel.Id, NodeStatus.Success, parallel.ResultText, 0);

        return join != null ? new List<string> { join.Id } : new List<string>();
    }

    private static FlowNode? FindNearestJoin(FlowModel graph, List<string> starts)
    {
        var queue = new Queue<(string id, int level)>();
        foreach (var id in starts) queue.Enqueue((id, 0));

        var visited = new HashSet<string>();
        FlowNode? best = null;
        int bestLevel = int.MaxValue;

        while (queue.Count > 0)
        {
            var (id, level) = queue.Dequeue();
            if (!visited.Add(id)) continue;

            var node = graph.Nodes.FirstOrDefault(n => n.Id == id);
            if (node == null) continue;

            if (node.Type == NodeType.ParallelJoin && level < bestLevel)
            {
                best = node;
                bestLevel = level;
                continue;
            }

            foreach (var next in graph.Connections.Where(c => c.SourceNodeId == id))
                queue.Enqueue((next.TargetNodeId, level + 1));
        }

        return best;
    }

    private async Task<bool> ExecuteSubFlowAsync(RunContext ctx, FlowNode node)
    {
        string subId = node.Config.SubFlowId?.Trim() ?? "";
        if (string.IsNullOrEmpty(subId))
            throw new InvalidOperationException("子流程节点未配置 SubFlowId");

        if (ctx.Depth >= 5)
            throw new InvalidOperationException("子流程嵌套超过 5 层，已中止");

        if (ctx.ActiveSubFlows.Contains(subId))
            throw new InvalidOperationException($"检测到子流程循环调用: {subId}");

        var subGraph = _storage?.GetFlowGraphs()
            .FirstOrDefault(g => g.Id == subId
                              || string.Equals(g.Name, subId, StringComparison.OrdinalIgnoreCase));

        if (subGraph == null)
            throw new InvalidOperationException($"未找到子流程: {subId}");

        var start = subGraph.Nodes.FirstOrDefault(n => n.Type == NodeType.Trigger)
                    ?? subGraph.Nodes.FirstOrDefault(n => n.Type == NodeType.Start);

        if (start == null)
            throw new InvalidOperationException($"子流程 {subGraph.Name} 缺少 Start 节点");

        var child = new RunContext
        {
            Graph = subGraph,
            Progress = ctx.Progress,
            Vars = ctx.Vars,
            Ct = ctx.Ct,
            Http = ctx.Http,
            Cookies = ctx.Cookies,
            BaseUrl = ctx.BaseUrl,
            Depth = ctx.Depth + 1,
            MqttSessions = ctx.MqttSessions,
            WsSessions = ctx.WsSessions,
            TcpSessions = ctx.TcpSessions,
            UdpSessions = ctx.UdpSessions,
            KafkaSessions = ctx.KafkaSessions,
            ProtocolScope = ctx.ProtocolScope
        };
        foreach (var active in ctx.ActiveSubFlows) child.ActiveSubFlows.Add(active);
        child.ActiveSubFlows.Add(subId);

        bool ok = await ExecuteSubgraphAsync(child, new[] { start.Id }, new HashSet<string>());

        node.ResultText = ok ? $"子流程执行成功: {subGraph.Name}" : $"子流程执行失败: {subGraph.Name}";
        if (!ok) ctx.HasFailure = true;
        LogService.Instance.AddLog("SubFlow", node.ResultText, ok ? "notice" : "error");
        return ok;
    }

    // ────────────────────────────── 基础节点 ──────────────────────────────

    private Task<string?> ExecStart(FlowNode n)
    {
        n.ResultText = "流程开始";
        LogService.Instance.AddLog("Start", "流程开始执行", "notice");
        return Task.FromResult<string?>(null);
    }

    private Task<string?> ExecEnd(FlowNode n)
    {
        n.ResultText = "流程结束";
        LogService.Instance.AddLog("End", "流程执行结束", "notice");
        return Task.FromResult<string?>(null);
    }

    private Task<string?> ExecTrigger(FlowNode n)
    {
        n.ResultText = n.Config.TriggerMode == "Manual" ? "手动触发" : "定时触发";
        LogService.Instance.AddLog("Trigger", $"触发器激活: {n.ResultText}", "notice");
        return Task.FromResult<string?>(null);
    }

    private Task<string?> ExecDelay(FlowNode n, CancellationToken ct)
    {
        int ms = Math.Max(0, n.Config.DelayMs);
        LogService.Instance.AddLog("Delay", $"等待 {ms}ms", "notice");
        return DelayAndSetAsync(n, ms, ct);
    }

    private async Task<string?> DelayAndSetAsync(FlowNode n, int ms, CancellationToken ct)
    {
        await Task.Delay(ms, ct);
        n.ResultText = $"已等待 {ms}ms";
        return null;
    }

    private Task<string?> ExecLog(RunContext ctx, FlowNode n)
    {
        var resolved = ResolveTemplate(n.Config.LogMessage, ctx.Vars);
        n.ResultText = resolved;
        LogService.Instance.AddLog("Log", resolved, "notice");
        return Task.FromResult<string?>(null);
    }

    private Task<string?> ExecSetVariable(RunContext ctx, FlowNode n)
    {
        string name = n.Config.VariableName?.Trim() ?? "";
        if (string.IsNullOrEmpty(name))
            throw new InvalidOperationException("SetVariable 节点未配置变量名");

        var value = ResolveTemplate(n.Config.VariableValue, ctx.Vars);
        ctx.Vars[name] = value;

        if (!string.IsNullOrWhiteSpace(n.Config.OutputVariable))
            ctx.Vars[n.Config.OutputVariable] = value;

        n.ResultText = $"{name} = {value}";
        return Task.FromResult<string?>(null);
    }

    private Task<string?> ExecExtractor(RunContext ctx, FlowNode n)
    {
        string sourceKey = string.IsNullOrWhiteSpace(n.Config.ExtractorSource)
            ? "__last_response__"
            : n.Config.ExtractorSource;

        string source;
        if (ctx.Vars.TryGetValue(sourceKey, out var value))
            source = value?.ToString() ?? "";
        else if (sourceKey.StartsWith("$") && ctx.Vars.TryGetValue("__last_response__", out var last))
            source = last?.ToString() ?? "";
        else
            source = sourceKey;   // 允许直接对字面量做正则

        string pattern = ResolveTemplate(n.Config.ExtractorPattern, ctx.Vars);
        string? result = n.Config.ExtractorType switch
        {
            "Regex" => Regex.Match(source, pattern) is { Success: true } m
                ? (m.Groups.Count > 1 ? m.Groups[1].Value : m.Value)
                : null,
            "XPath" => ExtractXPathValue(source, pattern),
            _ => ExtractJsonValue(source, pattern) ?? ExtractByJsonPath(source, pattern)
        };

        if (result == null)
            throw new InvalidOperationException(
                $"提取失败: 类型={n.Config.ExtractorType}, 表达式={pattern}");

        if (!string.IsNullOrWhiteSpace(n.Config.OutputVariable))
            ctx.Vars[n.Config.OutputVariable] = result;

        n.ResultText = result.Length > 80 ? $"提取结果: {result[..80]}..." : $"提取结果: {result}";
        return Task.FromResult<string?>(null);
    }

    private Task<string?> ExecJsonProcess(RunContext ctx, FlowNode n)
    {
        var input = ResolveTemplate(n.Config.HttpBody, ctx.Vars);
        if (string.IsNullOrWhiteSpace(input) && ctx.Vars.TryGetValue("__last_response__", out var last))
            input = last?.ToString() ?? "";

        if (string.IsNullOrWhiteSpace(input))
            throw new InvalidOperationException("JsonProcess 没有可处理的 JSON 内容");

        input = Regex.Unescape(input);

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(input);
            var formatted = System.Text.Json.JsonSerializer.Serialize(
                doc.RootElement,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            if (!string.IsNullOrWhiteSpace(n.Config.OutputVariable))
                ctx.Vars[n.Config.OutputVariable] = formatted;

            ctx.Vars["__last_response__"] = formatted;
            n.ResultText = $"格式化完成，{formatted.Length} 字符";
            return Task.FromResult<string?>(null);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"JSON 处理失败: {ex.Message}");
        }
    }

    private Task<string?> ExecScript(RunContext ctx, FlowNode n)
    {
        if (_scriptRunner == null)
            throw new InvalidOperationException("未配置脚本执行器，无法执行 Script 节点");

        return ExecScriptCoreAsync(ctx, n);
    }

    private async Task<string?> ExecScriptCoreAsync(RunContext ctx, FlowNode n)
    {
        var code = ResolveTemplate(n.Config.ScriptCode, ctx.Vars);
        if (string.IsNullOrWhiteSpace(code))
            throw new InvalidOperationException("Script 节点脚本为空");

        var result = await _scriptRunner!.ExecuteAsync(code, ctx.Vars, ctx.Ct);

        if (!string.IsNullOrWhiteSpace(n.Config.OutputVariable))
            ctx.Vars[n.Config.OutputVariable] = result;

        n.ResultText = string.IsNullOrEmpty(result)
            ? "脚本执行完成"
            : $"脚本结果: {(result.Length > 80 ? result[..80] + "..." : result)}";
        return null;
    }

    private async Task<string?> ExecAiStep(RunContext ctx, FlowNode n)
    {
        if (_promptService == null || _agentFactory == null)
            throw new InvalidOperationException("AI 服务未配置，无法执行 AiStep 节点");

        var prompt = ResolveTemplate(n.Config.AiPrompt, ctx.Vars);
        var lastResp = ctx.Vars.TryGetValue("__last_response__", out var r) ? r?.ToString() ?? "" : "";

        var systemPrompt = $"""
            最新API响应: {lastResp}
            分析任务: {prompt}
            期望输出: {n.Config.AiExpectedOutput}
            请以简洁方式返回分析结论。
            """;

        LogService.Instance.AddLog("AI", $"调用AI分析: {Truncate(prompt, 30)}", "notice");

        var agent = _agentFactory.CreateGeneralAgent("ApiAgent", "你是一个API测试专家，帮助分析接口响应结果。");
        var result = await agent.SendAsync(systemPrompt);

        ctx.Vars[$"ai_{n.Id}"] = result;
        if (!string.IsNullOrWhiteSpace(n.Config.OutputVariable))
            ctx.Vars[n.Config.OutputVariable] = result;

        n.ResultText = Truncate(result, 120);
        return null;
    }

    // ────────────────────────────── HTTP / 登录 / 断言 / 分支 ──────────────────────────────

    private async Task<string?> ExecHttpRequest(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string url = ResolveUrl(cfg.HttpUrl, ctx, "HTTP 请求");
        string method = ResolveTemplate(cfg.HttpMethod, ctx.Vars).Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(method)) method = "GET";

        string body = ResolveTemplate(cfg.HttpBody, ctx.Vars);

        using var request = new HttpRequestMessage(new HttpMethod(method), url);

        if (ctx.Vars.TryGetValue("__token__", out var token) && token != null
            && !string.IsNullOrWhiteSpace(token.ToString()))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.ToString());
        }

        foreach (var header in cfg.HttpHeaders.Where(h => h.IsEnabled && !string.IsNullOrWhiteSpace(h.Key)))
            request.Headers.TryAddWithoutValidation(header.Key, ResolveTemplate(header.Value, ctx.Vars));

        if (!string.IsNullOrEmpty(body) && method != "GET" && method != "HEAD")
        {
            string? contentType = cfg.HttpHeaders
                .FirstOrDefault(h => h.IsEnabled
                    && h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value;
            request.Content = new StringContent(
                body,
                Encoding.UTF8,
                string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType);
        }

        LogService.Instance.AddLog("HTTP", $"{method} {url}", "notice");

        using var response = await ctx.Http.SendAsync(request, ctx.Ct);
        string content = await response.Content.ReadAsStringAsync(ctx.Ct);

        ctx.Vars["__last_response__"] = content;
        ctx.Vars["__last_status_code__"] = (int)response.StatusCode;

        if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
            ctx.Vars[cfg.OutputVariable] = content;

        node.ResultText = $"状态码: {(int)response.StatusCode} | 长度: {content.Length}字节";
        LogService.Instance.AddLog("HTTP", node.ResultText,
            response.IsSuccessStatusCode ? "notice" : "warning");

        return null;
    }

    private async Task<string?> ExecLogin(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string rawUrl = !string.IsNullOrWhiteSpace(cfg.LoginUrl) ? cfg.LoginUrl : cfg.HttpUrl;
        string url = ResolveUrl(rawUrl, ctx, "登录");

        var userConfig = _storage?.ConfigModel?.UserConfig;
        string username = string.IsNullOrWhiteSpace(cfg.Username)
            ? userConfig?.Username ?? ""
            : cfg.Username;
        string password = string.IsNullOrWhiteSpace(cfg.Password)
            ? userConfig?.Password ?? ""
            : cfg.Password;

        string body = ResolveTemplate(cfg.HttpBody, ctx.Vars);
        if (string.IsNullOrWhiteSpace(body))
        {
            body = JsonConvert.SerializeObject(new { username, password });
        }

        LogService.Instance.AddLog("Login", $"正在登录: {url} | 用户: {username}", "notice");

        using var response = await ctx.Http.PostAsync(
            url,
            new StringContent(body, Encoding.UTF8, "application/json"),
            ctx.Ct);

        string content = await response.Content.ReadAsStringAsync(ctx.Ct);
        ctx.Vars["__last_response__"] = content;
        ctx.Vars["__last_status_code__"] = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"登录失败: HTTP {(int)response.StatusCode} {Truncate(content, 200)}");

        string? token = ExtractLoginToken(content, cfg.TokenPath);
        var cookies = ExtractResponseCookies(response);

        if (!string.IsNullOrWhiteSpace(token))
        {
            ctx.Vars["__token__"] = token;
            ctx.Vars["__login_token__"] = token;
        }

        if (cookies.Count > 0)
            ctx.Vars["__cookies__"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));

        if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
            ctx.Vars[cfg.OutputVariable] = content;

        string authNote = "";
        if (_automation != null)
        {
            try
            {
                var auth = await _automation.SetAuthAsync(token, cookies, ctx.BaseUrl, ctx.Ct);
                if (!auth.Success) authNote = $" | 浏览器鉴权同步失败: {auth.Message}";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { authNote = $" | 浏览器鉴权同步失败: {ex.Message}"; }
        }

        node.ResultText = string.IsNullOrWhiteSpace(token)
            ? $"登录成功 | 未提取到 Token | Cookie {cookies.Count} 个{authNote}"
            : $"登录成功 | Token 已保存 ({Truncate(token, 16)}) | Cookie {cookies.Count} 个{authNote}";

        LogService.Instance.AddLog("Login", node.ResultText, authNote.Length > 0 ? "warning" : "notice");
        return null;
    }

    // ────────────────────────────── MQTT / WebSocket ──────────────────────────────

    private sealed record ReceivedMessage(string Topic, string Payload);

    private sealed class MqttSession : IDisposable
    {
        public IMqttClient Client { get; }
        public string ClientId { get; }
        public ConcurrentQueue<ReceivedMessage> Messages { get; } = new();
        public SemaphoreSlim Signal { get; } = new(0);

        public MqttSession(IMqttClient client, string clientId)
        {
            Client = client;
            ClientId = clientId;
        }

        public void Dispose()
        {
            try { Client.Dispose(); } catch { }
            try { Signal.Dispose(); } catch { }
        }
    }

    private sealed class WsSession : IDisposable
    {
        public ClientWebSocket Socket { get; }
        public ConcurrentQueue<ReceivedMessage> Messages { get; } = new();
        public SemaphoreSlim Signal { get; } = new(0);
        public CancellationTokenSource ReceiveCts { get; } = new();

        public WsSession(ClientWebSocket socket) => Socket = socket;

        public void Dispose()
        {
            try { ReceiveCts.Dispose(); } catch { }
            try { Socket.Dispose(); } catch { }
            try { Signal.Dispose(); } catch { }
        }
    }

    private async Task<string?> ExecMqtt(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string op = (cfg.MqttOperation ?? "").Trim();
        string name = string.IsNullOrWhiteSpace(cfg.MqttConnectionName) ? "default" : cfg.MqttConnectionName.Trim();

        switch (op.ToLowerInvariant())
        {
            case "connect":
            {
                if (ctx.MqttSessions.TryGetValue(name, out var old))
                {
                    await DisposeMqttSessionAsync(old);
                    ctx.MqttSessions.Remove(name);
                }

                var session = await ConnectMqttAsync(ctx, node, name);
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = session.ClientId;
                node.ResultText = $"MQTT 已连接 | 连接名: {name} | ClientId: {session.ClientId}";
                return null;
            }

            case "publish":
            {
                var session = await EnsureMqttAsync(ctx, node, name);
                string topic = ResolveTemplate(cfg.MqttTopic, ctx.Vars).Trim();
                if (string.IsNullOrWhiteSpace(topic))
                    throw new InvalidOperationException("MQTT 发布节点未配置 Topic");

                string payload = ResolveTemplate(cfg.MqttPayload, ctx.Vars);
                var message = new MqttApplicationMessageBuilder()
                    .WithTopic(topic)
                    .WithPayload(Encoding.UTF8.GetBytes(payload))
                    .WithQualityOfServiceLevel(ToMqttQos(cfg.MqttQos))
                    .WithRetainFlag(cfg.MqttRetain)
                    .Build();

                await session.Client.PublishAsync(message, ctx.Ct);
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = payload;
                node.ResultText = $"MQTT 已发布 [{topic}] {Truncate(payload, 120)}";
                return null;
            }

            case "subscribe":
            case "receive":
            {
                var session = await EnsureMqttAsync(ctx, node, name);
                var topics = SplitTopics(cfg.MqttTopic);
                if (topics.Count == 0)
                    throw new InvalidOperationException("MQTT 订阅节点未配置 Topic");

                foreach (var topic in topics)
                {
                    await session.Client.SubscribeAsync(new MqttTopicFilterBuilder()
                        .WithTopic(topic)
                        .WithQualityOfServiceLevel(ToMqttQos(cfg.MqttQos))
                        .Build(), ctx.Ct);
                }

                int timeoutMs = NormalizeTimeout(cfg.MqttTimeoutMs);
                var received = await WaitForMessageAsync(session.Messages, session.Signal, timeoutMs, ctx.Ct);
                if (received == null)
                    throw new TimeoutException($"MQTT 订阅超时（{timeoutMs}ms）: {string.Join(", ", topics)}");

                ctx.Vars["__last_response__"] = received.Payload;
                ctx.Vars["__last_mqtt_topic__"] = received.Topic;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = received.Payload;
                node.ResultText = $"MQTT 收到 [{received.Topic}] {Truncate(received.Payload, 120)}";
                return null;
            }

            case "disconnect":
            case "close":
            {
                if (ctx.MqttSessions.TryGetValue(name, out var session))
                {
                    await DisposeMqttSessionAsync(session);
                    ctx.MqttSessions.Remove(name);
                }
                node.ResultText = $"MQTT 已断开 | 连接名: {name}";
                return null;
            }

            default:
                throw new InvalidOperationException(
                    $"未知的 MQTT 操作: {op}（支持 Connect / Publish / Subscribe / Disconnect）");
        }
    }

    private async Task<MqttSession> EnsureMqttAsync(RunContext ctx, FlowNode node, string name)
    {
        if (ctx.MqttSessions.TryGetValue(name, out var existing))
        {
            if (existing.Client.IsConnected) return existing;
            await DisposeMqttSessionAsync(existing);
            ctx.MqttSessions.Remove(name);
        }
        return await ConnectMqttAsync(ctx, node, name);
    }

    private async Task<MqttSession> ConnectMqttAsync(RunContext ctx, FlowNode node, string name)
    {
        var cfg = node.Config;
        string server = ResolveTemplate(cfg.MqttServer, ctx.Vars).Trim();
        if (string.IsNullOrWhiteSpace(server))
            throw new InvalidOperationException("MQTT 节点未配置 Broker 地址");

        if (!server.Contains("://", StringComparison.Ordinal))
            server = "mqtt://" + server;
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) ||
            !(uri.Scheme.Equals("mqtt", StringComparison.OrdinalIgnoreCase) ||
              uri.Scheme.Equals("mqtts", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"MQTT 地址无效: {server}（示例: mqtt://127.0.0.1:1883）");

        bool useTls = uri.Scheme.Equals("mqtts", StringComparison.OrdinalIgnoreCase);
        int port = uri.Port > 0 ? uri.Port : useTls ? 8883 : 1883;

        string clientId = ResolveTemplate(cfg.MqttClientId, ctx.Vars).Trim();
        if (string.IsNullOrWhiteSpace(clientId))
            clientId = "flow-" + Guid.NewGuid().ToString("N")[..8];

        var session = new MqttSession(_mqttFactory.CreateMqttClient(), clientId);

        session.Client.ApplicationMessageReceivedAsync += e =>
        {
            try
            {
                session.Messages.Enqueue(new ReceivedMessage(
                    e.ApplicationMessage.Topic,
                    e.ApplicationMessage.ConvertPayloadToString()));
                session.Signal.Release();
            }
            catch { }
            return Task.CompletedTask;
        };

        session.Client.DisconnectedAsync += _ =>
        {
            try { session.Signal.Release(); } catch { }
            return Task.CompletedTask;
        };

        try
        {
            var builder = new MqttClientOptionsBuilder()
                .WithTcpServer(uri.Host, port)
                .WithClientId(clientId)
                .WithProtocolVersion(MqttProtocolVersion.V311)
                .WithCleanSession()
                .WithKeepAlivePeriod(TimeSpan.FromSeconds(30));

            if (useTls)
                builder.WithTlsOptions(o => o.UseTls().WithAllowUntrustedCertificates());

            string username = ResolveTemplate(cfg.MqttUsername, ctx.Vars);
            if (!string.IsNullOrWhiteSpace(username))
                builder.WithCredentials(username, ResolveTemplate(cfg.MqttPassword, ctx.Vars));

            await session.Client.ConnectAsync(builder.Build(), ctx.Ct);
            ctx.MqttSessions[name] = session;
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static async Task DisposeMqttSessionAsync(MqttSession session)
    {
        try
        {
            if (session.Client.IsConnected)
                await session.Client.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { }
        finally { session.Dispose(); }
    }

    private async Task<string?> ExecWebSocket(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string op = (cfg.WsOperation ?? "").Trim();
        string name = string.IsNullOrWhiteSpace(cfg.WsConnectionName) ? "default" : cfg.WsConnectionName.Trim();

        switch (op.ToLowerInvariant())
        {
            case "connect":
            {
                if (ctx.WsSessions.TryGetValue(name, out var old))
                {
                    await DisposeWsSessionAsync(old);
                    ctx.WsSessions.Remove(name);
                }

                var session = await ConnectWsAsync(ctx, node, name);
                node.ResultText = $"WebSocket 已连接 | 连接名: {name}";
                return null;
            }

            case "send":
            {
                var session = await EnsureWsAsync(ctx, node, name);
                string payload = ResolveTemplate(cfg.WsSendMessage, ctx.Vars);
                await session.Socket.SendAsync(
                    new ArraySegment<byte>(Encoding.UTF8.GetBytes(payload)),
                    WebSocketMessageType.Text, true, ctx.Ct);
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = payload;
                node.ResultText = $"WebSocket 已发送 {Truncate(payload, 120)}";
                return null;
            }

            case "receive":
            {
                var session = await EnsureWsAsync(ctx, node, name);
                int timeoutMs = NormalizeTimeout(cfg.WsTimeoutMs);
                var received = await WaitForMessageAsync(session.Messages, session.Signal, timeoutMs, ctx.Ct);
                if (received == null)
                    throw new TimeoutException($"WebSocket 接收超时（{timeoutMs}ms）");

                ctx.Vars["__last_response__"] = received.Payload;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = received.Payload;
                node.ResultText = $"WebSocket 收到 {Truncate(received.Payload, 120)}";
                return null;
            }

            case "close":
            {
                if (ctx.WsSessions.TryGetValue(name, out var session))
                {
                    await DisposeWsSessionAsync(session);
                    ctx.WsSessions.Remove(name);
                }
                node.ResultText = $"WebSocket 已关闭 | 连接名: {name}";
                return null;
            }

            default:
                throw new InvalidOperationException(
                    $"未知的 WebSocket 操作: {op}（支持 Connect / Send / Receive / Close）");
        }
    }

    private async Task<WsSession> EnsureWsAsync(RunContext ctx, FlowNode node, string name)
    {
        if (ctx.WsSessions.TryGetValue(name, out var existing))
        {
            if (existing.Socket.State == WebSocketState.Open) return existing;
            await DisposeWsSessionAsync(existing);
            ctx.WsSessions.Remove(name);
        }
        return await ConnectWsAsync(ctx, node, name);
    }

    private async Task<WsSession> ConnectWsAsync(RunContext ctx, FlowNode node, string name)
    {
        string url = ResolveTemplate(node.Config.WsUrl, ctx.Vars).Trim();
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("WebSocket 节点未配置 URL");

        if (!url.Contains("://", StringComparison.Ordinal))
            url = "ws://" + url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "ws" + url[4..];
        else if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "wss" + url[5..];

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "ws" || uri.Scheme == "wss"))
            throw new InvalidOperationException($"WebSocket 地址无效: {url}（示例: ws://127.0.0.1:9001/ws）");

        var socket = new ClientWebSocket();
        try
        {
            string subProtocol = ResolveTemplate(node.Config.WsSubProtocol, ctx.Vars).Trim();
            if (!string.IsNullOrWhiteSpace(subProtocol))
                socket.Options.AddSubProtocol(subProtocol);

            ApplyWsHeaders(socket, ResolveTemplate(node.Config.WsHeaders, ctx.Vars));

            await socket.ConnectAsync(uri, ctx.Ct);

            var session = new WsSession(socket);
            _ = ReceiveWsLoopAsync(session);
            ctx.WsSessions[name] = session;
            return session;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static void ApplyWsHeaders(ClientWebSocket socket, string headers)
    {
        if (string.IsNullOrWhiteSpace(headers)) return;

        foreach (var rawLine in headers.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string key = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (key.Length > 0)
                socket.Options.SetRequestHeader(key, value);
        }
    }

    private static async Task ReceiveWsLoopAsync(WsSession session)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();

        try
        {
            while (!session.ReceiveCts.IsCancellationRequested &&
                   session.Socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await session.Socket.ReceiveAsync(
                        new ArraySegment<byte>(buffer), session.ReceiveCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                string payload = result.MessageType == WebSocketMessageType.Binary
                    ? Convert.ToBase64String(message.ToArray())
                    : Encoding.UTF8.GetString(message.ToArray());

                session.Messages.Enqueue(new ReceivedMessage("", payload));
                session.Signal.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static async Task DisposeWsSessionAsync(WsSession session)
    {
        try { session.ReceiveCts.Cancel(); } catch { }
        try
        {
            if (session.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await session.Socket.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure, "", CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { }
        finally { session.Dispose(); }
    }

    private async Task DisposeProtocolSessionsAsync(RunContext ctx)
    {
        foreach (var session in ctx.MqttSessions.Values.ToList())
            await DisposeMqttSessionAsync(session);
        ctx.MqttSessions.Clear();

        foreach (var session in ctx.WsSessions.Values.ToList())
            await DisposeWsSessionAsync(session);
        ctx.WsSessions.Clear();

        foreach (var session in ctx.TcpSessions.Values.ToList())
            session.Dispose();
        ctx.TcpSessions.Clear();

        foreach (var session in ctx.UdpSessions.Values.ToList())
            session.Dispose();
        ctx.UdpSessions.Clear();

        foreach (var session in ctx.KafkaSessions.Values.ToList())
            session.Dispose();
        ctx.KafkaSessions.Clear();

        ctx.ProtocolScope?.Dispose();
        ctx.ProtocolScope = null;
    }

    private static async Task<ReceivedMessage?> WaitForMessageAsync(
        ConcurrentQueue<ReceivedMessage> queue,
        SemaphoreSlim signal,
        int timeoutMs,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            if (queue.TryDequeue(out var message)) return message;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return null;

            if (!await signal.WaitAsync(remaining, ct)) return null;
        }
    }

    private static List<string> SplitTopics(string? topics)
        => (topics ?? "")
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct()
            .ToList();

    private static MqttQualityOfServiceLevel ToMqttQos(int qos)
        => (MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2);

    private static int NormalizeTimeout(int timeoutMs)
        => timeoutMs <= 0 ? 10000 : Math.Min(timeoutMs, 600_000);

    private async Task<string?> ExecAssertion(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string rawPath = cfg.AssertPath?.Trim() ?? "";
        string actual = ResolveAssertActual(ctx, rawPath);

        string expected = ResolveTemplate(cfg.AssertExpected, ctx.Vars);
        string op = NormalizeOperator(cfg.AssertOperator);

        bool passed = op switch
        {
            "equals" or "eq" => actual.Trim() == expected.Trim(),
            "notequals" or "ne" => actual.Trim() != expected.Trim(),
            "contains" => actual.Contains(expected, StringComparison.Ordinal),
            "notcontains" => !actual.Contains(expected, StringComparison.Ordinal),
            "startswith" => actual.StartsWith(expected, StringComparison.Ordinal),
            "endswith" => actual.EndsWith(expected, StringComparison.Ordinal),
            "notempty" => !string.IsNullOrWhiteSpace(actual),
            "empty" => string.IsNullOrWhiteSpace(actual),
            "regex" or "regexmatch" or "matches" => Regex.IsMatch(actual, expected),
            "greaterthan" or "gt" => TryCompare(actual, expected, (a, b) => a > b),
            "lessthan" or "lt" => TryCompare(actual, expected, (a, b) => a < b),
            "greaterorequal" or "gte" => TryCompare(actual, expected, (a, b) => a >= b),
            "lessorequal" or "lte" => TryCompare(actual, expected, (a, b) => a <= b),
            "statuscode" => CheckStatusCode(ctx, expected),
            "true" or "istrue" => IsTruthy(actual),
            "false" or "isfalse" => !IsTruthy(actual),
            _ => false
        };

        node.ResultText = passed
            ? $"✓ 断言通过 [{rawPath}] = {Truncate(actual, 120)}"
            : $"✗ 断言失败 [{rawPath}] 操作:{cfg.AssertOperator} 期望:{Truncate(expected, 80)} 实际:{Truncate(actual, 120)}";

        LogService.Instance.AddLog("Assert", node.ResultText, passed ? "notice" : "error");

        if (!passed)
            throw new InvalidOperationException(node.ResultText);

        await Task.CompletedTask;
        return null;
    }

    private static string ResolveAssertActual(RunContext ctx, string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new InvalidOperationException("断言节点未配置断言路径");

        // JSONPath 只认 $. / $[ / $；"${var}" 必须走变量分支，否则会被误当 JsonPath 提取成空串
        if (IsJsonPath(rawPath))
            return ExtractByJsonPath(GetLastResponse(ctx), rawPath) ?? "";

        // 单一变量占位：${var}
        if (rawPath.StartsWith("${", StringComparison.Ordinal)
            && rawPath.EndsWith('}')
            && rawPath.IndexOf('$', 1) < 0)
        {
            string name = rawPath[2..^1].Trim();
            if (TryResolveVariable(name, ctx.Vars, out var value))
                return value;
            throw new InvalidOperationException($"断言引用了未定义变量: {name}");
        }

        // 直接变量名，如 __last_status_code__（支持 row.field）
        if (TryResolveVariable(rawPath, ctx.Vars, out var direct))
            return direct;

        // 模板或字面量
        string resolved = ResolveTemplate(rawPath, ctx.Vars).Trim();
        if (resolved.Contains("${", StringComparison.Ordinal))
            throw new InvalidOperationException($"断言路径包含未定义变量: {rawPath}");
        if (IsJsonPath(resolved))
            return ExtractByJsonPath(GetLastResponse(ctx), resolved) ?? "";
        return resolved;
    }

    private static bool IsJsonPath(string path)
        => path == "$"
           || path.StartsWith("$.", StringComparison.Ordinal)
           || path.StartsWith("$[", StringComparison.Ordinal);

    private static string GetLastResponse(RunContext ctx)
        => ctx.Vars.TryGetValue("__last_response__", out var value)
            ? value?.ToString() ?? ""
            : "";

    private static bool CheckStatusCode(RunContext ctx, string expected)
    {
        if (!ctx.Vars.TryGetValue("__last_status_code__", out var sc))
            return false;

        string status = sc?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(expected))
        {
            return int.TryParse(status, out int code) && code is >= 200 and < 300;
        }

        return status == expected.Trim();
    }

    private static bool TryCompare(string actual, string expected, Func<double, double, bool> compare)
    {
        return double.TryParse(actual.Trim(), System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out double a)
               && double.TryParse(expected.Trim(), System.Globalization.NumberStyles.Any,
                   System.Globalization.CultureInfo.InvariantCulture, out double b)
               && compare(a, b);
    }

    private string? ExecCondition(RunContext ctx, FlowNode node)
    {
        string expression = node.Config.ConditionExpression?.Trim() ?? "";
        if (string.IsNullOrEmpty(expression))
            throw new InvalidOperationException("Condition 节点未配置条件表达式");

        string resolved = ResolveTemplate(expression, ctx.Vars);
        resolved = ReplaceJsonPaths(resolved, ctx);
        bool result = EvalExpression(resolved, ctx.Vars);

        node.ResultText = $"条件 [{expression}] → {(result ? "True" : "False")}";
        LogService.Instance.AddLog("Condition", node.ResultText, "notice");

        return result ? $"{node.Id}_true" : $"{node.Id}_false";
    }

    private string? ExecSwitch(RunContext ctx, FlowNode node)
    {
        string expression = node.Config.SwitchExpression?.Trim() ?? "";
        if (string.IsNullOrEmpty(expression))
            throw new InvalidOperationException("Switch 节点未配置表达式");

        string value = ResolveTemplate(expression, ctx.Vars).Trim();

        var port = node.OutputPorts.FirstOrDefault(p =>
            string.Equals(p.Label, value, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Id, value, StringComparison.OrdinalIgnoreCase));

        if (port == null)
        {
            var switchCase = node.Config.SwitchCases.FirstOrDefault(c =>
                string.Equals(c.Value, value, StringComparison.OrdinalIgnoreCase));
            if (switchCase != null)
                port = node.OutputPorts.FirstOrDefault(p =>
                    string.Equals(p.Label, switchCase.Label, StringComparison.OrdinalIgnoreCase));
        }

        port ??= node.OutputPorts.FirstOrDefault(p =>
            string.Equals(p.Label, "default", StringComparison.OrdinalIgnoreCase));

        if (port == null)
            throw new InvalidOperationException($"Switch 未匹配到分支 [{value}]，且没有 default 端口");

        node.ResultText = $"匹配分支: {port.Label} (值: {value})";
        return port.Id;
    }

    // ────────────────────────────── UI 自动化节点 ──────────────────────────────

    private IFlowAutomation RequireAutomation()
        => _automation ?? throw new InvalidOperationException(
            "未配置浏览器自动化服务，无法执行 UI 节点");

    private async Task<string?> ExecBrowserOpen(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();

        string url = !string.IsNullOrWhiteSpace(node.Config.NavigateUrl)
            ? node.Config.NavigateUrl
            : node.Config.HttpUrl;

        var ready = await automation.EnsureReadyAsync(node.Config.BrowserType, ctx.Ct);
        ThrowIfFailed(ready, "打开浏览器");

        if (!string.IsNullOrWhiteSpace(url))
        {
            string resolved = ResolveUrl(url, ctx, "浏览器启动");
            var nav = await automation.NavigateAsync(resolved, ctx.Ct);
            ThrowIfFailed(nav, "浏览器导航");
            ctx.Vars["__current_url__"] = resolved;
            node.ResultText = $"已打开 {node.Config.BrowserType}: {resolved}";
        }
        else
        {
            node.ResultText = $"已打开 {node.Config.BrowserType}";
        }

        ctx.Vars["__browser__"] = $"{node.Config.BrowserType}_session";
        return null;
    }

    private async Task<string?> ExecNavigate(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();

        string url = !string.IsNullOrWhiteSpace(node.Config.NavigateUrl)
            ? node.Config.NavigateUrl
            : node.Config.HttpUrl;

        string resolved = ResolveUrl(url, ctx, "页面导航");
        var result = await automation.NavigateAsync(resolved, ctx.Ct);
        ThrowIfFailed(result, "页面导航");

        ctx.Vars["__current_url__"] = resolved;
        node.ResultText = $"已跳转到: {resolved}";
        return null;
    }

    private async Task<string?> ExecFindElement(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        if (string.IsNullOrWhiteSpace(selector))
            throw new InvalidOperationException("FindElement 节点未配置选择器");

        var result = await automation.FindElementAsync(selector, node.Config.WaitTimeout, ctx.Ct);
        ThrowIfFailed(result, "查找元素");

        ctx.Vars["__last_element_selector__"] = selector;
        if (!string.IsNullOrWhiteSpace(node.Config.OutputVariable))
            ctx.Vars[node.Config.OutputVariable] = selector;

        node.ResultText = $"找到元素: {selector}";
        return null;
    }

    private async Task<string?> ExecClick(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        if (string.IsNullOrWhiteSpace(selector))
            throw new InvalidOperationException("Click 节点未配置选择器");

        var result = await automation.ClickAsync(selector, ctx.Ct);
        ThrowIfFailed(result, "点击元素");

        node.ResultText = $"已点击: {selector}";
        return null;
    }

    private async Task<string?> ExecInput(RunContext ctx, FlowNode node)
    {
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        string value = ResolveTemplate(node.Config.InputValue, ctx.Vars);

        if (!string.IsNullOrWhiteSpace(selector))
        {
            var automation = RequireAutomation();
            var result = await automation.InputAsync(selector, value, ctx.Ct);
            ThrowIfFailed(result, "输入文本");
            // 密码框内容不得进入日志/执行结果
            string display = IsSensitiveInput(selector) ? "******" : Truncate(value, 60);
            node.ResultText = $"已输入: {selector} ← {display}";
        }
        else
        {
            // 无选择器时退化为“生成变量”节点
            node.ResultText = $"输入值: {value}";
        }

        if (!string.IsNullOrWhiteSpace(node.Config.OutputVariable))
            ctx.Vars[node.Config.OutputVariable] = value;

        LogService.Instance.AddLog("Input", node.ResultText, "notice");
        return null;
    }

    private async Task<string?> ExecForm(RunContext ctx, FlowNode node)
    {
        var formData = node.Config.Form;
        string formJson = JsonConvert.SerializeObject(formData);

        if (!string.IsNullOrWhiteSpace(node.Config.OutputVariable))
            ctx.Vars[node.Config.OutputVariable] = formJson;

        if (formData.Count == 0)
        {
            node.ResultText = "表单数据为空";
            return null;
        }

        string container = ResolveTemplate(node.Config.Selector, ctx.Vars);
        if (string.IsNullOrWhiteSpace(container))
        {
            // 纯数据节点：展开到变量
            foreach (var item in formData)
            {
                string prefix = node.Config.OutputVariable;
                ctx.Vars[$"{prefix}_username"] = item.Username;
                ctx.Vars[$"{prefix}_password"] = item.Password;
                ctx.Vars[$"{prefix}_email"] = item.Email;
                ctx.Vars[$"{prefix}_telephone"] = item.Telephone;
            }

            node.ResultText = $"表单数据已准备 ({formData.Count} 条)";
            return null;
        }

        var automation = RequireAutomation();
        int filled = 0;
        var errors = new List<string>();

        foreach (var item in formData)
        {
            var fields = new (string name, string value)[]
            {
                ("username", item.Username),
                ("password", item.Password),
                ("email", item.Email),
                ("telephone", item.Telephone),
            };

            foreach (var (name, value) in fields)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;

                string selector = $"{container} input[name='{name}']";
                var result = await automation.InputAsync(selector, value, ctx.Ct);
                if (result.Success)
                {
                    filled++;
                }
                else
                {
                    var byPlaceholder = await automation.InputAsync($"placeholder:{name}", value, ctx.Ct);
                    if (byPlaceholder.Success) filled++;
                    else errors.Add($"{name}: {result.Message}");
                }
            }
        }

        if (filled == 0 && errors.Count > 0)
            throw new InvalidOperationException($"表单填充失败: {errors[0]}");

        node.ResultText = $"表单已填充 {filled} 项";
        return null;
    }

    private async Task<string?> ExecSelect(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        string value = ResolveTemplate(node.Config.SelectValue, ctx.Vars);

        if (string.IsNullOrWhiteSpace(selector))
            throw new InvalidOperationException("Select 节点未配置选择器");

        var result = await automation.SelectAsync(selector, value, ctx.Ct);
        ThrowIfFailed(result, "下拉选择");

        node.ResultText = $"已选择: {value} @ {selector}";
        return null;
    }

    private async Task<string?> ExecUploadFile(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        string filePath = ResolveTemplate(node.Config.UploadFilePath, ctx.Vars);

        if (string.IsNullOrWhiteSpace(selector))
            throw new InvalidOperationException("UploadFile 节点未配置选择器");
        if (string.IsNullOrWhiteSpace(filePath))
            throw new InvalidOperationException("UploadFile 节点未配置文件路径");

        var result = await automation.UploadAsync(selector, filePath, ctx.Ct);
        ThrowIfFailed(result, "上传文件");

        node.ResultText = $"已上传: {System.IO.Path.GetFileName(filePath)}";
        return null;
    }

    private async Task<string?> ExecWaitElement(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        if (string.IsNullOrWhiteSpace(selector))
            throw new InvalidOperationException("WaitElement 节点未配置选择器");

        var result = await automation.WaitForElementAsync(selector, node.Config.WaitTimeout, ctx.Ct);
        ThrowIfFailed(result, "等待元素");

        node.ResultText = $"元素已出现: {selector}";
        return null;
    }

    private async Task<string?> ExecScroll(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);

        var result = await automation.ScrollAsync(
            selector, node.Config.ScrollDirection, node.Config.ScrollAmount, ctx.Ct);
        ThrowIfFailed(result, "滚动页面");

        node.ResultText = string.IsNullOrWhiteSpace(selector)
            ? $"已向 {node.Config.ScrollDirection} 滚动 {node.Config.ScrollAmount}px"
            : $"已滚动到元素: {selector}";
        return null;
    }

    private async Task<string?> ExecGetText(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);

        // 兼容生成器常见写法：GetText 紧跟 FindElement，未重复填写 selector
        if (string.IsNullOrWhiteSpace(selector)
            && ctx.Vars.TryGetValue("__last_element_selector__", out var lastSelector))
        {
            selector = lastSelector?.ToString() ?? "";
        }

        var result = await automation.GetTextAsync(selector, ctx.Ct);
        ThrowIfFailed(result, "获取文本");

        string text = result.Value ?? result.Message;
        ctx.Vars["__last_text__"] = text;

        if (!string.IsNullOrWhiteSpace(node.Config.OutputVariable))
            ctx.Vars[node.Config.OutputVariable] = text;

        node.ResultText = $"获取文本: {Truncate(text, 120)}";
        return null;
    }

    private async Task<string?> ExecGetAttribute(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string selector = ResolveTemplate(node.Config.Selector, ctx.Vars);
        string attribute = string.IsNullOrWhiteSpace(node.Config.AttributeName)
            ? "value"
            : node.Config.AttributeName;

        if (string.IsNullOrWhiteSpace(selector))
            throw new InvalidOperationException("GetAttribute 节点未配置选择器");

        var result = await automation.GetAttributeAsync(selector, attribute, ctx.Ct);
        ThrowIfFailed(result, "获取属性");

        string value = result.Value ?? "";
        if (!string.IsNullOrWhiteSpace(node.Config.OutputVariable))
            ctx.Vars[node.Config.OutputVariable] = value;

        node.ResultText = $"{selector}[{attribute}] = {Truncate(value, 120)}";
        return null;
    }

    private async Task<string?> ExecScreenshot(RunContext ctx, FlowNode node)
    {
        var automation = RequireAutomation();
        string path = ResolveTemplate(node.Config.ScreenshotPath, ctx.Vars);
        path = path.Replace("{timestamp}", DateTime.Now.ToString("yyyyMMdd_HHmmss"));

        var result = await automation.ScreenshotAsync(path, ctx.Ct);
        ThrowIfFailed(result, "截图");

        ctx.Vars["__last_screenshot__"] = result.Value ?? "";
        node.ResultText = $"截图已保存: {System.IO.Path.GetFileName(result.Value ?? path)}";
        return null;
    }

    private async Task<string?> ExecCloseBrowser(RunContext ctx, FlowNode node)
    {
        if (_automation == null)
        {
            node.ResultText = "浏览器未启动";
            return null;
        }

        await _automation.CloseAsync(ctx.Ct);
        ctx.Vars.Remove("__browser__");
        node.ResultText = "浏览器已关闭";
        return null;
    }

    // ────────────────────────────── 数据库 ──────────────────────────────

    private static int _sqliteReady;

    /// <summary>
    /// Microsoft.Data.Sqlite.Core 不会自动装载原生库，首次使用前需注册。
    /// <para>★ 2026-12-09：统一走 <see cref="Core.Helpers.SqliteBootstrap"/> ——
    /// 直接调 <c>Batteries.Init()</c> 会把 provider 换回内置 e_sqlite3，
    /// 在 glibc 2.31 的麒麟上等于把系统库那条活路堵死。</para>
    /// </summary>
    private static void EnsureSqliteProvider()
    {
        if (Interlocked.Exchange(ref _sqliteReady, 1) != 0) return;
        Core.Helpers.SqliteBootstrap.EnsureInitialized();
    }

    private async Task<string?> ExecDatabase(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string connectionString = ResolveTemplate(cfg.DbConnectionString, ctx.Vars).Trim();
        string sql = ResolveTemplate(cfg.SqlQuery, ctx.Vars).Trim();

        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Database 节点未配置连接字符串");
        if (string.IsNullOrWhiteSpace(sql))
            throw new InvalidOperationException("Database 节点未配置 SQL");

        string dbType = (cfg.DbType ?? "").Trim().ToLowerInvariant();
        bool isPostgres = dbType.Contains("postgres") || dbType.Contains("pgsql");
        bool isSqlite = dbType.Contains("sqlite");

        if (!isPostgres && !isSqlite)
        {
            // 未显式指定类型时按连接串推断
            if (string.IsNullOrWhiteSpace(dbType))
            {
                isPostgres = Regex.IsMatch(connectionString, @"(^|;)\s*(Host|Username)\s*=",
                    RegexOptions.IgnoreCase);
                isSqlite = !isPostgres;
            }
        }

        if (!isPostgres && !isSqlite)
            throw new NotSupportedException(
                $"暂不支持数据库类型 [{cfg.DbType}]。当前支持 SQLite 与 PostgreSQL。");

        if (isSqlite && !connectionString.Contains('='))
            connectionString = $"Data Source={connectionString}";

        DbConnection conn;
        if (isPostgres)
        {
            LogService.Instance.AddLog("Database", $"PostgreSQL: {Truncate(sql, 80)}", "notice");
            conn = new NpgsqlConnection(connectionString);
        }
        else
        {
            LogService.Instance.AddLog("Database", $"SQLite: {Truncate(sql, 80)}", "notice");
            EnsureSqliteProvider();
            conn = new SqliteConnection(connectionString);
        }

        await using (conn)
        {
            await conn.OpenAsync(ctx.Ct);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;

            string result;
            bool isQuery = Regex.IsMatch(sql, @"^\s*(select|with|pragma|explain|show|values)\b",
                RegexOptions.IgnoreCase);

            if (!isQuery)
            {
                int affected = await cmd.ExecuteNonQueryAsync(ctx.Ct);
                result = JsonConvert.SerializeObject(new { affectedRows = affected });
                node.ResultText = $"执行完成 | 影响 {affected} 行";
            }
            else
            {
                await using var reader = await cmd.ExecuteReaderAsync(ctx.Ct);
                var rows = new List<Dictionary<string, object?>>();

                while (await reader.ReadAsync(ctx.Ct))
                {
                    var row = new Dictionary<string, object?>();
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        object? value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                        row[reader.GetName(i)] = value is DateTime dt
                            ? dt.ToString("O")
                            : value;
                    }
                    rows.Add(row);
                }

                result = JsonConvert.SerializeObject(rows);
                node.ResultText = $"查询完成 | {rows.Count} 行";
            }

            ctx.Vars["__last_response__"] = result;
            if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                ctx.Vars[cfg.OutputVariable] = result;
        }

        return null;
    }

    // ────────────────────────────── 文件 / 数据驱动 ──────────────────────────────

    private async Task<string?> ExecFileData(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string op = (cfg.FileOperation ?? "Read").Trim().ToLowerInvariant();
        string rawPath = ResolveTemplate(cfg.FilePath, ctx.Vars).Trim();
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new InvalidOperationException("文件节点未配置文件路径");

        string path = ResolveFilePath(rawPath);
        string format = ResolveFileFormat(cfg.FileFormat, path);
        Encoding encoding = ResolveFileEncoding(cfg.FileEncoding);
        string delimiter = string.IsNullOrEmpty(cfg.FileCsvDelimiter) ? "," : cfg.FileCsvDelimiter;

        switch (op)
        {
            case "read":
            case "load":
            {
                if (!File.Exists(path))
                    throw new FileNotFoundException($"文件不存在: {path}", path);

                string result;
                string summary;
                switch (format)
                {
                    case "csv":
                    {
                        string text = await File.ReadAllTextAsync(path, encoding, ctx.Ct);
                        var rows = ParseCsv(text, delimiter);
                        var json = TabularToJson(rows, cfg.FileHasHeader);
                        result = json.Json;
                        summary = $"{json.Rows} 行";
                        break;
                    }
                    case "excel":
                    {
                        var rows = ReadExcel(path, cfg.FileSheet);
                        var json = TabularToJson(rows, cfg.FileHasHeader);
                        result = json.Json;
                        summary = $"{json.Rows} 行";
                        break;
                    }
                    case "json":
                        result = await File.ReadAllTextAsync(path, encoding, ctx.Ct);
                        summary = $"{result.Length} 字符";
                        break;
                    default:
                        result = await File.ReadAllTextAsync(path, encoding, ctx.Ct);
                        summary = $"{result.Length} 字符";
                        break;
                }

                ctx.Vars["__last_response__"] = result;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = result;
                node.ResultText = $"读取 {format.ToUpperInvariant()} 完成 | {Path.GetFileName(path)} | {summary}";
                return null;
            }

            case "write":
            case "save":
            {
                string content = ResolveTemplate(cfg.FileData, ctx.Vars);
                EnsureDirectory(path);
                string summary;
                if (format is "csv" or "excel")
                {
                    var table = ParseTabularContent(content, delimiter, cfg.FileHasHeader);
                    if (format == "csv")
                        await File.WriteAllTextAsync(path, BuildCsv(table.Headers, table.Rows, delimiter, cfg.FileHasHeader), encoding, ctx.Ct);
                    else
                        WriteExcel(path, cfg.FileSheet, table.Headers, table.Rows, cfg.FileHasHeader, append: false);
                    summary = $"{table.Rows.Count} 行";
                }
                else
                {
                    await File.WriteAllTextAsync(path, content, encoding, ctx.Ct);
                    summary = $"{content.Length} 字符";
                }

                string result = JsonConvert.SerializeObject(new { file = path, format, summary });
                ctx.Vars["__last_response__"] = result;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = result;
                node.ResultText = $"写入 {format.ToUpperInvariant()} 完成 | {Path.GetFileName(path)} | {summary}";
                return null;
            }

            case "append":
            {
                string content = ResolveTemplate(cfg.FileData, ctx.Vars);
                EnsureDirectory(path);
                string summary;
                if (format is "csv" or "excel")
                {
                    var table = ParseTabularContent(content, delimiter, cfg.FileHasHeader);
                    if (format == "csv")
                    {
                        bool hasData = File.Exists(path) && new FileInfo(path).Length > 0;
                        string text = BuildCsv(
                            table.Headers, table.Rows, delimiter,
                            includeHeader: cfg.FileHasHeader && !hasData);
                        await File.AppendAllTextAsync(path, text, encoding, ctx.Ct);
                    }
                    else
                    {
                        WriteExcel(path, cfg.FileSheet, table.Headers, table.Rows, cfg.FileHasHeader, append: true);
                    }
                    summary = $"{table.Rows.Count} 行";
                }
                else
                {
                    await File.AppendAllTextAsync(path, content, encoding, ctx.Ct);
                    summary = $"{content.Length} 字符";
                }

                string result = JsonConvert.SerializeObject(new { file = path, format, summary, appended = true });
                ctx.Vars["__last_response__"] = result;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = result;
                node.ResultText = $"追加 {format.ToUpperInvariant()} 完成 | {Path.GetFileName(path)} | {summary}";
                return null;
            }

            case "exists":
            {
                bool exists = File.Exists(path);
                string result = exists ? "true" : "false";
                ctx.Vars["__last_response__"] = result;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = result;
                node.ResultText = exists ? $"文件存在: {path}" : $"文件不存在: {path}";
                return null;
            }

            case "delete":
            {
                bool existed = File.Exists(path);
                if (existed) File.Delete(path);
                string result = existed ? "deleted" : "not-found";
                ctx.Vars["__last_response__"] = result;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = result;
                node.ResultText = existed ? $"已删除: {path}" : $"文件不存在，无需删除: {path}";
                return null;
            }

            default:
                throw new InvalidOperationException(
                    $"未知的文件操作: {op}（支持 Read / Write / Append / Exists / Delete）");
        }
    }

    private static string ResolveFilePath(string raw)
    {
        string expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        if (expanded == "~" || expanded.StartsWith("~/") || expanded.StartsWith("~\\"))
            expanded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                expanded.TrimStart('~', '/', '\\'));

        if (expanded.Contains("${", StringComparison.Ordinal))
            throw new InvalidOperationException($"文件路径包含未定义变量: {raw}");

        return Path.GetFullPath(expanded);
    }

    private static void EnsureDirectory(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
    }

    private static string ResolveFileFormat(string? configured, string path)
    {
        string f = (configured ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(f) || f == "auto")
        {
            f = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".csv" => "csv",
                ".xlsx" or ".xlsm" => "excel",
                ".xls" => "excel",
                ".json" => "json",
                _ => "text"
            };
        }

        if (f is "xlsx" or "xlsm" or "excel")
        {
            if (Path.GetExtension(path).Equals(".xls", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Excel 仅支持 .xlsx/.xlsm，.xls 请先另存为 .xlsx");
            return "excel";
        }
        if (f is "csv" or "json" or "text" or "txt") return f == "txt" ? "text" : f;

        throw new InvalidOperationException($"未知文件格式: {configured}（支持 Auto / CSV / Excel / JSON / Text）");
    }

    private static Encoding ResolveFileEncoding(string? name)
    {
        string n = (name ?? "").Replace("-", "").Trim().ToLowerInvariant();
        return n switch
        {
            "ascii" => Encoding.ASCII,
            "unicode" or "utf16" => Encoding.Unicode,
            _ => new UTF8Encoding(false)
        };
    }

    private static List<List<string>> ParseCsv(string text, string delimiter)
    {
        char sep = string.IsNullOrEmpty(delimiter)
            ? ','
            : delimiter == "\\t" ? '\t' : delimiter[0];

        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
                continue;
            }

            if (c == '"')
            {
                quoted = true;
            }
            else if (c == sep)
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = new List<string>();
            }
            else
            {
                field.Append(c);
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }

        return rows;
    }

    private static string BuildCsv(
        List<string> headers,
        List<List<string>> rows,
        string delimiter,
        bool includeHeader)
    {
        char sep = string.IsNullOrEmpty(delimiter)
            ? ','
            : delimiter == "\\t" ? '\t' : delimiter[0];

        var sb = new StringBuilder();
        if (includeHeader && headers.Count > 0)
            sb.AppendLine(string.Join(sep, headers.Select(h => CsvEscape(h, sep))));

        foreach (var row in rows)
            sb.AppendLine(string.Join(sep, row.Select(v => CsvEscape(v, sep))));

        return sb.ToString();
    }

    private static string CsvEscape(string value, char sep)
    {
        string v = value ?? "";
        bool needQuote = v.Contains(sep) || v.Contains('"') || v.Contains('\n') || v.Contains('\r');
        return needQuote ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    private sealed record TabularJson(string Json, int Rows);

    private static TabularJson TabularToJson(List<List<string>> rows, bool hasHeader)
    {
        if (rows.Count == 0) return new TabularJson("[]", 0);

        if (!hasHeader)
            return new TabularJson(JsonConvert.SerializeObject(rows), rows.Count);

        var headers = rows[0];
        var data = rows.Skip(1).ToList();
        var list = new List<Dictionary<string, string>>();
        foreach (var row in data)
        {
            var obj = new Dictionary<string, string>();
            for (int i = 0; i < headers.Count; i++)
            {
                string key = string.IsNullOrWhiteSpace(headers[i]) ? $"column{i + 1}" : headers[i];
                obj[key] = i < row.Count ? row[i] : "";
            }
            list.Add(obj);
        }

        return new TabularJson(JsonConvert.SerializeObject(list), list.Count);
    }

    private static (List<string> Headers, List<List<string>> Rows) ParseTabularContent(
        string content,
        string delimiter,
        bool hasHeader)
    {
        string trimmed = content.Trim();
        if (trimmed.StartsWith("[", StringComparison.Ordinal) ||
            trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                var token = JToken.Parse(trimmed);
                var array = token is JArray arr ? arr : new JArray(token);
                if (array.Count == 0) return (new List<string>(), new List<List<string>>());

                if (array.All(t => t is JObject))
                {
                    var headers = new List<string>();
                    foreach (var item in array.OfType<JObject>())
                        foreach (var prop in item.Properties())
                            if (!headers.Contains(prop.Name)) headers.Add(prop.Name);

                    var rows = array.OfType<JObject>().Select(obj =>
                        headers.Select(h => TokenToCell(obj[h])).ToList()).ToList();
                    return (headers, rows);
                }

                if (array.All(t => t is JArray))
                    return (new List<string>(),
                        array.OfType<JArray>().Select(a => a.Select(TokenToCell).ToList()).ToList());

                return (new List<string>(), array.Select(t => new List<string> { TokenToCell(t) }).ToList());
            }
            catch (JsonException)
            {
                // 非合法 JSON 时按分隔符文本处理
            }
        }

        var parsed = ParseCsv(content, delimiter);
        if (parsed.Count == 0) return (new List<string>(), parsed);
        return hasHeader
            ? (parsed[0], parsed.Skip(1).ToList())
            : (new List<string>(), parsed);
    }

    private static string TokenToCell(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null) return "";
        return token is JContainer ? token.ToString(Formatting.None) : token.ToString();
    }

    private static List<List<string>> ReadExcel(string path, string? sheet)
    {
        using var workbook = new XLWorkbook(path);
        IXLWorksheet? ws = string.IsNullOrWhiteSpace(sheet)
            ? workbook.Worksheets.FirstOrDefault()
            : workbook.Worksheets.FirstOrDefault(w =>
                string.Equals(w.Name, sheet.Trim(), StringComparison.OrdinalIgnoreCase));

        if (ws == null)
            throw new InvalidOperationException($"Excel 中未找到工作表: {sheet}");

        var used = ws.RangeUsed();
        if (used == null) return new List<List<string>>();

        int firstRow = used.FirstRow().RowNumber();
        int lastRow = used.LastRow().RowNumber();
        int firstCol = used.FirstColumn().ColumnNumber();
        int lastCol = used.LastColumn().ColumnNumber();

        var rows = new List<List<string>>();
        for (int r = firstRow; r <= lastRow; r++)
        {
            var row = new List<string>();
            for (int c = firstCol; c <= lastCol; c++)
                row.Add(ws.Cell(r, c).GetFormattedString());
            rows.Add(row);
        }

        return rows;
    }

    private static void WriteExcel(
        string path,
        string? sheet,
        List<string> headers,
        List<List<string>> rows,
        bool includeHeader,
        bool append)
    {
        EnsureDirectory(path);

        using var workbook = append && File.Exists(path)
            ? new XLWorkbook(path)
            : new XLWorkbook();

        IXLWorksheet ws;
        if (!append)
        {
            ws = workbook.Worksheets.FirstOrDefault()
                 ?? workbook.AddWorksheet(string.IsNullOrWhiteSpace(sheet) ? "Sheet1" : sheet.Trim());
            if (!string.IsNullOrWhiteSpace(sheet))
                ws.Name = sheet.Trim();
            ws.Clear();
        }
        else
        {
            ws = string.IsNullOrWhiteSpace(sheet)
                ? workbook.Worksheets.FirstOrDefault() ?? workbook.AddWorksheet("Sheet1")
                : workbook.Worksheets.FirstOrDefault(w =>
                    string.Equals(w.Name, sheet.Trim(), StringComparison.OrdinalIgnoreCase))
                  ?? workbook.AddWorksheet(sheet.Trim());
        }

        int row = append ? (ws.LastRowUsed()?.RowNumber() ?? 0) + 1 : 1;
        if (includeHeader && headers.Count > 0)
        {
            for (int c = 0; c < headers.Count; c++)
                ws.Cell(row, c + 1).Value = headers[c];
            row++;
        }

        foreach (var dataRow in rows)
        {
            for (int c = 0; c < dataRow.Count; c++)
                ws.Cell(row, c + 1).Value = dataRow[c];
            row++;
        }

        workbook.SaveAs(path);
    }

    // ────────────────────────────── 进程 / Shell ──────────────────────────────

    private async Task<string?> ExecProcess(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string command = ResolveTemplate(cfg.ProcessCommand, ctx.Vars).Trim();
        string arguments = ResolveTemplate(cfg.ProcessArguments, ctx.Vars);
        if (string.IsNullOrWhiteSpace(command))
            throw new InvalidOperationException("进程节点未配置命令");

        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (cfg.ProcessUseShell)
        {
            if (OperatingSystem.IsWindows())
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = $"/d /s /c \"{command}{(string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments)}\"";
            }
            else
            {
                psi.FileName = "/bin/sh";
                psi.Arguments = $"-c \"{command} {arguments}\"";
            }
        }
        else
        {
            psi.FileName = command;
            psi.Arguments = arguments;
        }

        string workDir = ResolveTemplate(cfg.ProcessWorkingDirectory, ctx.Vars).Trim();
        if (!string.IsNullOrWhiteSpace(workDir))
        {
            workDir = ResolveFilePath(workDir);
            if (!Directory.Exists(workDir))
                throw new DirectoryNotFoundException($"工作目录不存在: {workDir}");
            psi.WorkingDirectory = workDir;
        }

        int timeoutMs = NormalizeTimeout(cfg.ProcessTimeoutMs);
        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException("进程启动失败");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (ctx.Ct.IsCancellationRequested)
        {
            TryKill(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw new TimeoutException($"进程执行超时（{timeoutMs}ms）");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        ctx.Vars["__last_exit_code__"] = process.ExitCode;
        ctx.Vars["__last_stderr__"] = stderr;
        ctx.Vars["__last_response__"] = stdout;
        if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
            ctx.Vars[cfg.OutputVariable] = stdout;

        node.ResultText =
            $"进程结束 | 退出码 {process.ExitCode} | stdout {stdout.Length} 字符 | stderr {stderr.Length} 字符";

        if (cfg.ProcessFailOnNonZero && process.ExitCode != 0)
        {
            string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
            throw new InvalidOperationException(
                $"进程退出码 {process.ExitCode}: {Truncate(detail.Trim(), 300)}");
        }

        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    // ────────────────────────────── TCP / UDP ──────────────────────────────

    private sealed class TcpSession : IDisposable
    {
        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public List<byte> Buffer { get; } = new();

        public TcpSession(TcpClient client)
        {
            Client = client;
            Stream = client.GetStream();
        }

        public void Dispose()
        {
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
        }
    }

    private sealed class UdpSession : IDisposable
    {
        public UdpClient Client { get; }

        public UdpSession(UdpClient client) => Client = client;

        public IPEndPoint? LocalEndpoint => Client.Client.LocalEndPoint as IPEndPoint;

        public void Dispose()
        {
            try { Client.Dispose(); } catch { }
        }
    }

    private async Task<string?> ExecTcpUdp(RunContext ctx, FlowNode node)
    {
        string protocol = (node.Config.SocketProtocol ?? "TCP").Trim().ToLowerInvariant();
        return protocol switch
        {
            "tcp" => await ExecTcp(ctx, node),
            "udp" => await ExecUdp(ctx, node),
            _ => throw new InvalidOperationException(
                $"未知的协议: {node.Config.SocketProtocol}（支持 TCP / UDP）")
        };
    }

    private async Task<string?> ExecTcp(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string op = (cfg.SocketOperation ?? "Connect").Trim().ToLowerInvariant();
        string name = string.IsNullOrWhiteSpace(cfg.SocketConnectionName)
            ? "tcp1"
            : cfg.SocketConnectionName.Trim();

        switch (op)
        {
            case "connect":
            case "open":
            {
                if (ctx.TcpSessions.TryGetValue(name, out var old))
                {
                    old.Dispose();
                    ctx.TcpSessions.Remove(name);
                }

                string host = ResolveTemplate(cfg.SocketHost, ctx.Vars).Trim();
                int port = cfg.SocketPort;
                if (string.IsNullOrWhiteSpace(host))
                    throw new InvalidOperationException("TCP 节点未配置主机");
                if (port is <= 0 or > 65535)
                    throw new InvalidOperationException($"TCP 端口无效: {port}");

                var client = new TcpClient { NoDelay = true };
                try
                {
                    await client.ConnectAsync(host, port, ctx.Ct);
                    var session = new TcpSession(client);
                    ctx.TcpSessions[name] = session;
                    node.ResultText = $"TCP 已连接 | {name} | {host}:{port}";
                    return null;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }

            case "send":
            case "write":
            {
                var session = await EnsureTcpAsync(ctx, node, name);
                string data = ResolveTemplate(cfg.SocketData, ctx.Vars);
                byte[] payload = EncodeSocketPayload(data, cfg.SocketEncoding);
                await session.Stream.WriteAsync(payload, ctx.Ct);
                await session.Stream.FlushAsync(ctx.Ct);
                ctx.Vars["__last_response__"] = data;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = data;
                node.ResultText = $"TCP 已发送 {payload.Length} 字节";
                return null;
            }

            case "receive":
            case "read":
            {
                var session = await EnsureTcpAsync(ctx, node, name);
                int timeoutMs = NormalizeTimeout(cfg.SocketTimeoutMs);
                byte[] bytes = await ReceiveTcpAsync(session, cfg.SocketTerminator, timeoutMs, ctx.Ct);
                if (bytes.Length == 0)
                    throw new TimeoutException($"TCP 接收超时（{timeoutMs}ms）");

                string payload = DecodeSocketPayload(bytes, cfg.SocketEncoding);
                ctx.Vars["__last_response__"] = payload;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = payload;
                node.ResultText = $"TCP 收到 {bytes.Length} 字节: {Truncate(payload, 120)}";
                return null;
            }

            case "close":
            case "disconnect":
            {
                if (ctx.TcpSessions.TryGetValue(name, out var session))
                {
                    session.Dispose();
                    ctx.TcpSessions.Remove(name);
                }
                node.ResultText = $"TCP 已关闭 | {name}";
                return null;
            }

            default:
                throw new InvalidOperationException(
                    $"未知的 TCP 操作: {op}（支持 Connect / Send / Receive / Close）");
        }
    }

    private async Task<TcpSession> EnsureTcpAsync(RunContext ctx, FlowNode node, string name)
    {
        if (ctx.TcpSessions.TryGetValue(name, out var existing) && existing.Client.Connected)
            return existing;

        if (ctx.TcpSessions.TryGetValue(name, out var stale))
        {
            stale.Dispose();
            ctx.TcpSessions.Remove(name);
        }

        string host = ResolveTemplate(node.Config.SocketHost, ctx.Vars).Trim();
        int port = node.Config.SocketPort;
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            throw new InvalidOperationException("TCP 未连接且缺少有效的主机/端口配置");

        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, ctx.Ct);
            var session = new TcpSession(client);
            ctx.TcpSessions[name] = session;
            return session;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> ReceiveTcpAsync(
        TcpSession session,
        string? terminator,
        int timeoutMs,
        CancellationToken ct)
    {
        byte[] term = terminator == null
            ? Array.Empty<byte>()
            : Encoding.UTF8.GetBytes(UnescapeTerminator(terminator));
        byte[] buffer = new byte[4096];

        while (true)
        {
            if (term.Length > 0)
            {
                int index = IndexOf(session.Buffer, term);
                if (index >= 0)
                {
                    byte[] result = session.Buffer.Take(index).ToArray();
                    session.Buffer.RemoveRange(0, index + term.Length);
                    return result;
                }
            }

            if (session.Buffer.Count > 4 * 1024 * 1024)
                throw new InvalidOperationException("TCP 接收数据超过 4MB，已中止");

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(timeoutMs);

            int read;
            try
            {
                read = await session.Stream.ReadAsync(buffer, readCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                if (session.Buffer.Count > 0)
                {
                    byte[] partial = session.Buffer.ToArray();
                    session.Buffer.Clear();
                    return partial;
                }
                throw new TimeoutException($"TCP 接收超时（{timeoutMs}ms）");
            }
            catch (IOException)
            {
                if (session.Buffer.Count > 0)
                {
                    byte[] partial = session.Buffer.ToArray();
                    session.Buffer.Clear();
                    return partial;
                }
                throw;
            }

            if (read == 0)
            {
                if (session.Buffer.Count > 0)
                {
                    byte[] partial = session.Buffer.ToArray();
                    session.Buffer.Clear();
                    return partial;
                }
                throw new IOException("TCP 连接已被对端关闭");
            }

            session.Buffer.AddRange(buffer.AsSpan(0, read).ToArray());

            if (term.Length == 0)
            {
                byte[] result = session.Buffer.ToArray();
                session.Buffer.Clear();
                return result;
            }
        }
    }

    private static int IndexOf(List<byte> source, byte[] pattern)
    {
        if (pattern.Length == 0 || source.Count < pattern.Length) return -1;
        for (int i = 0; i <= source.Count - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (source[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }

    private async Task<string?> ExecUdp(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string op = (cfg.SocketOperation ?? "Send").Trim().ToLowerInvariant();
        string name = string.IsNullOrWhiteSpace(cfg.SocketConnectionName)
            ? "udp1"
            : cfg.SocketConnectionName.Trim();

        switch (op)
        {
            case "bind":
            case "listen":
            {
                if (ctx.UdpSessions.TryGetValue(name, out var old))
                {
                    old.Dispose();
                    ctx.UdpSessions.Remove(name);
                }

                var session = CreateUdpSession(cfg.SocketLocalPort);
                ctx.UdpSessions[name] = session;
                node.ResultText = $"UDP 已绑定 | {name} | {session.LocalEndpoint}";
                return null;
            }

            case "send":
            case "write":
            {
                var session = EnsureUdp(ctx, node, name);
                string host = ResolveTemplate(cfg.SocketHost, ctx.Vars).Trim();
                int port = cfg.SocketPort;
                if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
                    throw new InvalidOperationException("UDP 节点缺少有效的主机/端口配置");

                string data = ResolveTemplate(cfg.SocketData, ctx.Vars);
                byte[] payload = EncodeSocketPayload(data, cfg.SocketEncoding);
                var endpoint = await ResolveEndpointAsync(host, port, ctx.Ct);
                await session.Client.SendAsync(payload, endpoint, ctx.Ct);

                ctx.Vars["__last_response__"] = data;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = data;
                node.ResultText = $"UDP 已发送 {payload.Length} 字节 -> {endpoint}";
                return null;
            }

            case "receive":
            case "read":
            {
                var session = EnsureUdp(ctx, node, name);
                int timeoutMs = NormalizeTimeout(cfg.SocketTimeoutMs);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Ct);
                timeoutCts.CancelAfter(timeoutMs);

                UdpReceiveResult result;
                try
                {
                    result = await session.Client.ReceiveAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException) when (ctx.Ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"UDP 接收超时（{timeoutMs}ms）");
                }

                string payload = DecodeSocketPayload(result.Buffer, cfg.SocketEncoding);
                ctx.Vars["__last_response__"] = payload;
                ctx.Vars["__last_remote_endpoint__"] = result.RemoteEndPoint.ToString();
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = payload;
                node.ResultText =
                    $"UDP 收到 {result.Buffer.Length} 字节 <- {result.RemoteEndPoint}: {Truncate(payload, 120)}";
                return null;
            }

            case "close":
            case "disconnect":
            {
                if (ctx.UdpSessions.TryGetValue(name, out var session))
                {
                    session.Dispose();
                    ctx.UdpSessions.Remove(name);
                }
                node.ResultText = $"UDP 已关闭 | {name}";
                return null;
            }

            default:
                throw new InvalidOperationException(
                    $"未知的 UDP 操作: {op}（支持 Bind / Send / Receive / Close）");
        }
    }

    private UdpSession EnsureUdp(RunContext ctx, FlowNode node, string name)
    {
        if (ctx.UdpSessions.TryGetValue(name, out var existing))
            return existing;

        var session = CreateUdpSession(node.Config.SocketLocalPort);
        ctx.UdpSessions[name] = session;
        return session;
    }

    private static UdpSession CreateUdpSession(int localPort)
    {
        if (localPort is < 0 or > 65535)
            throw new InvalidOperationException($"UDP 本地端口无效: {localPort}");
        var client = new UdpClient(new IPEndPoint(IPAddress.Any, localPort));
        return new UdpSession(client);
    }

    private static async Task<IPEndPoint> ResolveEndpointAsync(
        string host,
        int port,
        CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip))
            return new IPEndPoint(ip, port);

        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                      ?? addresses.FirstOrDefault()
                      ?? throw new InvalidOperationException($"无法解析主机: {host}");
        return new IPEndPoint(address, port);
    }

    private static byte[] EncodeSocketPayload(string data, string? encoding)
    {
        string enc = (encoding ?? "UTF8").Replace("-", "").Trim().ToLowerInvariant();
        return enc switch
        {
            "base64" => Convert.FromBase64String(data),
            "hex" => Convert.FromHexString(data.Replace(" ", "").Replace("-", "")),
            _ => Encoding.UTF8.GetBytes(data)
        };
    }

    private static string DecodeSocketPayload(byte[] bytes, string? encoding)
    {
        string enc = (encoding ?? "UTF8").Replace("-", "").Trim().ToLowerInvariant();
        return enc switch
        {
            "base64" => Convert.ToBase64String(bytes),
            "hex" => Convert.ToHexString(bytes),
            "ascii" => Encoding.ASCII.GetString(bytes),
            _ => Encoding.UTF8.GetString(bytes)
        };
    }

    private static string UnescapeTerminator(string value)
        => value.Replace("\\r", "\r")
            .Replace("\\n", "\n")
            .Replace("\\t", "\t")
            .Replace("\\0", "\0");

    // ────────────────────────────── Kafka ──────────────────────────────

    private sealed class KafkaSession : IDisposable
    {
        public IProducer<string, string>? Producer { get; set; }
        public IConsumer<string, string>? Consumer { get; set; }
        public string? SubscribedTopic { get; set; }
        public string BaseSignature { get; set; } = "";
        public string? ConsumerGroupId { get; set; }
        public AutoOffsetReset? ConsumerReset { get; set; }

        public void CloseConsumer()
        {
            try { Consumer?.Close(); } catch { }
            try { Consumer?.Dispose(); } catch { }
            Consumer = null;
            SubscribedTopic = null;
            ConsumerGroupId = null;
            ConsumerReset = null;
        }

        public void Dispose()
        {
            CloseConsumer();
            try { Producer?.Flush(TimeSpan.FromSeconds(2)); } catch { }
            try { Producer?.Dispose(); } catch { }
            Producer = null;
        }
    }

    private async Task<string?> ExecKafka(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        string op = (cfg.KafkaOperation ?? "Produce").Trim().ToLowerInvariant();
        string name = string.IsNullOrWhiteSpace(cfg.KafkaConnectionName)
            ? "kafka1"
            : cfg.KafkaConnectionName.Trim();

        switch (op)
        {
            case "produce":
            case "send":
            case "publish":
            {
                var session = EnsureKafka(ctx, node, name, needProducer: true);
                string topic = ResolveTemplate(cfg.KafkaTopic, ctx.Vars).Trim();
                if (string.IsNullOrWhiteSpace(topic))
                    throw new InvalidOperationException("Kafka 节点未配置 Topic");

                string payload = ResolveTemplate(cfg.KafkaMessage, ctx.Vars);
                string key = ResolveTemplate(cfg.KafkaKey, ctx.Vars);
                int timeoutMs = NormalizeTimeout(cfg.KafkaTimeoutMs);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Ct);
                timeoutCts.CancelAfter(timeoutMs);

                DeliveryResult<string, string> delivery;
                try
                {
                    delivery = await session.Producer!.ProduceAsync(
                        topic,
                        new Message<string, string> { Key = key, Value = payload },
                        timeoutCts.Token);
                }
                catch (OperationCanceledException) when (ctx.Ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"Kafka 发送超时（{timeoutMs}ms）");
                }
                catch (ProduceException<string, string> ex)
                {
                    throw new InvalidOperationException($"Kafka 发送失败: {ex.Error.Reason}");
                }

                ctx.Vars["__last_response__"] = payload;
                ctx.Vars["__last_kafka_topic__"] = delivery.Topic;
                ctx.Vars["__last_kafka_offset__"] = delivery.Offset.Value;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = payload;

                node.ResultText =
                    $"Kafka 已发送 | {delivery.Topic} | partition {delivery.Partition.Value} | offset {delivery.Offset.Value}";
                return null;
            }

            case "consume":
            case "subscribe":
            case "receive":
            {
                var session = EnsureKafka(ctx, node, name, needProducer: false);
                string topic = ResolveTemplate(cfg.KafkaTopic, ctx.Vars).Trim();
                if (string.IsNullOrWhiteSpace(topic))
                    throw new InvalidOperationException("Kafka 节点未配置 Topic");

                if (!string.Equals(session.SubscribedTopic, topic, StringComparison.Ordinal))
                {
                    session.Consumer!.Subscribe(topic);
                    session.SubscribedTopic = topic;
                }

                int timeoutMs = NormalizeTimeout(cfg.KafkaTimeoutMs);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Ct);
                timeoutCts.CancelAfter(timeoutMs);

                ConsumeResult<string, string>? result;
                try
                {
                    result = await Task.Run(
                        () => session.Consumer!.Consume(timeoutCts.Token),
                        ctx.Ct);
                }
                catch (OperationCanceledException) when (ctx.Ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"Kafka 接收超时（{timeoutMs}ms）");
                }
                catch (ConsumeException ex)
                {
                    throw new InvalidOperationException($"Kafka 接收失败: {ex.Error.Reason}");
                }

                if (result == null || result.IsPartitionEOF)
                    throw new TimeoutException($"Kafka 未收到消息（{timeoutMs}ms）");

                string payload = result.Message.Value ?? "";
                ctx.Vars["__last_response__"] = payload;
                ctx.Vars["__last_kafka_topic__"] = result.Topic;
                ctx.Vars["__last_kafka_key__"] = result.Message.Key ?? "";
                ctx.Vars["__last_kafka_offset__"] = result.Offset.Value;
                if (!string.IsNullOrWhiteSpace(cfg.OutputVariable))
                    ctx.Vars[cfg.OutputVariable] = payload;

                node.ResultText =
                    $"Kafka 收到 | {result.Topic} | partition {result.Partition.Value} | offset {result.Offset.Value} | {Truncate(payload, 100)}";
                return null;
            }

            case "flush":
            {
                if (ctx.KafkaSessions.TryGetValue(name, out var session) && session.Producer != null)
                {
                    int timeoutMs = NormalizeTimeout(cfg.KafkaTimeoutMs);
                    int remaining = session.Producer.Flush(TimeSpan.FromMilliseconds(timeoutMs));
                    bool flushed = remaining == 0;
                    node.ResultText = flushed ? "Kafka 消息已全部发送" : "Kafka Flush 超时，仍有未发送消息";
                    return null;
                }
                node.ResultText = "Kafka 没有待发送的生产者";
                return null;
            }

            case "close":
            case "disconnect":
            {
                if (ctx.KafkaSessions.TryGetValue(name, out var session))
                {
                    session.Dispose();
                    ctx.KafkaSessions.Remove(name);
                }
                node.ResultText = $"Kafka 已关闭 | {name}";
                return null;
            }

            default:
                throw new InvalidOperationException(
                    $"未知的 Kafka 操作: {op}（支持 Produce / Consume / Flush / Close）");
        }
    }

    private KafkaSession EnsureKafka(RunContext ctx, FlowNode node, string name, bool needProducer)
    {
        var cfg = node.Config;
        string bootstrap = ResolveTemplate(cfg.KafkaBootstrapServers, ctx.Vars).Trim();
        string username = ResolveTemplate(cfg.KafkaUsername, ctx.Vars);
        string security = (cfg.KafkaSecurityProtocol ?? "Plaintext").Trim();
        string groupId = ResolveTemplate(cfg.KafkaGroupId, ctx.Vars).Trim();

        if (string.IsNullOrWhiteSpace(bootstrap))
            throw new InvalidOperationException("Kafka 节点未配置 BootstrapServers");

        string signature = $"{bootstrap}|{username}|{security}";

        KafkaSession session;
        if (ctx.KafkaSessions.TryGetValue(name, out var existing))
        {
            if (existing.BaseSignature != signature)
            {
                existing.Dispose();
                ctx.KafkaSessions.Remove(name);
                session = new KafkaSession { BaseSignature = signature };
                ctx.KafkaSessions[name] = session;
            }
            else
            {
                session = existing;
            }
        }
        else
        {
            session = new KafkaSession { BaseSignature = signature };
            ctx.KafkaSessions[name] = session;
        }

        var securityProtocol = Enum.TryParse<SecurityProtocol>(security, true, out var sp)
            ? sp
            : SecurityProtocol.Plaintext;

        try
        {
            if (needProducer)
            {
                if (session.Producer != null)
                    return session;

                var producerConfig = new ProducerConfig
                {
                    BootstrapServers = bootstrap,
                    ClientId = "flow-" + Guid.NewGuid().ToString("N")[..8],
                    SecurityProtocol = securityProtocol
                };
                ApplyKafkaSasl(producerConfig, securityProtocol, username,
                    ResolveTemplate(cfg.KafkaPassword, ctx.Vars));
                session.Producer = new ProducerBuilder<string, string>(producerConfig).Build();
                return session;
            }

            var reset = Enum.TryParse<AutoOffsetReset>(cfg.KafkaAutoOffsetReset, true, out var ar)
                ? ar
                : AutoOffsetReset.Latest;

            if (session.Consumer != null &&
                session.ConsumerGroupId == groupId &&
                session.ConsumerReset == reset)
                return session;

            session.CloseConsumer();

            var consumerConfig = new ConsumerConfig
            {
                BootstrapServers = bootstrap,
                ClientId = "flow-" + Guid.NewGuid().ToString("N")[..8],
                GroupId = string.IsNullOrWhiteSpace(groupId) ? "flow-test" : groupId,
                AutoOffsetReset = reset,
                EnableAutoCommit = true,
                SecurityProtocol = securityProtocol
            };
            ApplyKafkaSasl(consumerConfig, securityProtocol, username,
                ResolveTemplate(cfg.KafkaPassword, ctx.Vars));
            session.Consumer = new ConsumerBuilder<string, string>(consumerConfig).Build();
            session.ConsumerGroupId = groupId;
            session.ConsumerReset = reset;
            return session;
        }
        catch
        {
            session.Dispose();
            ctx.KafkaSessions.Remove(name);
            throw;
        }
    }

    private static void ApplyKafkaSasl(
        ClientConfig config,
        SecurityProtocol protocol,
        string username,
        string password)
    {
        if (protocol is SecurityProtocol.SaslPlaintext or SecurityProtocol.SaslSsl)
        {
            config.SaslMechanism = SaslMechanism.Plain;
            config.SaslUsername = username;
            config.SaslPassword = password;
        }
    }

    // ────────────────────────────── 通用协议节点（ProtocolKit）──────────────────────────────

    /// <summary>
    /// 协议节点不认得任何具体协议：把节点配置拼成 ProtocolCall（参数里的 ${变量} 先展开），
    /// 交给注册表执行，再把结果写回变量池。加一个协议 = 在 ProtocolKit 里写一个 provider，
    /// 这里、流程图表单、AI 提示词都不用再动。
    /// </summary>
    private async Task<string?> ExecProtocol(RunContext ctx, FlowNode node)
    {
        var cfg = node.Config;
        var call = new ProtocolCall
        {
            Protocol = ResolveTemplate(cfg.ProtocolKey, ctx.Vars).Trim(),
            Operation = ResolveTemplate(cfg.ProtocolOperation, ctx.Vars).Trim(),
            ConnectionName = ResolveTemplate(cfg.ProtocolConnectionName ?? "", ctx.Vars).Trim(),
            TimeoutMs = cfg.ProtocolTimeoutMs is > 0 and <= 120000 ? cfg.ProtocolTimeoutMs : 5000,
        };
        foreach (var p in cfg.ProtocolParams)
        {
            if (!p.IsEnabled || string.IsNullOrWhiteSpace(p.Key)) continue;
            call.Parameters[p.Key.Trim()] = ResolveTemplate(p.Value ?? "", ctx.Vars);
        }

        var result = await ProtocolRegistry.ExecuteAsync(call, ProtocolScopeOf(ctx), ctx.Ct);
        PublishProtocolResult(ctx, node, result);
        // 引擎的约定是"抛异常 = 节点失败"，返回值只用来选端口；直接把文案 return 出去会被当端口 id 用。
        if (!result.Success) throw new InvalidOperationException(result.Text);
        return null;
    }

    /// <summary>一次流程运行共用一个会话作用域；子流程沿用父作用域（同一条链路只建一次）。</summary>
    private static IProtocolSessionScope ProtocolScopeOf(RunContext ctx)
        => ctx.ProtocolScope ??= new ProtocolSessionScope($"流程 {ctx.Graph.Name}");

    /// <summary>
    /// 结果落变量池：断言与后续节点用 <c>__last_response__</c>（原始返回）、
    /// <c>__last_protocol_value__</c>（主值）与 <c>__last_protocol_decoded__</c>（解出的工程值）。
    /// 键名与协议无关 ⇒ 换协议不用改断言表达式。
    /// </summary>
    private static void PublishProtocolResult(RunContext ctx, FlowNode node, ProtocolResult result)
    {
        string response = result.Outputs.GetValueOrDefault("response") ?? result.Text;
        string value = result.Outputs.GetValueOrDefault("value") ?? response;
        ctx.Vars["__last_response__"] = response;
        ctx.Vars["__last_protocol_value__"] = value;
        if (result.Outputs.TryGetValue("decoded", out var decoded))
            ctx.Vars["__last_protocol_decoded__"] = decoded;
        if (result.Outputs.TryGetValue("values", out var rawValues))
            ctx.Vars["__last_protocol_values__"] = rawValues;
        if (result.Success && !string.IsNullOrWhiteSpace(node.Config.OutputVariable))
            ctx.Vars[node.Config.OutputVariable] = value;
        // provider 的文案已经带协议名、地址与取值，不再二次拼接
        node.ResultText = result.Text;
    }

    // ────────────────────────────── 工具方法 ──────────────────────────────

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrlOverride))
            return BaseUrlOverride.Trim().TrimEnd('/');

        var configured = _storage?.ConfigModel?.UserConfig?.Url;
        if (Uri.TryCreate(configured, UriKind.Absolute, out var uri))
            return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');

        return "";
    }

    private string ResolveUrl(string rawUrl, RunContext ctx, string what)
    {
        string raw = ResolveTemplate(rawUrl, ctx.Vars).Trim();

        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"{what} URL 为空");

        if (raw.Contains("${"))
            throw new InvalidOperationException($"{what} URL 包含未定义变量: {raw}");

        if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute)
            && (absolute.Scheme is "http" or "https" or "data" or "about" or "file" or "blob"))
        {
            return raw;
        }

        if (string.IsNullOrWhiteSpace(ctx.BaseUrl))
            throw new InvalidOperationException(
                $"URL “{raw}” 是相对地址，但系统地址未配置。请在“配置”中填写用户 URL。");

        if (!Uri.TryCreate(ctx.BaseUrl, UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException($"系统地址无效: {ctx.BaseUrl}");

        return new Uri(baseUri, raw).ToString();
    }

    private static void ThrowIfFailed(FlowAutomationResult result, string action)
    {
        if (!result.Success)
            throw new InvalidOperationException($"{action}失败: {result.Message}");
    }

    /// <summary>变量替换引擎：将 ${varName} 替换为真实值；支持 ${row.field} 读取 JSON 字段</summary>
    private static string ResolveTemplate(string? template, Dictionary<string, object> vars)
    {
        if (string.IsNullOrEmpty(template)) return "";
        return Regex.Replace(template, @"\$\{(.+?)\}", m =>
        {
            var key = m.Groups[1].Value.Trim();
            return TryResolveVariable(key, vars, out var value) ? value : m.Value;
        });
    }

    private static bool TryResolveVariable(
        string key,
        Dictionary<string, object> vars,
        out string value)
    {
        if (vars.TryGetValue(key, out var direct))
        {
            value = direct?.ToString() ?? "";
            return true;
        }

        int sep = key.IndexOfAny(new[] { '.', '[' });
        if (sep <= 0)
        {
            value = "";
            return false;
        }

        string root = key[..sep];
        if (!vars.TryGetValue(root, out var rootValue))
        {
            value = "";
            return false;
        }

        try
        {
            var token = rootValue as JToken
                        ?? JToken.Parse(rootValue?.ToString() ?? "");
            var child = token.SelectToken("$" + key[sep..]);
            if (child == null || child.Type == JTokenType.Null)
            {
                value = "";
                return false;
            }

            value = child.ToString();
            return true;
        }
        catch
        {
            value = "";
            return false;
        }
    }

    /// <summary>JsonPath 提取（Newtonsoft）</summary>
    private static string? ExtractByJsonPath(string json, string path)
    {
        try
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(path)) return null;
            var token = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JToken>(json);
            var result = token?.SelectToken(path);
            return result?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>简易 JsonPath（支持 $.a.b[0].c，作为 Newtonsoft 的兜底）</summary>
    private static string? ExtractJsonValue(string json, string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(jsonPath))
            return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var element = doc.RootElement;

            var path = jsonPath.TrimStart('$').TrimStart('.');
            if (string.IsNullOrEmpty(path))
                return element.GetRawText();

            foreach (var seg in ParseJsonPathSegments(path))
            {
                if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (string.IsNullOrEmpty(seg.Key) || !element.TryGetProperty(seg.Key, out element))
                        return null;
                }
                else if (element.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    int idx = seg.Index ?? 0;
                    var arr = element.EnumerateArray().ToList();
                    if (idx < 0 || idx >= arr.Count) return null;
                    element = arr[idx];

                    if (!string.IsNullOrEmpty(seg.Key))
                    {
                        if (!element.TryGetProperty(seg.Key, out element))
                            return null;
                    }
                }
                else
                {
                    return null;
                }
            }

            return element.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => element.GetString(),
                System.Text.Json.JsonValueKind.Number => element.GetRawText(),
                System.Text.Json.JsonValueKind.True => "true",
                System.Text.Json.JsonValueKind.False => "false",
                System.Text.Json.JsonValueKind.Null => null,
                _ => element.GetRawText()
            };
        }
        catch
        {
            return null;
        }
    }

    private static List<JsonPathSegment> ParseJsonPathSegments(string path)
    {
        var result = new List<JsonPathSegment>();

        foreach (var part in path.Split('.'))
        {
            if (string.IsNullOrEmpty(part)) continue;

            int bracketStart = part.IndexOf('[');
            if (bracketStart >= 0)
            {
                int bracketEnd = part.IndexOf(']');
                if (bracketEnd > bracketStart)
                {
                    string key = part[..bracketStart];
                    string idxStr = part[(bracketStart + 1)..bracketEnd];

                    if (int.TryParse(idxStr, out int idx))
                    {
                        if (!string.IsNullOrEmpty(key))
                            result.Add(new JsonPathSegment { Key = key });
                        result.Add(new JsonPathSegment { Index = idx });
                        continue;
                    }
                }
            }

            result.Add(new JsonPathSegment { Key = part });
        }

        return result;
    }

    private sealed class JsonPathSegment
    {
        public string Key { get; set; } = "";
        public int? Index { get; set; }
    }

    private static string? ExtractXPathValue(string html, string xpath)
    {
        try
        {
            var doc = new HtmlAgilityPack.HtmlDocument();
            doc.LoadHtml(html);
            return doc.DocumentNode.SelectSingleNode(xpath)?.InnerText?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractLoginToken(string content, string tokenPath)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;

        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(tokenPath)) paths.Add(tokenPath);
        paths.AddRange(new[]
        {
            "$.token", "$.data.token", "$.access_token", "$.data.access_token",
            "$.data.tokenValue", "$.result.token"
        });

        foreach (var path in paths.Distinct())
        {
            var token = ExtractByJsonPath(content, path);
            if (!string.IsNullOrWhiteSpace(token)) return token;
        }

        return null;
    }

    private static List<FlowCookie> ExtractResponseCookies(HttpResponseMessage response)
    {
        var cookies = new List<FlowCookie>();
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            return cookies;

        string host = response.RequestMessage?.RequestUri?.Host ?? "";

        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var segments = raw.Split(';');
            var pair = segments[0];
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;

            string name = pair[..eq].Trim();
            string value = pair[(eq + 1)..].Trim();

            bool secure = false;
            bool httpOnly = false;
            string domain = host;
            string path = "/";
            DateTime? expires = null;

            foreach (var segment in segments.Skip(1))
            {
                var attr = segment.Trim();
                if (attr.StartsWith("Secure", StringComparison.OrdinalIgnoreCase)) secure = true;
                else if (attr.StartsWith("HttpOnly", StringComparison.OrdinalIgnoreCase)) httpOnly = true;
                else if (attr.StartsWith("Domain=", StringComparison.OrdinalIgnoreCase))
                    domain = attr["Domain=".Length..].Trim().TrimStart('.');
                else if (attr.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))
                    path = attr["Path=".Length..].Trim();
                else if (attr.StartsWith("Expires=", StringComparison.OrdinalIgnoreCase)
                         && DateTime.TryParse(attr["Expires=".Length..].Trim(), out var exp))
                    expires = exp.ToUniversalTime();
            }

            cookies.Add(new FlowCookie(name, value, domain, path, secure, httpOnly, expires));
        }

        return cookies;
    }

    private static string NormalizeOperator(string? op)
    {
        return (op ?? "").Trim().ToLowerInvariant()
            .Replace("-", "")
            .Replace("_", "")
            .Replace(" ", "")
            .Replace("==", "equals")
            .Replace("!=", "notequals")
            .Replace(">=", "greaterorequal")
            .Replace("<=", "lessorequal")
            .Replace(">", "greaterthan")
            .Replace("<", "lessthan")
            .Replace("=", "equals");
    }

    private static string ReplaceJsonPaths(string expression, RunContext ctx)
    {
        if (!expression.Contains('$')) return expression;
        if (!ctx.Vars.TryGetValue("__last_response__", out var value)) return expression;

        string json = value?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(json)) return expression;

        return Regex.Replace(expression, @"\$[A-Za-z0-9_.\[\]]+",
            m => ExtractByJsonPath(json, m.Value) ?? "null");
    }

    /// <summary>表达式求值（支持 == != > < >= <= contains startsWith endsWith && || !）</summary>
    private static bool EvalExpression(string expression, Dictionary<string, object> vars)
    {
        if (string.IsNullOrWhiteSpace(expression)) return false;

        string resolved = ResolveTemplate(expression, vars).Trim();

        if (resolved.Contains("||"))
            return resolved.Split("||").Any(part => EvalExpression(part.Trim(), vars));

        if (resolved.Contains("&&"))
            return resolved.Split("&&").All(part => EvalExpression(part.Trim(), vars));

        if (resolved.StartsWith('!') && !resolved.StartsWith("!="))
            return !EvalExpression(resolved[1..], vars);

        return EvalSingleExpression(resolved, vars);
    }

    private static bool EvalSingleExpression(string expression, Dictionary<string, object> vars)
    {
        expression = expression.Trim();
        if (string.IsNullOrEmpty(expression)) return false;

        if (bool.TryParse(expression, out bool literal)) return literal;

        if (double.TryParse(expression, out double number)) return number != 0;

        var match = Regex.Match(
            expression,
            @"^(.+?)\s*(notEquals|equals|contains|startsWith|endsWith|matches|==|!=|>=|<=|>|<|=)\s*(.+)$",
            RegexOptions.IgnoreCase);

        if (!match.Success)
        {
            if (vars.TryGetValue(expression.Trim('"', '\''), out var v))
                return IsTruthy(v?.ToString() ?? "");
            return IsTruthy(expression.Trim('"', '\''));
        }

        string left = match.Groups[1].Value.Trim().Trim('"', '\'');
        string op = match.Groups[2].Value.Trim();
        string right = match.Groups[3].Value.Trim().Trim('"', '\'');

        if (vars.TryGetValue(left, out var lv)) left = lv?.ToString() ?? "";
        if (vars.TryGetValue(right, out var rv)) right = rv?.ToString() ?? "";

        return op.ToLowerInvariant() switch
        {
            "==" or "=" or "equals" => left == right,
            "!=" or "notequals" => left != right,
            "contains" => left.Contains(right, StringComparison.Ordinal),
            "startswith" => left.StartsWith(right, StringComparison.Ordinal),
            "endswith" => left.EndsWith(right, StringComparison.Ordinal),
            "matches" => Regex.IsMatch(left, right),
            ">" => TryCompare(left, right, (a, b) => a > b),
            "<" => TryCompare(left, right, (a, b) => a < b),
            ">=" => TryCompare(left, right, (a, b) => a >= b),
            "<=" => TryCompare(left, right, (a, b) => a <= b),
            _ => false
        };
    }

    private static bool IsTruthy(string value)
    {
        if (bool.TryParse(value, out bool b)) return b;
        if (double.TryParse(value, out double d)) return d != 0;
        return !string.IsNullOrWhiteSpace(value)
               && !value.Equals("0", StringComparison.OrdinalIgnoreCase)
               && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= max ? value : value[..max] + "...";
    }

    private static bool IsSensitiveInput(string? selector)
    {
        if (string.IsNullOrEmpty(selector)) return false;
        string lower = selector.ToLowerInvariant();
        return lower.Contains("password") || lower.Contains("passwd") || lower.Contains("pwd")
               || selector.Contains("密码", StringComparison.Ordinal);
    }

    private static void OnUi(Action action) => UiThread.Run(action);

    private static void ActivateConnections(RunContext ctx, IEnumerable<FlowConnection> connections)
    {
        var pending = connections.ToList();
        if (pending.Count == 0) return;
        OnUi(() =>
        {
            foreach (var conn in pending)
                conn.IsActive = true;
        });
    }

    private void Notify(
        IProgress<NodeExecutionEvent>? progress,
        string nodeId,
        NodeStatus status,
        string msg,
        long ms,
        string connId = "")
    {
        var evt = new NodeExecutionEvent
        {
            NodeId = nodeId,
            Status = status,
            Message = msg,
            ElapsedMs = ms,
            ActiveConnectionId = connId
        };

        progress?.Report(evt);
        NodeStateChanged?.Invoke(this, evt);
    }
}
