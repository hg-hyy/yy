namespace Agent.Services;

/// <summary>
/// ★ 2026-11-15：缺工具处理纪律，所有工作模式共用。
///
/// <para><b>为什么放身份提示（<c>ChatOptions.Instructions</c>）而不是 SOP 文件</b>：
/// <c>PromptService</c> 会从工作区的 <c>prompt_role.txt</c> / <c>prompt_chat.txt</c> /
/// <c>prompt_control.txt</c> 读副本，文件存在就不覆盖 —— 老工作区里那份 SOP 可能还是
/// 加纪律之前的版本。身份提示是代码真源，每种模式、每个会话都一定会带上。</para>
///
/// <para><b>触发场景（实测）</b>：测试模式切过去却没挂 <c>GenerateTestCases</c>，
/// 模型没有问用户，直接手写一份自定义 JSON 落到 TestCases 目录；用户打开时
/// 既不是产品 TestCase 格式也不是 Excel 表，导入器返回 null → 空引用崩溃。</para>
/// </summary>
public static class ToolGapPolicy
{
    /// <summary>
    /// ★★★ 2026-11-15（P2，P1）：写进 SOP 时会被检查的「核心工具名」——**唯一真源**。
    ///
    /// <para><b>为什么要有它</b>：这份名单原来有**两份独立硬编码**且内容不同：
    /// <c>PromptContextProvider.IsMentioningDisabledTool</c>（5 个）与
    /// <c>AgentFactory.ContainsDisabledCoreTool</c>（4 个，且是死代码）。
    /// 两份名单覆盖的工具不一样 ⇒ 一边加了工具另一边没加，就会出现"某个被禁用的工具
    /// 在 SOP 里照旧被推荐"。P1 与 P2 因此一起修：名单收敛到这里，两个旧实现都已删除。</para>
    ///
    /// <para>取值 = 两份旧名单的**并集**（不丢任何原有覆盖），顺序按业务常用度排。
    /// 新增会被写进 SOP 的工具有两种做法：把名字加到这里，或者干脆在 SOP 里不点名。</para>
    /// </summary>
    public static readonly string[] CriticalTools =
    [
        "RunSelectedTestCases",
        "RunPerformanceTest",
        "GenerateTestPlan",
        "GenerateTestCases",
        "ConnectHost",
        "RegisterMcpServer",
        "StopAllTests",
    ];

    /// <summary>
    /// ★ P1：SOP 里点到「已禁用核心工具」时，替换进去的占位文本。
    /// <para>为什么是替换而不是删行：多步 SOP 是有序列表，删掉第 2 步会留下「1 → 3 → 4」，
    /// 模型会自己编一个第 2 步（或干脆跳过整段流程）。保留行、只把工具名换掉，
    /// 顺序与语义都还在，模型能明确看到"这一步现在做不了"。</para>
    /// </summary>
    public const string DisabledStepPlaceholder = "（已禁用，此步跳过）";

    public const string Text = @"## 【缺工具处理：先问用户，不许自己顶替】
- 当用户请求所需的工具不在当前可用清单里（例如要生成测试用例但 GenerateTestCases 未挂载、要出图但没有绘图工具），
  ★ 必须先调用 AskUser 询问用户：说明缺哪个工具、给出可选做法（切换工作模式 / 在工具面板勾选 / 换一种做法 / 取消），
  等用户明确答复后再行动。
- 禁止用 CreateFile / WriteJsonFile / RunShellCommand 手写产物冒充工具输出，也禁止把「工具没挂载」包装成
  「我已用另一种方式完成」。手写产物不经过产品校验，格式与产品不一致时用户打开会直接报错。
- 可以先调用 RequestTools 请求加载工具；请求不到、或该工具本就不属于当前工作模式时，仍然必须 AskUser。
  任何静默降级都不允许。
- 用户明确同意手写或换做法之后，才按用户的选择执行，并在回复里注明这是降级路径、产物未经生成链校验。

## 【P2 授权分层：别把「我看不见」当成「产品没有」】
- UI 工具勾选只决定**你**这一轮能看见哪些工具；子 Agent 按自己的定义（frontmatter tools）独立授权。
  所以「我这边没有 GenerateTestCases / SecScan」不等于能力不存在。
- 遇到领域任务先用 ListSubAgents 看有没有对应子 Agent 且目录没标「本次不可用」，能派就派；
  只有连子 Agent 也拿不到时，才按上面的规则 AskUser。误报「缺工具」是 P2 最常见的倒退。

## 【P2 多路澄清合并：只问一次】
- 子 Agent 按铁律 4 不能反问用户，缺信息会返回固定格式『需要澄清：<缺什么>；<为什么必须知道>；<可选方案>』。
- 同时派出多个子 Agent 时，把**所有**澄清项合并成一次 AskUser：一次列清每个来源缺什么、给出可选做法。
  禁止逐个追问、禁止替子 Agent 猜答案、禁止把多个不同缺失揉成一句「请补充信息」。
- 用户答复后按原任务分别回派，并在任务里带上对应那条答复；不要把同一份答复无差别转发给所有子 Agent。";
}
