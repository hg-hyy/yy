// verify-case-sync：测试用例「单一真源」契约校验
//
// 2026-10-29 重写。旧版本校验的是"四路同步"（testCaseSteps ≡ 元数据 ≡ 步骤描述 ≡ 预期输出），
// 那套设计本身就是病根：同一个事实存两份（TestCaseSteps 与 RawData["元数据"]），
// 盘上可以互相矛盾（实录：74ae448a 的 testCaseSteps 为空数组而元数据含 11 步），
// 加载时再从文本"猜"回步骤（InitializeStepsFromData / InferTool），
// 猜不到的步骤没有工具名 —— 执行时只能交给 AI 自愈，既烧 token 又不可复现。
//
// 现在的契约（本 harness 校验的就是它）：
//   ① testCaseSteps 是唯一真源，落盘即数组，加载即还原，**不再从文本重建**；
//   ② 「步骤描述 / 预期输出」是 SyncStepsToTestCaseList 重算的只读派生列；
//   ③ RawData["元数据"] 必须绝迹（它一旦回来就又是一份可变真源）；
//   ④ 每一步都必须有 ToolName + 合法 JSON 对象 args（否则 ValidateStructure 判不可执行）。
using Core.Enums;
using Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// 控制台按 UTF-8 输出（否则中文全变问号，看不出是哪一步不合格）
try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* 重定向时忽略 */ }

/// <summary>toolArgs 是否为合法 JSON 对象（不抛异常，坏数据只算不合格）。</summary>
static bool IsJsonObject(string? args)
{
    if (string.IsNullOrWhiteSpace(args)) return true;
    try { return JToken.Parse(args) is JObject; } catch { return false; }
}

// 与 App.xaml.cs 的全局序列化配置保持一致（否则枚举/大小写/引用环行为与产品不一致）
JsonConvert.DefaultSettings = () => new JsonSerializerSettings
{
    Formatting = Formatting.Indented,
    ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
    ObjectCreationHandling = ObjectCreationHandling.Replace,
    ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
    DateFormatString = "yyyy-MM-dd HH:mm:ss",
    Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() }
};

// 只把真实存在的文件当作用例路径（忽略 dotnet run 转发来的 --nologo 之类的开关参数）
var files = args.Where(File.Exists).ToArray();
if (files.Length == 0)
{
    // 没有显式参数时，扫产品 Workspaces 下的用例库（取最近修改的 20 个）
    var binRoot = @"C:\Users\Administrator\Desktop\TestStudio\src\TestStudio\bin\Debug";
    if (Directory.Exists(binRoot))
    {
        files = Directory.GetFiles(binRoot, "*.json", SearchOption.AllDirectories)
            .Where(f => f.Replace('\\', '/').Contains("/TestCases/"))
            .OrderByDescending(File.GetLastWriteTime)
            .Take(20)
            .ToArray();
    }
}

if (files.Length == 0)
{
    Console.WriteLine("未找到用例文件：请显式传入路径，或先在产品里生成一次用例。");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  [PASS] {name}"); }
    else { fail++; Console.WriteLine($"  [FAIL] {name} {detail}"); }
}

Console.WriteLine($"共 {files.Length} 个用例文件");

foreach (var file in files)
{
    Console.WriteLine($"\n===== {Path.GetFileName(file)} =====");
    if (!File.Exists(file)) { Check("文件存在", false, file); continue; }

    var json = File.ReadAllText(file);
    JObject root;
    try { root = JObject.Parse(json); }
    catch (Exception ex) { Check("JSON 可解析", false, ex.Message); continue; }

    // ① 产品加载路径（同 StorageService.LoadItems：纯反序列化，不重建步骤）
    TestCase tc;
    try
    {
        tc = JsonConvert.DeserializeObject<TestCase>(json)!;
        Check("产品路径加载（反序列化即得步骤，无需重建）",
            tc.TestCaseItemList.Count > 0, $"items={tc.TestCaseItemList.Count}");
    }
    catch (Exception ex) { Check("产品路径加载", false, ex.Message); continue; }

    // ★ 2026-12-08：**两种键名都要认**。`StorageService.SaveJson` 用的是默认
    //   Newtonsoft 设置（PascalCase），而本 harness 自己设的 CamelCase 解析器只作用于
    //   反序列化，不影响 `JObject.Parse` 的原始键名。旧实现只查 `testCaseItemList`，
    //   于是**产品自己写的每个文件都会在这里判 FAIL**（实测：DEF-12 的 7 个用例全红）。
    var jItems = (root["testCaseItemList"] ?? root["TestCaseItemList"]) as JArray ?? new JArray();
    foreach (var item in tc.TestCaseItemList)
    {
        Console.WriteLine($"  -- {item.Id} {item.Name} --");
        var jItem = jItems.FirstOrDefault(x =>
            ((string?)x["id"] ?? (string?)x["Id"]) == item.Id);
        if (jItem == null) { Check("文件中存在该用例项", false, item.Id); continue; }

        var jSteps = (jItem["testCaseSteps"] ?? jItem["TestCaseSteps"]) as JArray ?? new JArray();

        // T1 加载后 TestCaseSteps 非空
        Check("T1 加载后 TestCaseSteps 非空",
            item.TestCaseSteps.Count > 0, $"count={item.TestCaseSteps.Count}");

        // T2 盘上与内存一致（唯一真源：反序列化不丢步、不多步）
        Check("T2 盘上 testCaseSteps 与内存一致",
            jSteps.Count == item.TestCaseSteps.Count, $"file={jSteps.Count} mem={item.TestCaseSteps.Count}");

        // T3 步号从 1 连续
        var nums = item.TestCaseSteps.Select(s => s.StepNumber).ToList();
        Check("T3 步号从 1 连续",
            nums.SequenceEqual(Enumerable.Range(1, nums.Count)), string.Join(",", nums));

        // T4 每步都有工具名 —— 「一次跑通」的核心前提
        var noTool = item.TestCaseSteps.Where(s => string.IsNullOrWhiteSpace(s.ToolName)).ToList();
        Check("T4 全部步骤都有 ToolName（无待猜步骤）",
            noTool.Count == 0,
            string.Join(" | ", noTool.Select(s => $"{s.StepNumber}.{s.StepAction}")));

        // T5 toolArgs 全部可解析为 JSON 对象（坏 JSON 只算不合格，不能让体检工具自己崩）
        var badArgs = item.TestCaseSteps.Where(s => !IsJsonObject(s.ToolArgs)).ToList();
        Check("T5 toolArgs 均为 JSON 对象",
            badArgs.Count == 0,
            string.Join(" | ", badArgs.Select(s => $"{s.StepNumber}.{s.ToolArgs}")));

        // T6 派生列处于「保存后规范态」：步骤描述/预期输出 == Sync 重算结果
        var descBefore = item.RawData.TryGetValue("步骤描述", out var d0) ? d0?.ToString() : null;
        var expectBefore = item.RawData.TryGetValue("预期输出", out var e0) ? e0?.ToString() : null;
        tc.SyncStepsToTestCaseList();
        Check("T6a 步骤描述与重算结果逐字一致",
            (item.RawData.TryGetValue("步骤描述", out var d1) ? d1?.ToString() : null) == descBefore);
        Check("T6b 预期输出与重算结果逐字一致",
            (item.RawData.TryGetValue("预期输出", out var e1) ? e1?.ToString() : null) == expectBefore);

        // T7 单一真源护栏：RawData 里不得再有「元数据」副本
        Check("T7 RawData 无「元数据」副本（单一真源）",
            !item.RawData.ContainsKey("元数据"));

        // T8 回归防护：不得用 click_by_text 点 placeholder 文本
        //    （2026-10-16 实录：click_by_text{"text":"请输入登录名"} 三策略全败→AI 自愈）
        Check("T8 无 click_by_text 点 placeholder 文本",
            item.TestCaseSteps.All(s =>
                s.ToolName != "click_by_text" ||
                (!(s.ToolArgs ?? "").Contains("请输入") && !(s.ToolArgs ?? "").Contains("请选择"))));
    }
}

Console.WriteLine($"\n===== 生成链净化契约（Core 单一真源） =====");
{
    // T11 登录块剥离：合成「登录块 + 业务步」用例
    var item = new TestCaseItem { Id = "SYN_LOGIN", Name = "合成：登录块+业务" };
    void Add(TestCaseItem it, int n, string action, string tool, string args) =>
        it.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = n, StepAction = action, ToolName = tool, ToolArgs = args,
            Status = TestStepStatus.NotRun, ExecutionMode = StepExecutionMode.Auto,
            AllowAiFallback = false, Source = StepSource.Codegen, MaxRetries = 3, TimeoutMs = 10000
        });
    Add(item, 1, "导航到登录页面", "navigate", "{\"url\": \"https://192.168.18.149/login\"}");
    Add(item, 2, "等待登录页面加载完成", "wait_for_load_state", "{\"state\": \"networkidle\"}");
    Add(item, 3, "点击「请输入登录名」", "click_by_text", "{\"text\": \"请输入登录名\"}");
    Add(item, 4, "在登录名输入框输入 administrator", "type",
        "{\"selector\": \"placeholder:请输入登录名\", \"text\": \"administrator\"}");
    Add(item, 5, "在密码输入框输入密码", "type",
        "{\"selector\": \"placeholder:请输入密码\", \"text\": \"ra@210619dp\"}");
    Add(item, 6, "在密码输入框输入密码", "type",
        "{\"selector\": \"placeholder:请输入密码\", \"text\": \"ra@210619dp1\"}");
    Add(item, 7, "点击「登录」按钮", "click_by_text", "{\"text\": \"登录\"}");
    Add(item, 8, "点击左侧菜单「采集配置」", "click_by_text", "{\"text\": \"采集配置\"}");
    Add(item, 9, "点击「查询」按钮", "click_by_text", "{\"text\": \"查询\"}");

    int end = TestCase.CalcLoginBlockEnd(item);
    Check("T11a CalcLoginBlockEnd=7（登录块到点击登录为止，块内等待不打断）", end == 7, $"end={end}");
    int stripped = TestCase.StripLoginBlock(item);
    Check("T11b StripLoginBlock 删 7 步", stripped == 7, $"stripped={stripped}");
    Check("T11c 剥离后仅剩业务步且编号 1..N",
        item.TestCaseSteps.Count == 2 &&
        item.TestCaseSteps[0].StepAction.Contains("采集配置") &&
        item.TestCaseSteps[1].StepAction.Contains("查询") &&
        item.TestCaseSteps.Select(s => s.StepNumber).SequenceEqual(new[] { 1, 2 }));

    // T12 步骤噪声清洗：placeholder 点击步 + 同 selector 连续 type 连录
    var noisy = new TestCaseItem { Id = "SYN_NOISE", Name = "合成：业务步+噪声" };
    Add(noisy, 1, "点击左侧菜单「采集配置」", "click_by_text", "{\"text\": \"采集配置\"}");
    Add(noisy, 2, "点击「请输入标签点」", "click_by_text", "{\"text\": \"请输入标签点\"}");
    Add(noisy, 3, "在标签点输入框输入 C.D.TAG1", "type",
        "{\"selector\": \"placeholder:请输入标签点\", \"text\": \"C.D.TAG1\"}");
    Add(noisy, 4, "在密码输入框输入密码", "type",
        "{\"selector\": \"placeholder:请输入密码\", \"text\": \"ra@210619dp\"}");
    Add(noisy, 5, "在密码输入框输入密码", "type",
        "{\"selector\": \"placeholder:请输入密码\", \"text\": \"ra@210619dp1\"}");
    Add(noisy, 6, "点击「查询」按钮", "click_by_text", "{\"text\": \"查询\"}");
    Check("T12a 业务用例 CalcLoginBlockEnd=0（不以登录块开头）",
        TestCase.CalcLoginBlockEnd(noisy) == 0);
    int cleaned = TestCase.CleanCodegenSteps(noisy);
    Check("T12b CleanCodegenSteps 删 2 步（placeholder 点击 + 密码连录）", cleaned == 2, $"cleaned={cleaned}");
    Check("T12c 清洗后 4 步、编号连续、密码保留最后一次",
        noisy.TestCaseSteps.Count == 4 &&
        noisy.TestCaseSteps.Select(s => s.StepNumber).SequenceEqual(new[] { 1, 2, 3, 4 }) &&
        noisy.TestCaseSteps[2].ToolArgs!.Contains("ra@210619dp1") &&
        // placeholder: 选择器合法包含「请输入」；噪声判定只针对 click_by_text 的 text
        noisy.TestCaseSteps.All(s =>
            s.ToolName != "click_by_text" ||
            (!(s.ToolArgs ?? "").Contains("请输入") && !(s.ToolArgs ?? "").Contains("请选择"))));

    // T13 防误判：业务词里的"登录"不是登录动作
    var biz = new TestCaseItem { Id = "SYN_BIZ", Name = "合成：登录管理菜单" };
    Add(biz, 1, "点击左侧菜单「登录管理」", "click_by_text", "{\"text\": \"登录管理\"}");
    Add(biz, 2, "验证登录日志已记录", "assert", "{\"selector\": \"body\", \"type\": \"text\", \"expected\": \"login\"}");
    Add(biz, 3, "点击「查询」按钮", "click_by_text", "{\"text\": \"查询\"}");
    Check("T13a 「点击登录管理菜单」不是登录提交步", !TestCase.IsLoginSubmitStep(biz.TestCaseSteps[0]));
    Check("T13b 「验证登录日志」不是登录验证步（业务词日志）", !TestCase.IsLoginVerifyStep(biz.TestCaseSteps[1]));
    Check("T13c 业务用例登录块=0、剥离=0",
        TestCase.CalcLoginBlockEnd(biz) == 0 && TestCase.StripLoginBlock(biz) == 0);
    var realLogin = new TestCaseStep { StepAction = "检查登录是否成功", ToolName = "assert" };
    Check("T13d 「检查登录是否成功」是登录验证步", TestCase.IsLoginVerifyStep(realLogin));

    // T14 结构闸门自身：无工具的步骤必须被判不可执行
    var bad = new TestCase { Name = "合成：坏用例" };
    var badItem = new TestCaseItem { Id = "SYN_BAD", Name = "合成：无工具步骤" };
    Add(badItem, 1, "点击左侧菜单「采集配置」", "", "");
    bad.TestCaseItemList.Add(badItem);
    var issues = bad.ValidateStructure();
    Check("T14 ValidateStructure 拦住无工具步骤",
        issues.Count > 0 && issues.Any(x => x.Contains("缺少工具指令")), string.Join(" | ", issues));

    // T15 结构闸门自身：合规用例必须放行
    var good = new TestCase { Name = "合成：好用例" };
    var goodItem = new TestCaseItem { Id = "SYN_GOOD", Name = "合成：合规" };
    Add(goodItem, 1, "点击左侧菜单「采集配置」", "click_by_text", "{\"text\": \"采集配置\"}");
    Add(goodItem, 2, "断言分页可见", "assert",
        "{\"selector\": \".el-pagination\", \"type\": \"visible\", \"expected\": \"true\"}");
    good.TestCaseItemList.Add(goodItem);
    Check("T15 ValidateStructure 放行合规用例", good.ValidateStructure().Count == 0);
}

Console.WriteLine($"\n===== 结果: {pass} 通过, {fail} 失败 =====");
return fail == 0 ? 0 : 1;
