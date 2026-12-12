using System.Net;
using System.Net.Sockets;
using System.Windows;
using Agent.Tools;
using Core.Enums;
using Core.Models;
using Newtonsoft.Json;
using Shared.Services;
using Core.Services;
using Tools.Services;

// 验证"执行链上的通用协议步骤"（Web 自动化 / 业务场景共用的 protocol_call）：
// 全程跑真实 Modbus TCP 报文 —— 引擎自带从站仿真 ↔ 主站读写，含变量引用、参数摊平、
// 隐式寄存器宽度、错误文案与 PlaywrightTools 工具分发。
int pass = 0, fail = 0;
void Check(bool ok, string what, string evidence = "")
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}{(evidence.Length > 0 ? " — " + evidence : "")}");
    if (ok) pass++; else fail++;
}

static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

/// <summary>从仓库根读宿主源码：协议路由是"改了就不出声"的那类代码，只能靠契约断言钉住。</summary>
static string Source(string relative)
{
    foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
    return "";
}

static Dictionary<string, string?> Args(
    string protocol, string operation, params (string Key, string Value)[] extra)
{
    var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["protocol"] = protocol,
        ["operation"] = operation,
    };
    foreach (var (k, v) in extra) d[k] = v;
    return d;
}

int port = FreePort();
var runner = new ProtocolStepRunner("verify-protocol-steps");

string sim = await runner.RunAsync(Args("modbus_tcp", "simulate",
    ("connection", "sim1"), ("host", "127.0.0.1"), ("port", port.ToString()),
    ("preset", "HR42=1234, CO5=1")));
Check(sim.Contains("仿真"), "P1 从站仿真启动", sim);

string read = await runner.RunAsync(Args("modbus_tcp", "read_holding_registers",
    ("connection", "mb1"), ("host", "127.0.0.1"), ("port", port.ToString()),
    ("address", "42"), ("output", "hr42")));
Check(read.Contains("1234") && runner.Vars.GetValueOrDefault("hr42") == "1234",
    "P2 读预置寄存器并落变量", read);

runner.Vars["addr"] = "42";
string chained = await runner.RunAsync(Args("modbus_tcp", "read_holding_registers",
    ("connection", "mb1"), ("address", "${addr}")));
Check(chained.Contains("1234"), "P3 参数里的 ${变量} 引用生效", chained);

string nested = await runner.RunAsync(Args("modbus_tcp", "read_holding_registers",
    ("params", @"{""connection"":""mb1"",""address"":""42"",""output"":""hrNested""}")));
Check(nested.Contains("1234") && runner.Vars.GetValueOrDefault("hrNested") == "1234",
    "P4 嵌套 params 对象被摊平", nested);

string writeF = await runner.RunAsync(Args("modbus_tcp", "write_register",
    ("connection", "mb1"), ("address", "100"), ("valueType", "Float32"), ("value", "3.14159")));
Check(writeF.Contains("3.14159"), "P5 写 Float32 不必再数寄存器（点数按类型补齐）", writeF);

string readF = await runner.RunAsync(Args("modbus_tcp", "read_holding_registers",
    ("connection", "mb1"), ("address", "100"), ("valueType", "Float32")));
string decoded = runner.Vars.GetValueOrDefault("__last_protocol_decoded__") ?? "";
Check(decoded.StartsWith("3.1415"), "P6 工程值写入 __last_protocol_decoded__", readF + " | " + decoded);

string shortCount = await runner.RunAsync(Args("modbus_tcp", "write_register",
    ("connection", "mb1"), ("address", "100"), ("valueType", "Float32"),
    ("count", "1"), ("value", "1")));
Check(shortCount.Contains("失败") && shortCount.Contains("点数只填了 1"),
    "P7 显式填错点数仍被拦在配置期", shortCount);

string badProto = await runner.RunAsync(Args("opc_ua", "read"));
Check(badProto.Contains("未知协议") && badProto.Contains("modbus_tcp"),
    "P8 未注册协议给出可读清单", badProto);

string badOp = await runner.RunAsync(Args("modbus_tcp", "", ("host", "127.0.0.1")));
Check(badOp.Contains("缺少 operation") && badOp.Contains("read_coils"),
    "P9 缺操作键时列出该协议的操作", badOp);

// ── 产品里 Web 自动化步骤的真实入口：PlaywrightTools.ExecuteToolAsync ──────────
var tools = new PlaywrightTools(null!);
string toolJson = JsonConvert.SerializeObject(new
{
    protocol = "modbus_tcp",
    operation = "read_holding_registers",
    connection = "mb1",
    host = "127.0.0.1",
    port = port.ToString(),
    address = "42",
    output = "hr42b",
});
string viaTool = await tools.ExecuteToolAsync("protocol_call", toolJson);
Check(viaTool.Contains("1234") && tools.Protocol.Vars.GetValueOrDefault("hr42b") == "1234",
    "P10 protocol_call 工具分发到协议层", viaTool);

string viaToolBad = await tools.ExecuteToolAsync("protocol_call",
    JsonConvert.SerializeObject(new { protocol = "modbus_tcp", operation = "read_coils", connection = "mb1", address = "99999999" }));
Check(viaToolBad.Contains("失败"), "P11 工具失败文案含失败标记（执行器据此判红）", viaToolBad);

string stopSim = await runner.RunAsync(Args("modbus_tcp", "disconnect", ("connection", "sim1")));
Check(stopSim.Contains("已断开"), "P12 Disconnect 关掉仿真", stopSim);

// ── 业务场景那行的写法（ScenarioService 直接把这行文本交给 runner）────────────
string simAgain = await runner.RunStepAsync(
    @"调用协议 ""modbus_tcp.simulate"" 参数 {""connection"":""sim2"",""host"":""127.0.0.1"",""port"":"""
    + port + @""",""preset"":""HR42=1234, CO5=1""}");
Check(simAgain.Contains("仿真"), "S1 场景行：参数 JSON 写法", simAgain);

string stepJson = await runner.RunStepAsync(
    @"调用协议 ""modbus_tcp.read_holding_registers"" 参数 {""address"":42,""connection"":""mb2"",""host"":""127.0.0.1"",""port"":"
    + port + @",""output"":""hrStep""}");
Check(stepJson.Contains("1234") && runner.Vars.GetValueOrDefault("hrStep") == "1234",
    "S2 场景行：读值落进变量", stepJson);

string stepKv = await runner.RunStepAsync(
    @"协议 ""modbus_tcp.read_coils"" 参数 connection=mb2 address=0 count=9 output=coils");
Check(stepKv.Contains("0,0,0,0,0,1") && runner.Vars.GetValueOrDefault("coils")?.StartsWith("0,0,0,0,0,1") == true,
    "S3 场景行：k=v 参数写法（复用上一条建的连接）", stepKv);

string stepBad = await runner.RunStepAsync("""协议 "modbus_tcp" 参数 address=42""");
Check(stepBad.Contains("失败") && stepBad.Contains("协议键.操作键"), "S4 场景行：写法不全给出示例", stepBad);

string stepBadJson = await runner.RunStepAsync("""协议 "modbus_tcp.read_coils" 参数 {address=42}""");
Check(stepBadJson.Contains("失败") && stepBadJson.Contains("参数"), "S5 场景行：参数段写坏不静默丢弃", stepBadJson);

await runner.RunStepAsync("""协议 "modbus_tcp.disconnect" 参数 connection=sim2""");

// ── 接口测试：ApiProtocol.ProtocolKit 这一类请求（ProtocolKitApiService）────────
// 字段语义＝方法→操作键、URL→点位地址、Body→写入值、Params→连接参数，全部由描述子决定。
var kitSimPort = FreePort();
string kitSim = await runner.RunAsync(Args("modbus_tcp", "simulate",
    ("connection", "kitSim"), ("host", "127.0.0.1"), ("port", kitSimPort.ToString()),
    ("preset", "HR42=1234")));

var kit = new ProtocolKitApiService();
ApiRequestModel KitRequest(string operation, string address, params (string, string)[] conn)
{
    var r = new ApiRequestModel
    {
        Protocol = ApiProtocol.ProtocolKit,
        ProtocolKey = "modbus_tcp",
        Method = operation,
        Url = address,
    };
    foreach (var (k, v) in conn) r.Params.Add(new KeyValueModel { Key = k, Value = v, IsEnabled = true });
    return r;
}
var kitConn = new[] { ("host", "127.0.0.1"), ("port", kitSimPort.ToString()) };

var kitResp = new ApiResponseModel();
await kit.ExecuteAsync(KitRequest("read_holding_registers", "42", kitConn), kitResp, default);
Check(kitResp.Status == ApiTestStatus.Success && kitResp.RawBody.Contains("1234"),
    "K1 协议读请求判成败并把主值放进 body", $"{kitResp.Status} | {kitResp.RawBody}");

// 会话池按「协议|连接名|参数指纹」缓存，同一条链路只连一次
Check(kit.IsConnected, "K2 协议连接由服务持有（IsConnected）");

var kitWriteReq = KitRequest("write_coil", "7", kitConn);
kitWriteReq.Body = "1";   // Body＝写入值（不再新增字段）
var kitWrite = new ApiResponseModel();
await kit.ExecuteAsync(kitWriteReq, kitWrite, default);
Check(kitWrite.Status == ApiTestStatus.Success,
    "K3 写请求取 Body 作为写入值（Body→值，不用新字段）", kitWrite.StatusDescription);

var kitReadBack = new ApiResponseModel();
await kit.ExecuteAsync(KitRequest("read_coils", "7", kitConn), kitReadBack, default);
Check(kitReadBack.RawBody.Contains("1"),
    "K3b 写入的值能从同一条链路读回", kitReadBack.RawBody);

var kitAssert = KitRequest("read_holding_registers", "42", kitConn);
kitAssert.Assertions.Add(new AssertionModel
{ Field = "body", Operator = "contains", Expected = "1234" });
var kitAssertResp = new ApiResponseModel();
await kit.ExecuteAsync(kitAssert, kitAssertResp, default);
Check(kitAssertResp.AssertionResults.Count > 0 && !kitAssertResp.AssertionResults.Any(a => !a.Passed),
    "K4 断言跑在协议结果上（与 HTTP 同一套判据）", kitAssertResp.AssertionResults[0].Message);

kitAssert.Assertions.Clear();
kitAssert.Assertions.Add(new AssertionModel
{ Field = "body", Operator = "equals", Expected = "0000" });
var kitBadAssert = new ApiResponseModel();
await kit.ExecuteAsync(kitAssert, kitBadAssert, default);
Check(kitBadAssert.Status == ApiTestStatus.Failed && kitResp.Status == ApiTestStatus.Success,
    "K5 读成功但断言不符仍判红（协议不会自己宣布通过）", kitBadAssert.StatusDescription);

var kitUnknown = new ApiResponseModel();
await kit.ExecuteAsync(new ApiRequestModel
{
    Protocol = ApiProtocol.ProtocolKit, ProtocolKey = "opc_ua", Method = "read", Url = "ns=2;s=x",
}, kitUnknown, default);
Check(kitUnknown.Status == ApiTestStatus.Failed && kitUnknown.StatusDescription.Contains("未知协议"),
    "K6 未注册协议键给可读失败而不是抛异常", kitUnknown.StatusDescription);

var kitS7 = new ApiResponseModel();
var kitS7Req = KitRequest("read", "DB1.DBX0.0",
    ("host", "127.0.0.1"), ("port", FreePort().ToString()));
kitS7Req.ProtocolKey = "siemens_s7";
await kit.ExecuteAsync(kitS7Req, kitS7, default);
Check(kitS7.Status == ApiTestStatus.Failed && kitS7.StatusDescription.Contains("S7")
      && !kitS7.StatusDescription.Contains("未知协议"),
    "K7 换一个协议不用改这个服务（同一条路由走到 S7 provider）", kitS7.StatusDescription);

await kit.DisconnectAsync();
Check(!kit.IsConnected, "K8 Disconnect 释放本服务的全部会话（会话池空了才叫断开）");

Check(Enum.GetNames<ApiProtocol>().Count(n => n == "ProtocolKit") == 1,
    "K9 枚举只加「ProtocolKit」这一类，具体协议在注册表里（加协议不改枚举）",
    string.Join(",", Enum.GetNames<ApiProtocol>()));

var vis = new Shared.Converters.ProtocolToVisibilityConverter();
Check(vis.Convert(ApiProtocol.ProtocolKit, typeof(Visibility), "HTTP,ProtocolKit", null!) is Visibility.Visible
      && vis.Convert(ApiProtocol.MQTT, typeof(Visibility), "HTTP,ProtocolKit", null!) is Visibility.Collapsed,
    "K10 可见性转换器认逗号协议列表（一块 UI 服务多种协议）");

await runner.RunAsync(Args("modbus_tcp", "disconnect", ("connection", "kitSim")));

// ── 宿主接线契约：这四条断了不会编译报错，只会让"打通"变成"看着通了"──────────
string scenarioSrc = Source("src/Tools/Services/ScenarioService.cs");
string apiVmSrc = Source("src/TestModule/ViewModels/ApiTestViewModel.cs");
string apiViewSrc = Source("src/TestModule/Views/ApiTestView.xaml");
string runnerSrc = Source("src/Shared/Services/ProtocolStepRunner.cs");

Check(scenarioSrc.Contains("case ApiProtocol.ProtocolKit:")
      && scenarioSrc.Contains("_kitApi.ExecuteAsync(apiModel"),
    "T1 业务场景引用协议类接口时路由到 ProtocolKitApiService", "ScenarioService");

Check(apiVmSrc.Contains("ApiProtocol.ProtocolKit => _kitService")
      && apiVmSrc.Contains("target.ProtocolKey = source.ProtocolKey"),
    "T2 接口测试的发送入口按枚举分派，且克隆会带上协议键", "ApiTestViewModel");

Check(apiViewSrc.Contains("ItemsSource=\"{Binding ProtocolKitCatalog}\"")
      && apiViewSrc.Contains("SelectedValue=\"{Binding CurrentRequest.ProtocolKey")
      && !apiViewSrc.Contains("Modbus", StringComparison.OrdinalIgnoreCase),
    "T3 界面候选项来自描述子目录，XAML 里没有一个协议名（加协议不改界面）");

Check(runnerSrc.Contains("ProtocolRegistry.Find") && !runnerSrc.Contains("ModbusTcpProvider")
      && !runnerSrc.Contains("SiemensS7Provider"),
    "T4 步骤执行器只查注册表、不点名 provider（加协议不改共用执行器）");

Check(apiViewSrc.Contains("StaticResource ApiProtocolValues")
      && apiViewSrc.Contains("SelectedValue=\"{Binding CurrentRequest.Protocol, Mode=TwoWay}\""),
    "T5 接口界面能切换接口类型（ProtocolKit 有入口，不用手改 JSON 资产）");

string explorerSrc = Source("src/EditorModule/ViewModels/ExplorerPanelViewModel.cs");
Check(explorerSrc.Contains("ProtocolRegistry.FindDescriptor(nodeName)")
      && explorerSrc.Contains("kitDescriptor!.SuggestAddress(0)"),
    "T5b 树上按目录名命中注册表就能建协议类接口（不为每个协议改宿主）");

// ── 平台用例：Web 自动化跑真网关时怎么走协议（离线只做静态体检，不联网）──────
string suiteJson = Source("src/TestModule/tools/run-sut-suite/cases-platform/13-协议采集联动.json");
Check(suiteJson.Length > 0, "T5 协议联动用例文件存在（run-sut-suite/cases-platform）");

var suiteCases = Newtonsoft.Json.Linq.JObject.Parse(suiteJson)["cases"]!
    .OfType<Newtonsoft.Json.Linq.JObject>().ToList();
var kitSteps = suiteCases
    .SelectMany(c => c["steps"]!.OfType<Newtonsoft.Json.Linq.JObject>())
    .Where(s => (string?)s["tool"] == "protocol_call").ToList();
Check(kitSteps.Count >= 4, "T6 用例里确有 protocol_call 步骤（协议步与界面步混排）",
    $"{suiteCases.Count} 例 / {kitSteps.Count} 步");

var knownProto = ProtocolKit.ProtocolRegistry.Providers.Select(p => p.Descriptor.Key).ToHashSet();
var negativeIds = suiteCases
    .Where(c => c["tags"]?.OfType<Newtonsoft.Json.Linq.JToken>()
        .Any(t => (string?)t == "negative") == true)
    .Select(c => (string?)c["id"] ?? "").ToHashSet();
var strictProto = suiteCases
    .Where(c => !negativeIds.Contains((string?)c["id"] ?? ""))
    .SelectMany(c => c["steps"]!.OfType<Newtonsoft.Json.Linq.JObject>())
    .Where(s => (string?)s["tool"] == "protocol_call")
    .Select(s => (string?)s["args"]?["protocol"] ?? "")
    .Where(k => k.Length > 0).Distinct().ToList();
Check(strictProto.Count > 0 && strictProto.All(knownProto.Contains),
    "T7 正向用例的协议键全在注册表里（负面用例才允许写不存在的键）", string.Join(" / ", strictProto));

Check(!suiteJson.ToLowerInvariant().Contains("password") && !suiteJson.ToLowerInvariant().Contains("token"),
    "T8 用例产物里没有口令字段（铁律：产物不落明文凭据）");

// ── AI 侧：动态工具导出 + 按步骤筛选（自愈/补步骤时要能拿到协议工具）──────────
var fns = Agent.Providers.DynamicToolProvider.GetPlaywrightFunctions(tools).ToList();
Check(fns.Any(f => f.Name == "ProtocolCall"), "A1 ProtocolCall 已导出为 AI 工具",
    $"{fns.Count} 个工具");

var picked = Agent.Providers.ToolSetPolicy.Select(fns,
    new Core.Models.TestCaseStep { ToolName = "protocol_call" });
Check(picked.Any(f => f.Name == "ProtocolCall"), "A2 protocol_call 步骤的自愈工具集含协议工具",
    $"{picked.Count} 个");

var pickedByAction = Agent.Providers.ToolSetPolicy.Select(fns,
    new Core.Models.TestCaseStep { StepAction = "读取 PLC 保持寄存器 42" });
Check(pickedByAction.Any(f => f.Name == "ProtocolCall"), "A3 文本提到 PLC/寄存器时自动带上协议工具",
    $"{pickedByAction.Count} 个");

runner.CloseSessions();
tools.CloseProtocolSessions();

Console.WriteLine($"\n结果: {pass} 通过, {fail} 失败");
return fail == 0 ? 0 : 1;
