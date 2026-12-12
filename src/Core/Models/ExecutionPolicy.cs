namespace Core.Models;

/// <summary>
/// AI 自愈的适用范围（2026-10-29 二次定版）。
///
/// 为什么不是「全开」或「全关」：旧实现任何失败都进自愈环（每步最多 3 轮 LLM + 3 次退避），
/// 结果是「跑批不流畅 / 结果不可信 / token 花得多」；而一刀切关掉又走到另一个极端 ——
/// 定位器漂移这类**本来能修**的失败也直接停下转人工（用户实测："录制步骤失败后 ai 自愈为何没有了"）。
/// 二者的区别在**失败性质**：定位失败值得自愈，断言/业务失败自愈只会产出假绿。
/// </summary>
public enum AiSelfHealScope
{
    /// <summary>任何失败都如实上报，零 LLM 调用。</summary>
    Off,

    /// <summary>仅「元素未找到 / 超时 / 帧不对 / 选择器失效」这类可修失败才自愈（默认）。</summary>
    LocatorOnly,

    /// <summary>旧行为：任何失败都自愈（不推荐，会掩盖真实缺陷）。</summary>
    All
}

/// <summary>
/// 执行策略：决定"步骤失败之后会发生什么"。
///
/// 契约（2026-10-29 二次定版）：
///   1. 默认 <see cref="AiSelfHealScope.LocatorOnly"/>：只有定位类失败才自愈；
///   2. 自愈是**有预算**的：每步 <see cref="MaxSelfHealPerStep"/> 次、每用例 <see cref="MaxSelfHealPerCase"/> 次；
///   3. 自愈过的步骤会累加 <see cref="TestCaseStep.SelfHealAttempts"/>，报告里可区分
///      「一次跑通」和「修过才过」；
///   4. 断言失败 / 业务结果不符**永不自愈**（那是真缺陷，不是定位问题）。
///
/// 判定唯一入口：<see cref="CanSelfHeal(TestCaseStep, string?, int, out string)"/>（ReviewGate 调用）。
/// </summary>
public static class ExecutionPolicy
{
    /// <summary>自愈范围（默认仅定位类）。</summary>
    public static AiSelfHealScope SelfHealScope { get; set; } = AiSelfHealScope.LocatorOnly;

    /// <summary>单步自愈次数上限（默认 1：修一次不行就说明不是定位问题）。</summary>
    public static int MaxSelfHealPerStep { get; set; } = 1;

    /// <summary>单用例自愈总预算（默认 2：防止一个烂用例把 token 烧光）。</summary>
    public static int MaxSelfHealPerCase { get; set; } = 2;

    /// <summary>
    /// 兼容旧布尔开关（UserConfig / 日志用）：读 = 是否非 Off；写 = true→仅定位类、false→关闭。
    /// 真正的判定请用 <see cref="CanSelfHeal(TestCaseStep, string?, int, out string)"/>。
    /// </summary>
    public static bool AllowAiSelfHealing
    {
        get => SelfHealScope != AiSelfHealScope.Off;
        set => SelfHealScope = value ? AiSelfHealScope.LocatorOnly : AiSelfHealScope.Off;
    }

    /// <summary>无工具指令的步骤是否允许交给 AI 直接执行（默认关闭，这类步骤本该被生成闸门拦掉）。</summary>
    public static bool AllowAiOnlySteps { get; set; } = false;

    /// <summary>把配置里的模式字符串解析成范围（空 / 未知 = 新默认：仅定位类）。</summary>
    public static AiSelfHealScope ParseScope(string? mode)
        => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "off" => AiSelfHealScope.Off,
            "all" => AiSelfHealScope.All,
            _ => AiSelfHealScope.LocatorOnly,
        };

    public static string ScopeToString(AiSelfHealScope scope) => scope switch
    {
        AiSelfHealScope.Off => "off",
        AiSelfHealScope.All => "all",
        _ => "locator",
    };

    /// <summary>
    /// 定位类失败的判据（含中英文，覆盖本仓工具的真实失败文案）。
    ///
    /// 只认这些信号的原因：它们意味着「元素在，只是没定位到 / 帧不对 / 还没渲染完」，
    /// 换个选择器或切对帧就能过，属于**可修**。
    /// 而「期望 A 实际 B」「status 不是 200」这类是**事实**，自愈等于篡改结论。
    /// </summary>
    private static readonly string[] LocatorFailureSignals =
    {
        "未找到", "找不到", "元素不存在", "无法定位", "选择器", "定位失败",
        "输入框未找到", "点击失败", "未解析",
        "not found", "no element", "no node", "failed to find", "cannot find",
        "timeout", "timed out", "超时", "等待元素",
        "detached", "strict mode violation", "not visible", "intercepts pointer events",
        "no mapping",
    };

    /// <summary>失败文案是否属于"定位类"（可自愈）。</summary>
    public static bool IsLocatorFailure(string? failure)
    {
        if (string.IsNullOrWhiteSpace(failure)) return false;
        string s = failure.ToLowerInvariant();
        foreach (var k in LocatorFailureSignals)
            if (s.Contains(k.ToLowerInvariant())) return true;
        return false;
    }

    /// <summary>
    /// 唯一自愈判据：范围 + 失败性质 + 步/用例预算，四个条件同时满足才进自愈环。
    /// 返回 false 时 <paramref name="reason"/> 说明原因（直接写日志，用户就不会再问"自愈怎么没了"）。
    /// </summary>
    public static bool CanSelfHeal(
        TestCaseStep step, string? failure, int usedInCase, out string reason)
    {
        reason = "";

        if (step == null) { reason = "步骤为空"; return false; }
        if (SelfHealScope == AiSelfHealScope.Off) { reason = "AI 自愈已关闭（策略=off）"; return false; }

        if (SelfHealScope == AiSelfHealScope.LocatorOnly && !IsLocatorFailure(failure))
        {
            reason = "失败不属于定位类（断言/业务不符），自愈只会产出假绿";
            return false;
        }

        if (step.SelfHealAttempts >= MaxSelfHealPerStep)
        {
            reason = $"该步骤已自愈 {step.SelfHealAttempts} 次（上限 {MaxSelfHealPerStep}）";
            return false;
        }

        if (usedInCase >= MaxSelfHealPerCase)
        {
            reason = $"本用例自愈预算已用完（{usedInCase}/{MaxSelfHealPerCase}）";
            return false;
        }

        return true;
    }

    public static bool CanSelfHeal(TestCaseStep step, string? failure = null, int usedInCase = 0)
        => CanSelfHeal(step, failure, usedInCase, out _);

    /// <summary>判定无工具步骤是否可交 AI 执行。</summary>
    public static bool CanRunAiOnly(TestCaseStep step)
        => step != null && AllowAiOnlySteps && string.IsNullOrWhiteSpace(step.ToolName);

    /// <summary>
    /// 按当前策略裁决一组用例的步骤（加载后、执行前调用）。
    /// 返回被强制关闭 AI 兜底标记的步骤数，供日志说明。
    /// 注意：判定已不看 <see cref="TestCaseStep.AllowAiFallback"/>（那只是历史标记），
    /// 保留这个归一化是为了让盘上的旧值不再误导阅读。
    /// </summary>
    public static int Normalize(TestCase testCase)
    {
        if (testCase?.TestCaseItemList == null) return 0;

        int changed = 0;
        foreach (var item in testCase.TestCaseItemList)
        {
            if (item?.TestCaseSteps == null) continue;
            foreach (var step in item.TestCaseSteps)
            {
                // 新语义：自愈由「失败性质 + 预算」决定，步骤级标记一律清零（不再有"允许"含义）
                if (step.AllowAiFallback)
                {
                    step.AllowAiFallback = false;
                    changed++;
                }
                step.SelfHealAttempts = 0;   // 每轮执行重新计
            }
        }
        return changed;
    }

    /// <summary>策略摘要（写日志用，一眼看清这一轮会不会花 token）。</summary>
    public static string Describe()
    {
        string scope = SelfHealScope switch
        {
            AiSelfHealScope.Off => "关闭",
            AiSelfHealScope.All => "全部失败",
            _ => $"仅定位类（每步≤{MaxSelfHealPerStep}/每用例≤{MaxSelfHealPerCase}）",
        };
        return $"AI 自愈={scope}"
             + $" ｜ 无工具步骤交 AI={(AllowAiOnlySteps ? "开启" : "关闭")}";
    }
}
