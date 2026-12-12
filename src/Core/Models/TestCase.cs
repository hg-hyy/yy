using Core.Enums;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;

namespace Core.Models;

public class TestCase : TestBase
{
    // Id / Name / Description / FilePath / Origin / CreateBy / ImportOrCreatedDate /
    // LastModifiedDate / ProductName / Version 均来自 TestBase（旧字段的默认值保持等价）。
    public TestCase() : base(generateId: true) { }

    public TestType Type { get; set; } = TestType.Functional;

    public string TestCaseTemplateId { get; set; }
    public List<TestCaseItem> TestCaseItemList { get; set; } = new();
    public bool IsSelected { get; set; }
    public bool IsReview { get; set; } = true;

    public string TestPlanId { get; set; } = string.Empty;

    public string SourceTestCaseId { get; set; } = string.Empty; // 执行结果 → 原始用例 Id（2026-11-10 给默认值，避免老数据 null 导致树挂不上）

    /// <summary>
    /// 关联需求 ID（2026-12-08，QA-ICM 追溯）：如 <c>["REQ-014","REQ-015"]</c>。
    ///
    /// <para><b>为什么放在用例本体上</b>：追溯必须由**用例事实源**自己回答"我覆盖了哪条需求"。
    /// 另建一张卡片（如 <c>records/cases/TC-102.md</c>）会产生第二套用例表示 ——
    /// 本项目刚把 <c>RawData["元数据"]</c> 那份第二真源清掉，不能再造一个。</para>
    ///
    /// <para>老文件没有这个字段 ⇒ 反序列化后为 null（全局是 <c>ObjectCreationHandling.Replace</c>），
    /// 所以 <see cref="Normalize"/> 里必须补成空集合，否则遍历处会 NRE。</para>
    /// </summary>
    public List<string> RequirementIds { get; set; } = new();

    // 把步骤列表同步回 TestCaseItem 的 RawData（★ 单向：TestCaseSteps → 文本派生列）
    //
    // 2026-10-29 单一真源改造：
    //   `TestCaseSteps` 是**唯一真源**；「步骤描述 / 预期输出」是保存时重算的**只读派生视图**
    //   （给报告、Excel、DataGrid 显示用，不参与加载）。
    //   历史遗留的 `RawData["元数据"]` 是同一事实的第二份副本，已彻底废弃 ——
    //   它造成过：盘上两份互相矛盾（实测 1 个用例集 11/11 条 steps 为空而元数据 71 步）、
    //   工具参数在"文本→步骤"重解析时靠启发式猜而丢失（10.5% 步骤无工具名 → 必然走 AI）。
    //   这里主动 Remove，保证老文件被保存一次后元数据键自然消失。
    /// <summary>
    /// ★ 2026-10-29：空值归一 —— 把盘上可能出现的 null 集合补成空集合。
    ///
    /// 为什么会出现 null：全局序列化配置是 `ObjectCreationHandling.Replace`
    /// （App.xaml.cs），JSON 里写 `"testCaseItemList": null` 会**真的覆盖**掉
    /// 属性初始化器给的 `new()`，于是「本该不为空」的集合加载后就是 null。
    /// 之后任何一次保存/刷新/汇总都会在 UI 线程上 NRE —— 而没有 `e.Handled`
    /// 的全局异常处理会直接带走整个进程（用户侧看到的就是"点一下页面程序没了"）。
    ///
    /// 因此所有对外遍历入口（保存派生列 / 汇总结果 / 结构校验）必须先过这里。
    /// </summary>
    public void Normalize()
    {
        if (TestCaseItemList == null) TestCaseItemList = new List<TestCaseItem>();

        // ★ 2026-12-08：老用例文件没有 requirementIds 字段 ⇒ 加载后是 null。
        //   覆盖门禁会遍历它，不归一就是 NRE（与 testCaseItemList 同一个坑）。
        if (RequirementIds == null) RequirementIds = new List<string>();

        for (int i = 0; i < TestCaseItemList.Count; i++)
        {
            var item = TestCaseItemList[i];
            if (item == null)
            {
                TestCaseItemList.RemoveAt(i--);
                continue;
            }
            if (item.TestCaseSteps == null) item.TestCaseSteps = new ObservableCollection<TestCaseStep>();
            if (item.RawData == null) item.RawData = new Dictionary<string, object>();

            // ★ 2026-10-30：旧键清理由「归一」承担，而不是只在保存时清。
            //   为什么必须提前到加载后：盘上的旧文件、以及**旧版导出的 Excel**，
            //   都还带着「元数据」这一列；加载路径（StorageService.LoadItems<T> 是泛型
            //   反序列化，不经过本类）不清理的话，`OnSelectedTestCase` 会把
            //   `RawData.Keys` 直接当列名 → DataGrid 冒出「元数据」列，而该列是
            //   TwoWay 绑定，用户一点就把它写回 RawData —— 第二真源原地复活。
            //   幂等：键不存在时 Remove 返回 false，无副作用。
            item.RawData.Remove("元数据");
        }
    }

    /// <summary>
    /// 丢弃「行字典」里的旧版列（当前只有「元数据」）。返回真正被丢弃的行数。
    ///
    /// 为什么单独抽出来：这条清理有三个入口 —— 旧 JSON 文件（走 <see cref="Normalize"/>）、
    /// 旧版导出的 Excel（走 <c>DocumentService.ImportTestCaseExcel</c>）、以及将来任何
    /// 把外部表格塞进 RawData 的地方。逻辑只有一行，但**漏一个入口就是第二真源复活**，
    /// 所以收成一个可被测试直接钉住的函数，而不是散落在各处的 `Remove`。
    /// </summary>
    public static int StripLegacyColumns(IEnumerable<Dictionary<string, object>> rows)
    {
        if (rows == null) return 0;
        int n = 0;
        foreach (var row in rows)
            if (row != null && row.Remove("元数据")) n++;
        return n;
    }

    public void SyncStepsToTestCaseList()
    {
        // ★ 2026-10-29/30：`testCaseItemList: null`（以及 item 内的 steps/rawData 为 null）
        //   是能落到盘上的（ObjectCreationHandling.Replace），不归一就是 UI 线程 NRE。
        Normalize();

        foreach (var item in TestCaseItemList)
        {
            var steps = item.TestCaseSteps.OrderBy(s => s.StepNumber).ToList();

            // 旧格式残留：一律清掉，避免又变成"第二真源"
            item.RawData.Remove("元数据");
            item.RawData.Remove("不可执行原因");

            if (steps.Count == 0)
            {
                item.RawData["步骤描述"] = "";
                item.RawData["预期输出"] = "";
                continue;
            }

            // 步骤描述：带工具标记的可读文本（报告/Excel 看这一列）
            item.RawData["步骤描述"] = string.Join("\r\n", steps.Select(s =>
                string.IsNullOrEmpty(s.ToolName)
                    ? $"{s.StepNumber}. {s.StepAction}"
                    : $"{s.StepNumber}. [{s.ToolName}|tool={s.ToolName} args={s.ToolArgs}] {s.StepAction}"));

            item.RawData["预期输出"] = string.Join("\r\n", steps.Select(s =>
                $"{s.StepNumber}. {(s.HasExpectedResult ? s.ExpectedResult : "（未声明预期，仅校验操作成功）")}"));
        }
    }

    /// <summary>旧录制链给每一步硬写的假预期，读的时候按「未声明」处理。</summary>
    public const string PlaceholderExpectedResult = "步骤执行成功";

    /// <summary>该步骤是否真的声明了可判定的预期（空 / 占位文案都算未声明）。</summary>
    public static bool HasMeaningfulExpectation(string? expected)
    {
        var e = (expected ?? "").Trim();
        if (e.Length == 0) return false;
        return !string.Equals(e, PlaceholderExpectedResult, StringComparison.Ordinal);
    }

    /// <summary>
    /// 用例结构校验（生成落库前 + 执行前共用）——「一次跑通」的闸门。
    ///
    /// 判据（任一不满足即不可执行）：
    /// ① 有用例项、每项有步骤；
    /// ② 每步都有 ToolName（无工具的步骤只能靠 AI 猜，token 与实际效果都不可控）；
    /// ③ ToolArgs 是合法 JSON 对象（空步骤允许 "{}"）；
    /// ④ 步骤里没有残留的 {{占位符}}（参数未展开 ⇒ 一定失败）。
    ///
    /// 返回空列表 = 可执行；否则返回逐条可读原因（直接进日志/UI，不需要再猜）。
    /// </summary>
    public List<string> ValidateStructure()
    {
        var issues = new List<string>();
        Normalize();
        if (TestCaseItemList.Count == 0)
        {
            issues.Add("用例集为空（没有任何用例项）");
            return issues;
        }

        foreach (var item in TestCaseItemList)
        {
            string who = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Id : item.DisplayName;

            if (item.TestCaseSteps == null || item.TestCaseSteps.Count == 0)
            {
                issues.Add($"{who}：没有结构化步骤（旧格式或生成失败），需重新生成");
                continue;
            }

            bool hasLegacyText = item.RawData.TryGetValue("步骤描述", out var desc)
                                 && !string.IsNullOrWhiteSpace(desc?.ToString());
            if (hasLegacyText && item.TestCaseSteps.All(s => string.IsNullOrWhiteSpace(s.ToolName)))
            {
                issues.Add($"{who}：{item.TestCaseSteps.Count} 个步骤全部没有工具指令，"
                           + "只有文本描述（旧格式），需重新生成");
                continue;
            }

            foreach (var step in item.TestCaseSteps)
            {
                if (string.IsNullOrWhiteSpace(step.ToolName))
                {
                    issues.Add($"{who} 步骤 {step.StepNumber}：缺少工具指令（ToolName 为空），"
                               + $"动作「{Trim(step.StepAction, 40)}」无法确定性执行");
                    continue;
                }

                if (!IsJsonObject(step.ToolArgs))
                {
                    issues.Add($"{who} 步骤 {step.StepNumber}：工具参数不是合法 JSON 对象"
                               + $"（{Trim(step.ToolArgs, 60)}）");
                }

                var left = TestCaseItem.LeftoverPlaceholders(step.StepAction, step.ToolArgs, step.ExpectedResult);
                if (left.Count > 0)
                {
                    issues.Add($"{who} 步骤 {step.StepNumber}：存在未替换的参数占位符 "
                               + $"{string.Join(",", left.Select(x => "{{" + x + "}}"))}");
                }
            }
        }

        return issues;
    }

    private static bool IsJsonObject(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return true;      // 空 = 用默认 {}
        string t = args.Trim();
        if (!t.StartsWith("{")) return false;
        try { JObject.Parse(t); return true; } catch { return false; }
    }

    private static string Trim(string? s, int n)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= n ? s : s[..n] + "…";
    }


    // ═══════════════════════════════════════════════════════════════════
    // 【已移除】2026-10-29 单一真源改造
    //
    // 原 InitializeStepsFromData / RefreshStepsFromRawData / CoerceSteps /
    // LoadStepsFromItem / ParseStepsFromText 全部删除。
    //
    // 为什么删：它们构成"文本 → 步骤"的降级通道 —— 先用元数据重建、再用文本正则猜工具，
    // 结果是同一个用例有两个可变真源（TestCaseSteps 与 RawData["元数据"]），
    // 且文本里认不出工具时静默产出 ToolName 为空的步骤（实测占产品用例库 10.5%），
    // 这些步骤执行时只能交给 AI 猜，既烧 token 又不可复现。
    //
    // 现在的契约：
    //   · TestCaseSteps 是**唯一真源**，落盘即 testCaseSteps 数组；
    //   · 「步骤描述 / 预期输出」是 SyncStepsToTestCaseList 重算的只读派生列；
    //   · 旧格式用例（只有文本、没有结构化步骤）不再被"猜"出来，
    //     由 ValidateStructure() 明确列为不可执行，要求重新生成。
    // ═══════════════════════════════════════════════════════════════════


    // ═══════════════════════════════════════════════════════════════════
    // 登录块判定与步骤净化（单一真源：执行链跳过 + 生成链剥离共用，2026-10-16）
    // 背景：登录收归框架（用例执行前 EnsureLoginAsync 统一登录），用例不背登录步骤。
    //   判定过宽会把「点击登录管理菜单」这类业务步骤误判为登录步（静默跳过/剥离），
    //   过窄则漏掉登录步（退化成"框架已登录又导航到登录页重新登录"）——按四类精确匹配。
    // ═══════════════════════════════════════════════════════════════════

    /// 业务词命中（菜单/模块/管理/记录/日志等）——含这些词的"登录"是业务对象，不是登录动作。</summary>
    private static bool ContainsBizWord(string a) =>
        a.Contains("菜单") || a.Contains("模块") || a.Contains("管理") || a.Contains("记录") ||
        a.Contains("日志") || a.Contains("历史") || a.Contains("报表") || a.Contains("列表") ||
        a.Contains("详情") || a.Contains("配置项");

    private static bool IsNavigationAction(string? action) =>
        action != null && (action.Contains("导航") || action.Contains("打开") || action.Contains("访问"));

    /// 账号/密码输入步（输入类动作+账号关键词，或 type/fill 参数就是登录框）。</summary>
    public static bool IsLoginCredentialStep(TestCaseStep step)
    {
        string a = step.StepAction ?? "";
        bool inputAction = a.Contains("输入") || a.Contains("填写") || a.Contains("type") || a.Contains("fill");
        if (inputAction && (a.Contains("用户名") || a.Contains("账号") || a.Contains("登录名") ||
                            a.Contains("密码") || a.Contains("password")))
            return true;
        if (step.ToolName is "type" or "fill")
        {
            string args = (step.ToolArgs ?? "").ToLower();
            // ★ 2026-10-30：录制产物里用户名/密码步骤的**动作文案**通常只是
            //   「在输入框输入「xxx」」，一个字都不提"用户名"；真正的线索在 selector
            //   （`placeholder:请输入用户名` / `placeholder:请输入密码`）。
            //   旧判据只认"登录名/username/密码/password" ⇒ 「请输入用户名」漏判。
            //   注意**不能**放宽到 `placeholder:请输入`——业务表单里满是
            //   「请输入标签点」「请输入名称」，那样会把业务步骤整片误判成登录块。
            if (args.Contains("登录名") || args.Contains("username") ||
                args.Contains("用户名") || args.Contains("用户帐号") || args.Contains("用户账号") ||
                args.Contains("账号") || args.Contains("帐号") || args.Contains("手机号") ||
                args.Contains("密码") || args.Contains("password"))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 强登录锚点：出现它就确定「这一段是登录流程」，可把前面整段一起收进登录块。
    ///
    /// 为什么需要锚点而不是逐步连续命中：真实的登录动作链是
    ///   点击眼睛图标(`click form i`) → 输入密码 → 再点眼睛 → 点击「登录」，
    /// 中间那些点击**没有任何登录语义**，只要用"逐步连续命中"判，首步就 break，
    /// 整块判不出来 ⇒ 框架已经登录过，用例又把登录跑了一遍（用户实测的"登录浪费很多时间"）。
    /// 锚点只需落在链条末端（点击「登录」），前面无业务动作即整段成立。
    /// </summary>
    public static bool IsStrongLoginSignal(TestCaseStep step)
    {
        // ① 点击「登录」按钮（业务词已被 IsLoginSubmitStep 排除）
        if (IsLoginSubmitStep(step)) return true;
        // ② 显式导航到登录页
        if (IsLoginNavigateStep(step)) return true;
        // ③ 往密码框输入（selector/placeholder/args 里出现"密码"）
        if (step.ToolName is "type" or "fill" or "press")
        {
            string args = (step.ToolArgs ?? "").ToLowerInvariant();
            if (args.Contains("密码") || args.Contains("password")) return true;
        }
        // ④ 等待/断言登录成功
        if (IsLoginVerifyStep(step)) return true;
        return false;
    }

    /// <summary>
    /// 像"业务动作"的步骤：登录流程里不该出现。
    ///
    /// 用于拦住锚点法的误判——业务用例前几步若恰好点到含"登录"字样的按钮
    /// （如「点击登录日志」），只要锚点之前已经出现按文本点击菜单/功能按钮，
    /// 就认定这不是登录块。
    /// </summary>
    public static bool IsBusinessLikeStep(TestCaseStep step)
    {
        string a = step.StepAction ?? "";
        if (ContainsBizWord(a)) return true;

        // 按文本点击 = 在点"看得见的东西"（菜单项/功能按钮）：
        // 登录阶段只点图标（selector 定位）和输入框，不会按文本点。
        // 例外：录制器对"以 placeholder 当标签"的表单会把聚焦动作录成
        // `click_by_text {"text":"请输入登录名"}`，这类不是业务动作。
        if (step.ToolName is "click_by_text" or "js_click_by_text")
        {
            string text = step.ToolArgs ?? "";
            if (text.Contains("请输入") || text.Contains("请选择") || text.Contains("请填写"))
                return false;
            return true;
        }

        // 导航到非登录页
        if (step.ToolName is "navigate" or "goto")
        {
            string t = (step.ToolArgs ?? "") + " " + a;
            if (!t.Contains("/login", StringComparison.OrdinalIgnoreCase)) return true;
        }

        // 下拉/勾选/文件上传这类交互，登录页不会有
        if (step.ToolName is "select_option" or "select" or "check" or "upload_file"
            or "drag" or "hover" or "scroll") return true;

        return false;
    }

    /// 点击登录按钮（提交动作）；「点击登录管理菜单」类业务词不误判。</summary>
    public static bool IsLoginSubmitStep(TestCaseStep step)
    {
        string a = (step.StepAction ?? "").ToLower();
        bool clickAction = a.Contains("点击") || a.Contains("click");
        if (clickAction && !ContainsBizWord(a) && a.Contains("登录")) return true;
        if (step.ToolName is "click_by_text" or "click" or "js_click" or "force_click")
        {
            string args = step.ToolArgs ?? "";
            if (Regex.IsMatch(args, @"""text""\s*:\s*""登录""")) return true;
        }
        return false;
    }

    /// 导航到登录页。</summary>
    public static bool IsLoginNavigateStep(TestCaseStep step)
    {
        if (step.ToolName != "navigate" && !IsNavigationAction(step.StepAction)) return false;
        string target = (step.StepAction ?? "") + " " + (step.ToolArgs ?? "");
        return target.Contains("/login", StringComparison.OrdinalIgnoreCase);
    }

    /// 等待/验证登录成功（断言类同理）。</summary>
    public static bool IsLoginVerifyStep(TestCaseStep step)
    {
        string a = (step.StepAction ?? "").ToLower();
        bool waitOrVerify = a.Contains("等待") || a.Contains("wait") || a.Contains("验证") ||
                            a.Contains("断言") || a.Contains("检查") || a.Contains("确认") ||
                            a.Contains("assert") || a.Contains("check");
        if (waitOrVerify && a.Contains("登录") && !ContainsBizWord(a)) return true;
        if (step.ToolName is "assert" or "wait_for_selector" or "wait_for_load_state")
        {
            string args = (step.ToolArgs ?? "").ToLower();
            if (args.Contains("登录成功") || args.Contains("login success") || args.Contains("loginsuccess") ||
                args.Contains("登录提示") || args.Contains("登录完成"))
                return true;
        }
        return false;
    }

    /// 登录块步骤 = 上述四类之一。</summary>
    public static bool IsLoginBlockStep(TestCaseStep step) =>
        IsLoginCredentialStep(step) || IsLoginSubmitStep(step) ||
        IsLoginNavigateStep(step) || IsLoginVerifyStep(step);

    /// 登录块内允许夹带的通用等待（不延长块，仅不打断）。</summary>
    public static bool IsLoginBlockWaitStep(TestCaseStep step) =>
        step.ToolName is "wait_for_load_state" or "wait_for_timeout" or "wait_for_selector";

    /// <summary>
    /// 计算用例开头的「登录块」结束步号。返回 0 表示用例不以登录块开头。
    ///
    /// ★ 2026-10-30 改为**锚点法**（旧实现是"逐步连续命中，遇首个非登录步即止"，实测失效）：
    ///   1. 在用例前 <paramref name="probeLimit"/> 步内找**最后一个**强登录锚点
    ///      （点「登录」/ 导航 login / 输入密码 / 断言登录成功）；
    ///   2. 锚点之前若出现业务动作（按文本点菜单、导航到非登录页、下拉/上传…）⇒ 判定不是登录块；
    ///   3. 锚点之后紧跟的等待/验证步骤并入。
    ///
    /// 取"最后一个"而不是"第一个"：一次登录会连着输密码、点眼睛图标、点「登录」，
    /// 只取第一个会把后半段留在用例里（点「登录」那步最典型）。
    ///
    /// 实测样本（修复前返回 0，修复后返回 4）：
    ///   1 click  form i            ← 点密码框的眼睛图标，无登录语义
    ///   2 type   placeholder:请输入密码
    ///   3 click  form i
    ///   4 click_by_text 登录        ← 锚点
    ///   5 click_by_text 数据查询    ← 业务从这里开始
    /// </summary>
    public static int CalcLoginBlockEnd(TestCaseItem item, int probeLimit = 8)
    {
        if (item?.TestCaseSteps == null) return 0;
        var steps = item.TestCaseSteps.OrderBy(x => x.StepNumber).ToList();
        if (steps.Count == 0) return 0;

        int anchor = -1;
        int limit = Math.Min(steps.Count, Math.Max(1, probeLimit));
        for (int i = 0; i < limit; i++)
        {
            if (IsStrongLoginSignal(steps[i])) anchor = i;
        }
        if (anchor < 0) return 0;

        // 锚点之前混进了业务动作 ⇒ 这不是登录块（挡住"点击登录日志"这类业务用例）
        // 注意跳过登录动作本身：「点击登录」是 click_by_text，会被 IsBusinessLikeStep 当成业务
        for (int i = 0; i < anchor; i++)
        {
            if (IsStrongLoginSignal(steps[i])) continue;
            if (IsBusinessLikeStep(steps[i])) return 0;
        }

        // 锚点之后紧跟的等待 / 登录验证并入登录块
        int end = anchor;
        while (end + 1 < steps.Count &&
               (IsLoginBlockWaitStep(steps[end + 1]) || IsLoginVerifyStep(steps[end + 1])))
            end++;

        return steps[end].StepNumber;
    }

    /// <summary>
    /// 剥离用例开头的登录块（登录由框架负责，用例不背登录步骤）。
    /// 返回删除的步数；删除后重新编号。
    /// </summary>
    public static int StripLoginBlock(TestCaseItem item)
    {
        int end = CalcLoginBlockEnd(item);
        if (end <= 0) return 0;

        var doomed = item.TestCaseSteps.Where(s => s.StepNumber <= end).ToList();
        foreach (var s in doomed)
            item.TestCaseSteps.Remove(s);
        RenumberSteps(item.TestCaseSteps);
        return doomed.Count;
    }

    /// <summary>
    /// 清洗录制/生成步骤中的已知噪声（返回删除的步数）：
    /// ① click_by_text 点 placeholder 文本（「请输入…」「请选择…」不是可见文本，
    ///    点击三策略必败→AI 自愈；输入框聚焦由 type 自带，点击步直接删）；
    /// ② 同一 selector 连续多次 type（录制期按键修正残留，如密码 radp→ra@…→ra@…1，
    ///    fill 语义为整体替换，仅保留最后一次）；
    /// ③ 重新编号。
    /// </summary>
    public static int CleanCodegenSteps(TestCaseItem item)
    {
        int removed = 0;
        var steps = item.TestCaseSteps;

        // ① placeholder 点击步
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            var s = steps[i];
            if (s.ToolName == "click_by_text")
            {
                string args = s.ToolArgs ?? "";
                if (args.Contains("请输入") || args.Contains("请选择"))
                {
                    steps.RemoveAt(i);
                    removed++;
                }
            }
        }

        // ② 连续同 selector 的 type/fill 只保留最后一次
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            var s = steps[i];
            if (s.ToolName is not ("type" or "fill")) continue;
            string? sel = ExtractSelectorFromArgs(s.ToolArgs);
            if (string.IsNullOrEmpty(sel)) continue;
            while (i - 1 >= 0)
            {
                var p = steps[i - 1];
                if (p.ToolName is not ("type" or "fill")) break;
                if (!string.Equals(ExtractSelectorFromArgs(p.ToolArgs), sel, StringComparison.OrdinalIgnoreCase))
                    break;
                steps.RemoveAt(i - 1);
                removed++;
                i--;
            }
        }

        RenumberSteps(steps);
        return removed;
    }

    private static void RenumberSteps(IList<TestCaseStep> steps)
    {
        for (int i = 0; i < steps.Count; i++)
            steps[i].StepNumber = i + 1;
    }

    private static string? ExtractSelectorFromArgs(string? toolArgs)
    {
        if (string.IsNullOrWhiteSpace(toolArgs)) return null;
        try { return JObject.Parse(toolArgs)["selector"]?.ToString(); }
        catch { return null; }
    }

    public void SummaryResultsToItems()
    {
        Normalize();
        foreach (var item in TestCaseItemList)
        {

            if (item.TestCaseSteps == null || !item.TestCaseSteps.Any()) continue;

            if (item.Status == TestCaseStatus.Failed)
            {
                // 找到第一个失败的步骤
                var failedStep = item.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Blocked);
                if (failedStep != null)
                {
                    item.ActualResult = failedStep != null
                                    ? $"第{failedStep.StepNumber}步失败: {failedStep.ActualResult}"
                                    : "用例执行失败";
                    item.ErrorMessage = failedStep.ActualResult;
                }
            }
            else if (item.Status == TestCaseStatus.Passed)
            {
                item.ActualResult = "所有步骤执行通过。";
            }
            else if (item.Status == TestCaseStatus.Skipped)
            {
                // ★ 含跳过的用例：既不是「通过」也不是「失败」，必须写明哪几步没验（假绿防线）
                var skippedSteps = item.TestCaseSteps.Where(s => s.Status == TestStepStatus.Skipped).ToList();
                if (skippedSteps.Count > 0)
                {
                    item.ActualResult = $"未完全验证：步骤 {string.Join("、", skippedSteps.Select(s => s.StepNumber))} 被跳过"
                                      + $"（共 {item.TestCaseSteps.Count} 步，跳过 {skippedSteps.Count} 步）";
                    item.ErrorMessage = skippedSteps[0].ActualResult;
                }
                else
                {
                    item.ActualResult = "未完全验证（含跳过步骤）。";
                }
            }

            // 别忘了同步回 RawData，因为 SaveTaseCaseExecution 可能会读 RawData
            item.RawData["实际结果"] = item.ActualResult;
        }
    }
}

// TestCaseItem 补充 TryGetValue / 索引器（模拟字典行为）
public class TestCaseItem : BindableBase
{
    private string _id;
    public string Id
    {
        get => _id;
        set
        {
            SetProperty(ref _id, value);
            RaisePropertyChanged(nameof(DisplayName));
        }
    }

    private string _name;
    public string Name
    {
        get => _name;
        set
        {
            SetProperty(ref _name, value);
            RaisePropertyChanged(nameof(DisplayName));
        }
    }

    public string DisplayName =>
        string.IsNullOrEmpty(Id) ? Name : $"[{Id}] {Name}";

    public ObservableCollection<TestCaseStep> TestCaseSteps { get; set; } = new();

    // RawData 包含原始列数据（序号、用例编号、用例名称、用例级别、功能模块、正常/异常、预置条件、步骤描述、预期输出）9列
    private Dictionary<string, object> _rawData = new();
    public Dictionary<string, object> RawData
    {
        get => _rawData;
        set => SetProperty(ref _rawData, value);
    }

    // 方便直接按 key 读写
    public object? this[string key]
    {
        get => _rawData.TryGetValue(key, out var v) ? v : null;
        set { _rawData[key] = value!; RaisePropertyChanged("Item[]"); }
    }

    public bool TryGetValue(string key, out object? value)
        => _rawData.TryGetValue(key, out value);

    /// <summary>
    /// ★ 数据驱动参数（2026-10-29）：步骤里用 {{参数名}} 引用，
    ///   执行前按每组参数展开成多条用例实例。
    ///   例：参数 {"点位":"C.D.TAG1"} + 步骤文本 "在检索框输入 {{点位}}"。
    /// </summary>
    public Dictionary<string, string> Parameters { get; set; } = new();

    /// <summary>
    /// ★ 多组参数（数据驱动表）：每组展开成一条用例实例。
    /// 例：{"rows":[{"点位":"C.D.TAG1"},{"点位":"C.D.TAG2"}]} → 两条实例用例。
    /// </summary>
    public List<Dictionary<string, string>> ParameterSets { get; set; } = new();

    /// <summary>按参数组展开成多条用例实例（无参数时返回自身）。</summary>
    public List<TestCaseItem> ExpandParameters()
    {
        if (ParameterSets == null || ParameterSets.Count == 0)
        return new List<TestCaseItem> { this };

        var result = new List<TestCaseItem>();
        int idx = 0;
        foreach (var set in ParameterSets)
        {
            idx++;
            var clone = Clone();
            clone.Id = string.IsNullOrEmpty(Id) ? Guid.NewGuid().ToString() : $"{Id}#{idx}";
            clone.Name = $"{Name} [{idx}/{ParameterSets.Count}]";
            clone.ParameterSets = new List<Dictionary<string, string>>();
            clone.ApplyParameters(set);
            // ★ 溯源：报告里能看出这条实例用的是哪组参数
            clone.RawData["参数组"] = string.Join("; ", set.Select(kv => $"{kv.Key}={kv.Value}"));
            // ★ fail-safe：展开后还有 {{xxx}} 说明参数表缺键 / 占位符写法不合法，显式记下来
            var left = LeftoverPlaceholders(clone);
            if (left.Count > 0)
                clone.RawData["未替换占位符"] = string.Join(",", left);
            result.Add(clone);
        }
        return result;
    }

    /// <summary>收集展开后仍残留的 {{占位符}} 名（去重）。</summary>
    public static List<string> LeftoverPlaceholders(TestCaseItem item)
    {
        var buf = new List<string?>();
        foreach (var st in item.TestCaseSteps)
        {
            buf.Add(st.StepAction);
            buf.Add(st.ToolArgs);
            buf.Add(st.ExpectedResult);
        }
        return LeftoverPlaceholders(buf.ToArray());
    }

    /// <summary>收集任意文本里残留的 {{占位符}} 名（去重，保持出现顺序）。</summary>
    public static List<string> LeftoverPlaceholders(params string?[] texts)
    {
        var found = new List<string>();
        foreach (var s in texts ?? Array.Empty<string?>())
        {
            if (string.IsNullOrEmpty(s)) continue;
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(s, @"\{\{\s*([^{}]+?)\s*\}\}"))
            {
                string name = m.Groups[1].Value.Trim();
                if (!found.Contains(name)) found.Add(name);
            }
        }
        return found;
    }

    /// <summary>浅拷贝 + 深拷贝步骤集合（用于参数化展开）。</summary>
    public TestCaseItem Clone()
    {
        var c = new TestCaseItem
        {
            Id = Id,
            Name = Name,
            Parameters = new Dictionary<string, string>(Parameters),
            RawData = new Dictionary<string, object>(RawData),
        };

        foreach (var st in TestCaseSteps)
        {
            c.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = st.StepNumber,
                StepAction = st.StepAction,
                ToolName = st.ToolName,
                ToolArgs = st.ToolArgs,
                ExpectedResult = st.ExpectedResult,
                ExecutionMode = st.ExecutionMode,
                Source = st.Source,
                AllowAiFallback = st.AllowAiFallback,
                TimeoutMs = st.TimeoutMs,
            });
        }
        return c;
    }

    /// <summary>把步骤 / 预期 / 派生文本里的 {{参数名}} 替换成实际值（单一真源：只改 TestCaseSteps）。</summary>
    public void ApplyParameters(IReadOnlyDictionary<string, string> parameters)
    {
        if (parameters == null || parameters.Count == 0) return;

        foreach (var st in TestCaseSteps)
        {
            st.StepAction = ReplacePlaceholders(st.StepAction, parameters);
            st.ToolArgs = ReplacePlaceholders(st.ToolArgs, parameters);
            st.ExpectedResult = ReplacePlaceholders(st.ExpectedResult, parameters);
        }

        foreach (var key in RawData.Keys.ToList())
        {
            if (RawData[key] is string sv)
                RawData[key] = ReplacePlaceholders(sv, parameters);
        }
    }

    /// <summary>
    /// 替换 {{name}} 占位符（**大小写不敏感**）；未提供的占位符原样保留（便于报错定位）。
    /// ★ 参数名允许中文/点/空格等任意非花括号字符——用例里的占位符基本是中文（{{菜单}}、{{点位}}），
    ///   早期只允许 ASCII 字母数字，导致中文占位符匹配不到、原样带进工具参数（B4 实跑暴露）。
    /// </summary>
    public static string ReplacePlaceholders(string? text, IReadOnlyDictionary<string, string> parameters)
    {
        if (string.IsNullOrEmpty(text) || parameters == null || parameters.Count == 0) return text ?? "";

        return System.Text.RegularExpressions.Regex.Replace(
            text,
            @"\{\{\s*([^{}]+?)\s*\}\}",
            m =>
            {
                var key = m.Groups[1].Value;
                foreach (var kv in parameters)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                        return kv.Value ?? "";
                }
                return m.Value;   // 没提供的占位符原样保留
            });
    }

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public DateTime? LastRunAt { get; set; }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            SetProperty(ref _isRunning, value);
        }
    }

    private TestCaseStatus _status = TestCaseStatus.NotRun;
    public TestCaseStatus Status
    {
        get => _status;
        set
        {
            SetProperty(ref _status, value);
            RaisePropertyChanged(nameof(StatusColor));
            RaisePropertyChanged(nameof(StatusIcon));
        }
    }

    private string _actualResult = "";
    public string ActualResult
    {
        get => _actualResult;
        set => SetProperty(ref _actualResult, value);
    }

    private string _errorMessage = "";
    public string ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }
   
    private string _repairSuggestion = "";
    public string RepairSuggestion
    {
        get => _repairSuggestion;
        set => SetProperty(ref _repairSuggestion, value);
    }
    public string StatusIcon => Status switch
    {
        TestCaseStatus.Passed => "\uE73E",
        TestCaseStatus.Failed => "\uE711",
        _ => ""
    };
    public string StatusColor => Status switch
    {
        TestCaseStatus.Passed => "#10B981",
        TestCaseStatus.Failed => "#EF4444",
        TestCaseStatus.NotRun => "#64748B",
        _ => "#64748B"
    };

    // ── 从 RawData 构建 ──
    public static TestCaseItem FromRawData(Dictionary<string, object> raw)
    {
        var item = new TestCaseItem
        {
            RawData = raw,
            Id = raw.TryGetValue("用例编号", out var id) ? id?.ToString() ?? "" : "",
            Name = raw.TryGetValue("用例名称", out var name) ? name?.ToString() ?? "" : "未命名",
             // 关键：映射实际结果字段（根据你 Excel 或数据库中的列名）
            ActualResult = raw.TryGetValue("实际结果", out var ar) ? ar?.ToString() ?? "" :
                           raw.TryGetValue("执行结果描述", out var er) ? er?.ToString() ?? "" : ""
        };

        // 如果有状态，也同步一下
        if (raw.TryGetValue("状态", out var st))
        {
            var statusStr = st?.ToString();
            if (statusStr == "Passed" || statusStr == "通过") item.Status = TestCaseStatus.Passed;
            else if (statusStr == "Failed" || statusStr == "失败") item.Status = TestCaseStatus.Failed;
            else if (statusStr == "NotRun" || statusStr == "未执行") item.Status = TestCaseStatus.NotRun;
        }

        return item;
    }

    // TestCaseItem 新增
    private string _screenshotPath = "";
    public string ScreenshotPath { get => _screenshotPath; set => SetProperty(ref _screenshotPath, value); }

    private string _bugId = "";
    public string BugId { get => _bugId; set => SetProperty(ref _bugId, value); }

    private int _currentStepNumber;
    public int CurrentStepNumber { get => _currentStepNumber; set => SetProperty(ref _currentStepNumber, value); }

    private int _manualCount;
    public int ManualCount { get => _manualCount; set => SetProperty(ref _manualCount, value); }

    // 控制该用例下步骤列表是否展开（功能测试左侧列表 / 测试管理面板共用）
    private bool _isExpanded = false;   // 默认折叠；执行到该用例时由执行器展开，结束后收起
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
                RaisePropertyChanged(nameof(ExpandIcon));
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ExpandIcon => IsExpanded ? "\uEab6" : "\uEab4"; // Segoe Fluent: 向下/向右箭头,按你项目实际图标字体调整

}

public class TestCaseStep : BindableBase
{
    public int StepNumber { get; set; }

    private string _stepAction = string.Empty;
    public string StepAction
    {
        get => _stepAction;
        set => SetProperty(ref _stepAction, value);
    }

    private string? _editableStepAction;

    // 为什么开影子字段而不是直接改 StepAction：用例对象在多个视图间共享，
    // 直接改 StepAction 会被保存链序列化写回用例文件，"临时"就变成永久。
    // 执行链 / AI 上下文读本属性，保存链仍读 StepAction 原文。
    [JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public string EditableStepAction
    {
        get => _editableStepAction ?? StepAction;
        set
        {
            // 改回原文即视为没有临时修改，避免留下内容相同的覆盖值
            string? temp = string.Equals(value, StepAction, StringComparison.Ordinal) ? null : value;
            if (string.Equals(_editableStepAction, temp, StringComparison.Ordinal)) return;

            _editableStepAction = temp;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsStepActionEdited));
        }
    }

    [JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStepActionEdited => _editableStepAction != null;

    private TestStepStatus _status = TestStepStatus.NotRun;
    public TestStepStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                RaisePropertyChanged(nameof(StatusColor));
                RaisePropertyChanged(nameof(StatusIcon));

            }
        }
    }


    private string _toolName = string.Empty;
    public string ToolName
    {
        get => _toolName;
        set => SetProperty(ref _toolName, value);
    }

    private string _toolArgs = string.Empty;
    public string ToolArgs
    {
        get => _toolArgs;
        set => SetProperty(ref _toolArgs, value);
    }

    private string? _frame;

    /// <summary><see cref="Frame"/> 的「主框架」取值（单一字面量，录制链与执行器共用）。</summary>
    public const string FrameMain = "main";

    /// <summary>
    /// 该步骤**应在**的 frame（★ 2026-10-29 录制链治本，步骤自带上下文）。
    ///
    ///   null / ""  = 未声明（旧用例）→ 执行器退回启发式 + 工具级兜底
    ///   "main"     = 主框架（一级/二级菜单、外层壳）
    ///   其它        = iframe 选择器，如 <c>iframe</c>、<c>url=daclient</c>、<c>name=radpFrame</c>
    ///
    /// 为什么需要：录制产物只有原子动作（click_by_text / type），frame 归属原先只能靠执行期
    /// 一个全局 <c>_currentFrame</c> 猜，跨「外层菜单 ↔ 内层功能」必然错位
    /// （用户实测：进 iframe 后点「历史查询」→ [点击失败], 未找到）。
    /// 现在由 <c>PlaywrightCodegenService.ParseGeneratedCode</c> 的帧状态机写死每步归属，
    /// 执行器（<c>TestRunViewModel.SyncContextAsync</c>）开头按它切帧。
    /// 旧用例此字段为空 → 行为不变。
    /// </summary>
    public string? Frame
    {
        get => _frame;
        set => SetProperty(ref _frame, value);
    }

    /// <summary>
    /// 本轮执行中该步骤被 AI 自愈过几次（★ 2026-10-29）。
    ///
    /// 用途有两层：
    ///   ① 预算闸门：达到 <see cref="ExecutionPolicy.MaxSelfHealPerStep"/> 就不再修（防止无限修）；
    ///   ② 可信度标记：&gt;0 的步骤在报告里是「修过才过」，**不能**和「一次跑通」混为一谈。
    /// 每轮执行前由 <see cref="ExecutionPolicy.Normalize"/> 清零。
    /// </summary>
    public int SelfHealAttempts { get; set; }

    public bool IsFromCodegen { get; set; } = false;
    public StepExecutionMode ExecutionMode { get; set; } = StepExecutionMode.Auto;

    /// <summary>
    /// 该步骤失败时是否允许 AI 自愈（进入自愈环，最多 3 轮 LLM 调用）。
    ///
    /// ★ 2026-10-29 默认改为 <c>false</c>：
    ///   旧默认 true + 产品用例库 465/465 步全为 true ⇒ 任何一步失败都要烧 3 轮 AI，
    ///   跑批时间随失败数膨胀且每次结果不同（"不流畅、不可信"的直接来源）。
    ///   现在确定性优先：失败即失败、如实上报；确需自愈时由
    ///   <see cref="ExecutionPolicy.AllowAiSelfHealing"/> 全局开启并按用例显式标注。
    /// </summary>
    public bool AllowAiFallback { get; set; } = false;

    public StepSource Source { get; set; } = StepSource.Unknown;
    public int MaxRetries { get; set; } = 3;
    public int TimeoutMs { get; set; } = 10000;
    public long DurationMs { get; set; }

    private string _expectedResult = string.Empty;
    public string ExpectedResult
    {
        get => _expectedResult;
        set
        {
            if (!SetProperty(ref _expectedResult, value)) return;
            RaisePropertyChanged(nameof(HasExpectedResult));
            RaisePropertyChanged(nameof(ExpectedDisplay));
        }
    }

    [JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasExpectedResult => TestCase.HasMeaningfulExpectation(_expectedResult);

    /// <summary>步骤列表里展示用：有预期显示预期，没有就明确说「未声明」，不能冒充验证过。</summary>
    [JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public string ExpectedDisplay =>
        HasExpectedResult ? $"预期: {_expectedResult}" : "预期: 未声明（仅校验操作能完成）";

    private string _actualResult = string.Empty;
    public string ActualResult
    {
        get => _actualResult;
        set => SetProperty(ref _actualResult, value);
    }

    private bool _isRunning = false;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (SetProperty(ref _isRunning, value))
            {

            }
        }
    }

    // 状态图标
    public string StatusIcon => Status switch
    {
        TestStepStatus.Finish => "\uE73E",  // 绿勾
        TestStepStatus.Blocked => "\uE711",  // 红叉
        TestStepStatus.NotRun => "\uE7BA", // 黄色警告
        _ => ""
    };

    // 状态颜色
    public string StatusColor => Status switch
    {
        TestStepStatus.Finish => "#10B981",
        TestStepStatus.Blocked => "#EF4444",
        TestStepStatus.NotRun => "#F59E0B",
        _ => "#64748B"
    };


    // 执行路径标签（UI 显示用）
    [JsonIgnore]
    public string ModeLabel => ExecutionMode switch
    {
        StepExecutionMode.CodegenOnly => "🔒录制",
        StepExecutionMode.AiOnly => "🤖AI",
        _ => string.IsNullOrEmpty(ToolName) ? "🤖AI" : "⚡混合"
    };

    [JsonIgnore]
    public string SourceLabel => Source switch
    {
        StepSource.Codegen => "[录制]",
        StepSource.AiGenerate => "[AI]  ",
        StepSource.Manual => "[手动]",
        _ => string.IsNullOrEmpty(ToolName) ? "[AI]  " : "[录制]"
    };

    // ── 新增:每步独立的错误消息 & 修复建议 ──
    private string _errorMessage = string.Empty;
    public string ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    /// <summary>★ 结构化失败码（报告按此聚合；2026-10-29 新增）。</summary>
    public TestFailureCode FailureCode { get; set; } = TestFailureCode.None;

    /// <summary>★ 失败分类标签：断言 / 定位 / 导航 / 超时 / 工具 / 人工 / 熔断 / 环境。</summary>
    public string FailureCategory { get; set; } = "";

    /// <summary>★ 是否可重试（网络抖动类可重试，业务差异类不可重试）。</summary>
    public bool IsRetryableFailure { get; set; }

    private string _repairSuggestion = string.Empty;
    public string RepairSuggestion
    {
        get => _repairSuggestion;
        set => SetProperty(ref _repairSuggestion, value);
    }

    // TestCaseStep 新增
    private string _executedBy = "";
    public string ExecutedBy
    {
        get => _executedBy;
        set
        {
            if (SetProperty(ref _executedBy, value))
                RaisePropertyChanged(nameof(ExecutedByLabel));
        }
    }

    [JsonIgnore]
    public string ExecutedByLabel => ExecutedBy switch
    {
        "ai" => "🤖 AI自愈",
        "codegen" => "🔒 录制",
        "human" => "🧑 人工介入",
        "skipped" => "⏭ 已跳过",
        _ => ""
    };

    [JsonIgnore]
    public string ExecutedByColor => ExecutedBy switch
    {
        "ai" => "#3794EF",
        "codegen" => "#8B949E",
        "human" => "#F59E0B",
        "skipped" => "#64748B",
        _ => "#64748B"
    };

    // ── 新增:是否展开详情(点击步骤头部切换,手风琴效果) ──
    private bool _isDetailExpanded;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDetailExpanded
    {
        get => _isDetailExpanded;
        set => SetProperty(ref _isDetailExpanded, value);
    }

    // ── 新增:反查所属用例,便于命令处理时定位 ──
    [System.Text.Json.Serialization.JsonIgnore]

    private bool _isSelected;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    // ★ 2026-10-30：Newtonsoft 也得忽略。反查所属用例只是**运行期**导航属性，
    //   落盘毫无意义；而它一旦被序列化就会 步骤 → ParentItem → 步骤 自引用成环
    //   （Newtonsoft 默认 ReferenceLoopHandling.Error 直接抛异常）。
    //   这正是「测试结果落盘时不敢带 testCaseSteps」的历史原因之一 —— 结果文件
    //   里 8/8 个 item 的 testCaseSteps 全是空数组，步骤级证据（状态/耗时/截图）
    //   就此永久丢失。忽略掉它，结果落盘才能安全地带上步骤。
    [System.Text.Json.Serialization.JsonIgnore]
    [Newtonsoft.Json.JsonIgnore]
    public TestCaseItem ParentItem { get; set; }

}
