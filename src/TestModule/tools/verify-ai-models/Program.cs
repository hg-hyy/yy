// verify-ai-models：多模型（按 AiTaskType）解析契约校验（2026-10-16）
//
// 背景——Agent 项目原来只能使用一个模型（ConfigModel.LastModelName 单模型），
// 现升级为按 AiTaskType（General/OCR/Chat/Test/Generate）分别配置、每类型单激活：
//   · AiModel.TaskType / IsActive（用户已加字段）
//   · AiModelResolver（Core 单一真源：解析 + 归一 + 互斥激活）
//   · AgentFactory.CreateTestAgent/CreateChatAgent/CreateGeneralAgent(taskType)
//     与 ChatModule 的 AiManager / ChatPanel 均走该真源
// 本 harness 走产品真实路径：
//   ① JsonConvert 反序列化（settings 与 App.xaml.cs 全局配置逐字一致，含老配置迁移）
//   ② AiModelResolver.Resolve / NormalizeActiveModels / Activate 全部分支
// 断言：解析优先级六层、五类型互不干扰、单激活不变量、老配置平滑升级、
//       序列化 round-trip 保真。
using Core.Enums;
using Core.Models;
using Newtonsoft.Json;

// 与 App.xaml.cs 的全局序列化配置保持一致（否则枚举/大小写行为与产品不一致）
JsonConvert.DefaultSettings = () => new JsonSerializerSettings
{
    Formatting = Formatting.Indented,
    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
    ObjectCreationHandling = ObjectCreationHandling.Replace,
    ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
    DateFormatString = "yyyy-MM-dd HH:mm:ss",
    Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() }
};

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
    else { fail++; Console.WriteLine($"  [FAIL] {name} {detail}"); }
}

static AiModel M(string model, AiTaskType type, bool active = false) =>
    new()
    {
        ProviderName = "OpenAI",
        ApiKey = "sk-test",   // gate-ok: fake-credential（明显假值）
        Model = model,
        Endpoint = "https://api.edgefn.net/v1",
        TaskType = type,
        IsActive = active
    };

static Dictionary<string, AiModel> D(params (string key, AiModel m)[] items)
{
    var d = new Dictionary<string, AiModel>();
    foreach (var (k, m) in items) d[k] = m;
    return d;
}

// ── T1 同类型激活优先 ──
Console.WriteLine("===== T1 同类型激活优先 =====");
var t1 = D(
    ("chat-a", M("chat-a", AiTaskType.Chat)),
    ("chat-b", M("chat-b", AiTaskType.Chat, active: true)),
    ("gen", M("gen", AiTaskType.General, active: true)));
Check("T1 Chat 解析到激活的 chat-b（而非字典序首个）",
    ReferenceEquals(AiModelResolver.Resolve(t1, AiTaskType.Chat, "gen"), t1["chat-b"]));

// ── T2 无激活取同类型首个 ──
Console.WriteLine("===== T2 无激活取同类型首个 =====");
var t2 = D(("chat-a", M("chat-a", AiTaskType.Chat)), ("chat-b", M("chat-b", AiTaskType.Chat)));
Check("T2 Chat 无激活时取同类型首个 chat-a",
    ReferenceEquals(AiModelResolver.Resolve(t2, AiTaskType.Chat), t2["chat-a"]));

// ── T3 同类型内 LastModelName 优先于字典序 ──
Console.WriteLine("===== T3 同类型内 LastModelName 粘性 =====");
var t3 = D(
    ("gen-a", M("gen-a", AiTaskType.General)),
    ("gen-b", M("gen-b", AiTaskType.General)),
    ("chat", M("chat", AiTaskType.Chat, active: true)));
Check("T3 General 无激活但 LastModelName=gen-b → gen-b（粘性，老配置行为不变）",
    ReferenceEquals(AiModelResolver.Resolve(t3, AiTaskType.General, "gen-b"), t3["gen-b"]));

// ── T4 无该类型跨类型回退 LastModelName ──
Console.WriteLine("===== T4 无该类型回退 LastModelName =====");
var t4 = D(("gen-a", M("gen-a", AiTaskType.General)), ("gen-b", M("gen-b", AiTaskType.General)));
Check("T4 Test 无同类型模型 → 回退 LastModelName gen-b",
    ReferenceEquals(AiModelResolver.Resolve(t4, AiTaskType.Test, "gen-b"), t4["gen-b"]));

// ── T5 LastModelName 失效回退首个 ──
Console.WriteLine("===== T5 LastModelName 失效 =====");
Check("T5 LastModelName 指向不存在配置 → 回退首个 gen-a",
    ReferenceEquals(AiModelResolver.Resolve(t4, AiTaskType.Test, "ghost"), t4["gen-a"]));
Check("T5b LastModelName 为空 → 回退首个 gen-a",
    ReferenceEquals(AiModelResolver.Resolve(t4, AiTaskType.Test, null), t4["gen-a"]));

// ── T6 空字典返回 null ──
Console.WriteLine("===== T6 空字典 =====");
Check("T6 空字典 Resolve 返回 null",
    AiModelResolver.Resolve(new Dictionary<string, AiModel>(), AiTaskType.Chat, "x") == null);

// ── T7 五类型互不干扰 ──
Console.WriteLine("===== T7 五类型互不干扰 =====");
var t7 = D(
    ("g", M("g", AiTaskType.General, active: true)),
    ("o", M("o", AiTaskType.OCR, active: true)),
    ("c", M("c", AiTaskType.Chat, active: true)),
    ("t", M("t", AiTaskType.Test, active: true)),
    ("gen", M("gen", AiTaskType.Generate, active: true)));
Check("T7 General→g", ReferenceEquals(AiModelResolver.Resolve(t7, AiTaskType.General), t7["g"]));
Check("T7 OCR→o", ReferenceEquals(AiModelResolver.Resolve(t7, AiTaskType.OCR), t7["o"]));
Check("T7 Chat→c", ReferenceEquals(AiModelResolver.Resolve(t7, AiTaskType.Chat), t7["c"]));
Check("T7 Test→t", ReferenceEquals(AiModelResolver.Resolve(t7, AiTaskType.Test), t7["t"]));
Check("T7 Generate→gen", ReferenceEquals(AiModelResolver.Resolve(t7, AiTaskType.Generate), t7["gen"]));

// ── T8 同类型双激活取靠前（不变量兜底） ──
Console.WriteLine("===== T8 同类型双激活兜底 =====");
var t8 = D(("c1", M("c1", AiTaskType.Chat, active: true)), ("c2", M("c2", AiTaskType.Chat, active: true)));
Check("T8 历史双激活时取靠前的 c1",
    ReferenceEquals(AiModelResolver.Resolve(t8, AiTaskType.Chat), t8["c1"]));

// ── T9 NormalizeActiveModels ──
Console.WriteLine("===== T9 NormalizeActiveModels =====");
var t9 = D(
    ("c1", M("c1", AiTaskType.Chat, active: true)),
    ("c2", M("c2", AiTaskType.Chat, active: true)),
    ("g1", M("g1", AiTaskType.General, active: true)),
    ("g2", M("g2", AiTaskType.General, active: true)));
AiModelResolver.NormalizeActiveModels(t9);
Check("T9 归一后每类型仅一个激活且保留靠前",
    t9["c1"].IsActive && !t9["c2"].IsActive && t9["g1"].IsActive && !t9["g2"].IsActive &&
    t9.Count(kv => kv.Value.IsActive && kv.Value.TaskType == AiTaskType.Chat) == 1 &&
    t9.Count(kv => kv.Value.IsActive && kv.Value.TaskType == AiTaskType.General) == 1);

// ── T10 Activate 互斥 + 类型赋值 ──
Console.WriteLine("===== T10 Activate =====");
var t10 = D(
    ("c1", M("c1", AiTaskType.Chat, active: true)),
    ("c2", M("c2", AiTaskType.Chat)),
    ("g", M("g", AiTaskType.General, active: true)));
AiModelResolver.Activate(t10, "c2", AiTaskType.Chat);
Check("T10 激活 c2 后同类型 c1 关闭、其他类型 g 不受影响",
    t10["c2"].IsActive && !t10["c1"].IsActive && t10["g"].IsActive);
AiModelResolver.Activate(t10, "g", AiTaskType.Chat);
Check("T10b 把 General 模型激活为 Chat：类型改写 + Chat 域内互斥",
    t10["g"].TaskType == AiTaskType.Chat && t10["g"].IsActive && !t10["c2"].IsActive);

// ── T11 Activate 目标不存在 ──
Console.WriteLine("===== T11 Activate 防御 =====");
var t11 = D(("c1", M("c1", AiTaskType.Chat, active: true)));
AiModelResolver.Activate(t11, "ghost", AiTaskType.Chat);
Check("T11 目标不存在时仅执行同类型互斥、不抛异常",
    !t11["c1"].IsActive);

// ── T12 老配置迁移（反序列化默认值） ──
Console.WriteLine("===== T12 老配置迁移 =====");
// 模拟升级前的 config.json：aiModels 条目没有 taskType/isActive 字段
string legacyJson = """
{
  "embeddingModel": "embedding-3",
  "aiModels": {
    "glm": {
      "providerName": "OpenAI",
      "apiKey": "sk-legacy",
      "model": "GLM-5",
      "endpoint": "https://api.edgefn.net/v1"
    }
  },
  "lastModelName": "glm"
}
""";
var legacy = JsonConvert.DeserializeObject<ConfigModel>(legacyJson)!;
Check("T12 老配置反序列化后 TaskType 默认 General",
    legacy.AiModels["glm"].TaskType == AiTaskType.General);
Check("T12b 老配置反序列化后 IsActive 默认 false",
    !legacy.AiModels["glm"].IsActive);
bool allFallback = Enum.GetValues<AiTaskType>().All(t =>
    ReferenceEquals(AiModelResolver.Resolve(legacy.AiModels, t, legacy.LastModelName), legacy.AiModels["glm"]));
Check("T12c 老配置五个任务类型全部解析到同一模型（平滑升级，无需改配置）", allFallback);

// ── T13 真实形态 round-trip（taskType 字符串枚举 + isActive） ──
Console.WriteLine("===== T13 序列化 round-trip =====");
var t13 = D(
    ("chat-glm", M("chat-glm", AiTaskType.Chat, active: true)),
    ("test-ds", M("test-ds", AiTaskType.Test, active: true)),
    ("gen-qwen", M("gen-qwen", AiTaskType.Generate, active: true)),
    ("legacy", M("legacy", AiTaskType.General)));
var cfg13 = new ConfigModel { AiModels = t13, LastModelName = "legacy" };
var cfg13b = JsonConvert.DeserializeObject<ConfigModel>(JsonConvert.SerializeObject(cfg13))!;
Check("T13 round-trip 后激活状态保真",
    cfg13b.AiModels["chat-glm"].IsActive && cfg13b.AiModels["test-ds"].IsActive &&
    cfg13b.AiModels["gen-qwen"].IsActive && !cfg13b.AiModels["legacy"].IsActive);
Check("T13b round-trip 后按类型解析正确",
    ReferenceEquals(AiModelResolver.Resolve(cfg13b.AiModels, AiTaskType.Chat, cfg13b.LastModelName), cfg13b.AiModels["chat-glm"]) &&
    ReferenceEquals(AiModelResolver.Resolve(cfg13b.AiModels, AiTaskType.Test, cfg13b.LastModelName), cfg13b.AiModels["test-ds"]) &&
    ReferenceEquals(AiModelResolver.Resolve(cfg13b.AiModels, AiTaskType.Generate, cfg13b.LastModelName), cfg13b.AiModels["gen-qwen"]));
Check("T13c round-trip 后 OCR（未配置类型）回退 LastModelName=legacy",
    ReferenceEquals(AiModelResolver.Resolve(cfg13b.AiModels, AiTaskType.OCR, cfg13b.LastModelName), cfg13b.AiModels["legacy"]));

Console.WriteLine($"\n===== 结果: {pass} PASS / {fail} FAIL =====");
return fail == 0 ? 0 : 1;
