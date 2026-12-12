// ─────────────────────────────────────────────────────────────────────────────
// verify-agent-budget —— 预算侧的三个「静默失效」点（2026-11-17）
//
// 这一组全都不会报错，只表现为「钱多花了 / 输出莫名截断 / 模型莫名不听话」：
//   ① 分段 token 估算 + 自校准     —— 写错 ⇒ 压缩时机永远不对劲（账单上是超额输入）
//   ② 输出预算联动（窗口 − 输入）   —— 写错 ⇒ 长会话请求 400，而 400 原文指不到这里
//   ③ 卡住检测（合取判据 + 只提示） —— 写错成「出错就停」⇒ 正常重试被掐死
//   ④ SOP 段落三级兜底             —— 写错 ⇒ 换个说法就整段不注入，模型开始自由发挥
//
// ★ 判前一律 CodeOnly()：注释里写着旧措辞/旧判据会误判命中（这条在
//   verify-agent-discipline 里已经踩过一次）。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;

namespace VerifyAgentBudget;

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（TestStudio.slnx）");
    }

    private static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));
    private static bool Exists(string rel) => File.Exists(Path.Combine(Root(), rel));

    private static string CodeOnly(string text)
    {
        // ★ 2026-12-12：**单遍扫描**，`//` 优先于 `/* */`。
        //   旧实现每行先剥块注释，于是 `// 见 TestCases/*.json` 里的 `/*` 被当成块注释开始，
        //   这一行被截断、后面整段代码被吞掉 —— 目标字符串明明在，门禁却报 FAIL（假红）。
        //   同一个错误模板曾被 10 套门禁复制，所以这里一次改齐。
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;   // 行注释：吃到行尾
                    sb.Append('\n');
                    continue;
                }
                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i++;                                                // 跳过收尾的 '/'
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static int Main()
    {
        Console.WriteLine("===== verify-agent-budget：token 估算 / 输出预算 / 卡住检测 / SOP 兜底 =====");

        var estimator = CodeOnly(Read("src/Core/Models/TokenEstimator.cs"));
        var limits = CodeOnly(Read("src/Core/Models/AiModelLimits.cs"));
        var middlewares = CodeOnly(Read("src/Agent/Middlewares/AgentMiddlewares.cs"));
        var factory = CodeOnly(Read("src/Agent/Services/AgentFactory.cs"));
        var prompt = CodeOnly(Read("src/Agent/Providers/PromptContextProvider.cs"));
        var sop = CodeOnly(Read("src/Agent/Providers/SopSectionContextProvider.cs"));
        var stuck = CodeOnly(Read("src/Agent/Middlewares/StuckDetector.cs"));

        // ── ① 分段估算 ──────────────────────────────────────────────────────
        Check("T1  估算按「中文 / 数字 / 单词 / 标点」分开计数（不是一条 chars×0.6）",
            estimator.Contains("SegmentTokens") && estimator.Contains("IsCjk")
            && estimator.Contains("char.IsDigit") && estimator.Contains("IsWordChar"),
            "只用一个常数时，中文会话与日志会话的偏差方向相反，压缩时机永远调不准");

        Check("T2  代理对按 2 token 计（emoji / 生僻字不能算 1）",
            estimator.Contains("char.IsHighSurrogate"),
            "按 1 个 char 算会低估，且 char 数比实际字符多一倍");

        Check("T3  校准样本要有下限（小请求的固定开销占比太高）",
            estimator.Contains("MinSampleTokens"),
            "10 个 token 的请求也参与校准 ⇒ 比值被首轮系统提示带跑");

        Check("T4  脏样本必须丢弃（比值 &lt;0.2 或 &gt;5 不入账）",
            estimator.Contains("observed < 0.2 || observed > 5.0"),
            "端点把缓存 token 扣掉时 observed 会极小，不拦就会把估算比拉到下限");

        Check("T5  校准按模型分键（不同分词器不能共用一份比值）",
            estimator.Contains("StringComparer.OrdinalIgnoreCase") && estimator.Contains("RatioFor"),
            "GLM 与 Qwen 的中文切法不同，共用一份比值等于两边都错");

        Check("T6  校准比有上下限（不许越学越离谱）",
            estimator.Contains("MinRatio") && estimator.Contains("MaxRatio") && estimator.Contains("Math.Clamp"),
            "一次脏数据把比值推到 3.0 ⇒ 之后所有请求都以为上下文只剩三分之一");

        // ── ② 输出预算联动 ──────────────────────────────────────────────────
        Check("T7  输出上限有「剩余窗口」计算（含安全余量）",
            limits.Contains("EffectiveMaxOutputTokens") && limits.Contains("MinSafetyMargin")
            && limits.Contains("contextWindow / 50"),
            "输入 12 万 + 输出 3.2 万 > 窗口 ⇒ 端点 400，而原文只说参数非法");

        Check("T8  剩余不足时有地板值（不是 0 / 负数）",
            limits.Contains("MinOutputTokens") && limits.Contains("available < MinOutputTokens"),
            "返回 0 或负数 ⇒ max_tokens 非法 ⇒ 又是 400，且更难定位");

        Check("T9  压过要能被调用方感知（out bool capped）",
            limits.Contains("out bool capped"),
            "静默改参数 ⇒ 用户以为「我配的 32768 生效了」");

        Check("T10 只在真被压时才克隆 ChatOptions（多数请求零分配）",
            IndexOf(middlewares, "if (!capped || effective == current) return options;") is var guard && guard > 0
            && IndexOf(middlewares, "Clone();", guard) > guard,
            "无条件克隆 ⇒ 每次请求都换 options 实例，工具/缓存相关的实例级状态会跟着抖");

        Check("T11 输出预算与用量校准共用同一个估算器",
            middlewares.Contains("TokenEstimator.Estimate") && middlewares.Contains("TokenEstimator.Observe"),
            "两套魔法数 ⇒ 压缩阈值与输出预算对「多大算大」的判断不一致");

        Check("T12 两处链都挂了（非流式 + 流式）",
            factory.Contains("TokenBudgetMiddlewareFor") && factory.Contains("TokenBudgetStreamingMiddlewareFor"),
            "只挂非流式 ⇒ 用户勾了流式就没有联动，而默认就是流式");

        // ── ③ 卡住检测 ──────────────────────────────────────────────────────
        Check("T13 判据是合取：有重复 && (有失败 || 没新动作)",
            stuck.Contains("repeatHit && (noisy || noProgress)"),
            "改成「出错就停」⇒ 正常的自我纠正（路径写错再改）被当成卡住");

        Check("T14 窗口太短不判定",
            stuck.Contains("window.Count < Math.Max(4, o.Repeat + 2)"),
            "开局两次同名工具就被判卡住，等于劝模型别用工具");

        Check("T15 只提示、不拦调用（硬上限在 RunBudgetGuard）",
            !stuck.Contains("Terminate") && !stuck.Contains("context.Terminate"),
            "两处都做硬拦 ⇒ 边界情况（再试一次就成功）永远不会发生");

        Check("T16 同一次请求内提示有次数上限",
            stuck.Contains("MaxNudges") && stuck.Contains("TryRegisterNudge"),
            "每轮都提示 ⇒ 提示本身变成上下文噪音，模型开始回应提示而不是干活");

        Check("T17 提示里明说「不是用户的新指令」",
            stuck.Contains("不是用户的新指令"),
            "模型会把提示当作用户改需求，转而解释而不是推进");

        Check("T18 提示追加在请求副本上（不改历史对象）",
            stuck.Contains("new List<MEAI.ChatMessage>(messages.Count + 1)"),
            "原地改列表 ⇒ 提示被历史 provider 落库，下一轮模型看到自己没说过的话");

        Check("T19 配置可关、可调（logs/stuck-detector.txt）",
            stuck.Contains("stuck-detector.txt") && stuck.Contains("case \"fails\"")
            && stuck.Contains("case \"window\""),
            "阈值只能改代码 ⇒ 线上误判时只能发版");

        // ── ④ SOP 段落三级兜底 ──────────────────────────────────────────────
        Check("T20 段落选择是「精确 → 语义相近 → 索引」三级",
            prompt.Contains("SelectSections") && prompt.Contains("FuzzyMinScore")
            && prompt.Contains("BuildSectionIndex"),
            "只有精确一级 ⇒ 换个说法就整段不注入，模型拿不到 SOP 却以为这里没规矩");

        Check("T21 推测出来的段落要自报家门（Fuzzy 标志一路传到提示文案）",
            sop.Contains("SelectSections") && sop.Contains("非精确命中"),
            "不标就会把推测当权威，照着不相干的步骤硬走");

        Check("T22 兜底只给索引，不把全部段落都塞进去",
            prompt.Contains("FuzzyMaxSections") && sop.Contains("BuildSectionIndex"),
            "全量注入 = 取消「按需」，每问多付几万 token，还会盖掉通用原则");

        Check("T23 段落匹配只剩一个真源（SopSectionContextProvider 不再自己判）",
            !sop.Contains("IsSectionRelevant"),
            "两处各判一遍 ⇒ 改一处必漂移（K1 那次就是这么炸的）");

        // ── ⑤ 2026-11-17 报障三连（RequestTools 回执撒谎 / 重建重画历史 / reasoning 回灌）──
        Check("T25 请求里永不回灌 reasoning（端点 400 / 1210 的直接来源，且每轮白付输入费）",
            middlewares.Contains("reasoning 不回灌") && middlewares.Contains("withoutReasoning")
            && middlewares.Contains("TextReasoningContent"),
            "只在审批轮丢 reasoning 的老实现漏了普通工具轮，7 连调用后请求就成了 reasoning 数组");

        Check("T26 RequestTools 的池 = 本次真会进请求的那份清单（不是 _alltools）",
            factory.Contains("var requestPool = tools.Where(") && !factory.Contains("requestPool = _alltools"),
            "池用 _alltools 会把「面板没勾选」的工具也报成已加载——下一轮路由复活不了它，模型只能判断「未真正挂载」");

        var chatVm = CodeOnly(Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs"));
        Check("T27 重建 Agent 不重画同一会话的历史",
            chatVm.Contains("_renderedSessionId") && chatVm.Contains("跳过界面重画"),
            "工具勾选触发的重建会把整段历史重画，实时内联的工具调用变成一排独立气泡");

        // ── ⑨ 主动提前轮换（C2，2026-12-02）───────────────────────────────
        var rotationProvider = CodeOnly(Read("src/Agent/Providers/VectorChatHistoryProvider.cs"));
        var rotationLimits = CodeOnly(Read("src/Core/Models/AiModelLimits.cs"));

        Check("T30 提前轮换在兜底裁剪**之前**，且比例来自配置",
            // 两条取历史路径都必须"先轮换、再裁剪"；反过来的话提前轮换永远没机会跑
            rotationProvider.IndexOf("var logRotated = RotateEarlyIfNeeded(", StringComparison.Ordinal) >= 0
            && rotationProvider.IndexOf("var logKept = TrimToBudget(logRotated", StringComparison.Ordinal) >= 0
            && rotationProvider.IndexOf("var logRotated = RotateEarlyIfNeeded(", StringComparison.Ordinal)
               < rotationProvider.IndexOf("var logKept = TrimToBudget(logRotated", StringComparison.Ordinal)
            && rotationProvider.IndexOf("var rotated = RotateEarlyIfNeeded(", StringComparison.Ordinal) >= 0
            && rotationProvider.IndexOf("var kept = TrimToBudget(rotated", StringComparison.Ordinal) >= 0
            && rotationProvider.IndexOf("var rotated = RotateEarlyIfNeeded(", StringComparison.Ordinal)
               < rotationProvider.IndexOf("var kept = TrimToBudget(rotated", StringComparison.Ordinal)
            && rotationProvider.Contains("_rotationTriggerPercent")
            && rotationLimits.Contains("HistoryRotationTriggerPercent(AiModel? model)"),
            "顺序反了 ⇒ 每次都是先撞满预算、裁完再看要不要提前轮换（永远不触发）；" +
            "比例写死在 provider 里 ⇒ 用户调不动，只能改代码重编译");

        Check("T31 轮换四道保护都在（整轮切点 / 至少 2 轮 / 太小不轮换 / 100=关闭）",
            rotationProvider.Contains("MinKeepTurns = 2")
            && rotationProvider.Contains("messages[i].Role == MEAI.ChatRole.User")
            && rotationProvider.Contains("WindowRotation.MinDroppedChars")
            && rotationProvider.Contains("HistoryRotationDisabled")
            && rotationLimits.Contains("Math.Clamp(configured, MinHistoryRotationTriggerPercent"),
            "切在 tool 消息上 ⇒ tool_call 与结果不成对（端点 400）；" +
            "只留一轮 ⇒ 等于把对话清空；几百字也留桩 ⇒ 桩比内容还贵");

        Check("T32 提前轮换有观测行（ROTATE），且桩必须可执行",
            CodeOnly(Read("src/Agent/Middlewares/ContextBudgetMeter.cs")).Contains("ROTATE trigger=")
            && CodeOnly(Read("src/Core/Context/WindowRotation.cs")).Contains("ReadContextNote")
            && Exists("Tests/StudioTest/ContextRotationTests.cs"),
            "没有 ROTATE 行 ⇒ 无法判断该调 75 还是 60（只能凭感觉）；" +
            "桩不告诉模型怎么取回 ⇒ 轮换等于删除");

        Check("T33 AI 配置里能改提前轮换比例",
            Read("src/ChatModule/Views/AiManagerView.xaml").Contains("HistoryRotationTriggerPercentText")
            && CodeOnly(Read("src/ChatModule/ViewModels/AiManagerViewModel.cs"))
                .Contains("HistoryRotationTriggerPercent = ParseOptionalPositive("),
            "只能在代码里改 ⇒ 用户侧无法关掉（100）或提前（50）");

        // ── ⑩ 按观测自动调轮换比例（C2 最后一公里，2026-12-02）─────────────────
        var tuning = CodeOnly(Read("src/Agent/Services/RotationTuning.cs"));
        var meter = CodeOnly(Read("src/Agent/Middlewares/ContextBudgetMeter.cs"));

        Check("T34 自动调参存在，且用户显式配置永远优先",
            tuning.Contains("public static int Effective(AiModel? model)")
            // 显式配置分支必须排在读 store 之前（否则人手填的值会被自动结论盖掉）
            && tuning.IndexOf("HistoryRotationTriggerPercent is > 0", StringComparison.Ordinal) >= 0
            && tuning.IndexOf("HistoryRotationTriggerPercent is > 0", StringComparison.Ordinal)
               < tuning.IndexOf("Load().TryGetValue(key, out var entry)", StringComparison.Ordinal)
            && tuning.Contains("MinSamples") && tuning.Contains("MaxStep")
            && tuning.Contains("MinPercent = 50") && tuning.Contains("MaxPercent = 90")
            // 不写回 AI 配置：自动结论落 logs/rotation-tuning.json，配置是用户资产
            && !tuning.Contains("HistoryRotationTriggerPercent =")
            && CodeOnly(Read("src/Agent/Services/AgentFactory.cs")).Contains("RotationTuning.Effective(activeConfig)")
            && CodeOnly(Read("src/Agent/Services/AgentFactory.cs")).Contains("RotationTuning.RefreshOnce("),
            "没有安全阀（样本数/单步/上下限）⇒ 一条异常日志就能把比例推到 50 或 90；" +
            "把结论写回 AI 配置 ⇒ 用户分不清「我填的」和「系统猜的」，也没法回滚");

        Check("T35 调参有输入：日志行带模型名与「轮换后仍硬裁」标记",
            meter.Contains("model={model}") && meter.Contains("trim=")
            && rotationProvider.Contains("_modelName") && rotationProvider.Contains("trimmed")
            // 只记 charsSaved 分不开「轮换省下的」与「硬裁省下的」，调参就会朝错的方向走
            && Exists("Tests/StudioTest/RotationTuningTests.cs"),
            "日志不记模型 ⇒ 只能全局调（一个模型的长轮次会带偏另一个）；" +
            "不记 trim ⇒ 把轮换省下的字符当成「撞墙」，阈值越调越低");

        // ── ⑥ 测试存在（没测的判据等于没写）────────────────────────────────
        Check("T24 三组单测都在（估算 / 段落 / 卡住）",
            Exists("Tests/StudioTest/TokenEstimatorTests.cs")
            && Exists("Tests/StudioTest/SopSectionMatchTests.cs")
            && Exists("Tests/StudioTest/StuckDetectorTests.cs"),
            "这三条都是纯函数判据，没有理由不测");

        // ── ⑦ 卡住提示要给「具体替代」，不是泛泛的"换个方法" ──────────────────
        Check("T28 重复的是 shell 全盘递归时，提示要点名 SearchFiles(pattern, glob)",
            stuck.Contains("isShellSearch") && stuck.Contains("SearchFiles") && !stuck.Contains("background"),
            "实测连做 9 次 Get-ChildItem -Recurse（每次 4~16 秒 / 6 万字符）：泛泛的「换定位方式」不改变行为");

        // ── ⑧ 「越界」不能报成「不存在」，否则模型会换着花样重试直到自己写脚本 ──
        var builtin = CodeOnly(Read("src/Agent/Tools/BuiltinTools.cs"));
        Check("T29 read_file 把「路径越界」与「文件不存在」分开报，并明说不要自己写脚本",
            builtin.Contains("路径在工作区之外") && builtin.Contains("不要自己写脚本绕过"),
            "实测 10:37：读桌面文件被回「文件不存在，请先 list_directory」，模型以为名字错了，"
            + "连续改路径无果后改用 run_shell 自己写 PowerShell —— 越界是能力边界，不是它猜错名字");

        Console.WriteLine();
        Console.WriteLine($"========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
        Console.WriteLine($"{_pass}/{_fail} —— 预算与兜底");
        return _fail == 0 ? 0 : 1;
    }

    private static int IndexOf(string text, string needle, int start = 0)
        => text.IndexOf(needle, Math.Min(start, text.Length), StringComparison.Ordinal);
}
