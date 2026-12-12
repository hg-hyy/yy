// ─────────────────────────────────────────────────────────────────────────────
// verify-context-status —— 「查看当前上下文状态」AI 工具不许因空上下文抛 NRE
//
// 2026-11-15 报障链路：切测试模式后工具已挂载（真机日志 16:18 的 59 工具清单含
// GetCurrentContextStatus），模型按 SOP 先 ListAvailableResources（16:19:02 正常），
// 再调 GetCurrentContextStatus（16:19:13）→ TestDocSelectTools.cs:325 抛
// NullReferenceException（Source=Tools）。
// 根因：SelectionContext.ScenarioModel 默认就是 null，Clear() 也会置 null，
//       而状态方法第 333 行直接 `.Name`。堆栈报 325 行是因为整块匿名对象从那里开始。
//
// ★ 修法不是给单个字段补 ?.，而是把「AI 工具遇到空/坏上下文也不抛」变成契约：
//   · 状态查询返回可解析 JSON（含明确「未选 / 未就绪」），绝不把异常抛进生成链；
//   · 写路径统一走 EnsureSelection() 自愈；
//   · SelectionContext 的聚合属性自身 null-safe（其它调用方同样会踩）。
// ★ 判前一律 CodeOnly()：注释里出现的旧形状会误判命中。
// ★ 只针对产品实际注册的 TestDocSelectTools（同文件里的 TestDocSelectTools111
//   是未注册的遗留类，切片时按类名隔开）。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;

namespace VerifyContextStatus;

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

    private static string Slice(string src, string from, string to)
    {
        int a = src.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = src.IndexOf(to, a + from.Length, StringComparison.Ordinal);
        return b < 0 ? src[a..] : src[a..b];
    }

    /// <summary>取最后一个同名方法（同文件有两个 GetCurrentContextStatus）。</summary>
    private static string LastMethod(string src, string signature)
    {
        int a = src.LastIndexOf(signature, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = src.IndexOf("\n    }", a + signature.Length, StringComparison.Ordinal);
        return b < 0 ? src[a..] : src[a..b];
    }

    private static int Count(string src, string needle)
    {
        int n = 0, at = 0;
        while ((at = src.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    private static void Main()
    {
        Console.WriteLine("===== verify-context-status：上下文状态工具空值防护 =====");

        const string toolRel = "src/Tools/Services/TestDocSelectTools.cs";
        const string ctxRel = "src/Core/Models/SelectContext.cs";

        var tool = CodeOnly(Read(toolRel));
        var ctx = CodeOnly(Read(ctxRel));

        // 产品类 = 第二个 class；遗留的 TestDocSelectTools111 不参与判据
        int prodAt = tool.IndexOf("public class TestDocSelectTools\n", StringComparison.Ordinal);
        if (prodAt < 0) prodAt = tool.IndexOf("public class TestDocSelectTools\r", StringComparison.Ordinal);
        var prod = prodAt < 0 ? string.Empty : tool[prodAt..];
        Check("S0 能从同文件里切出产品注册的 TestDocSelectTools 类", prod.Length > 0,
            "切片失败会让后面所有判据空过");

        var status = LastMethod(prod, "public string GetCurrentContextStatus()");
        var list = LastMethod(prod, "public string ListAvailableResources()");
        var select = LastMethod(prod, "public string SelectResource(");
        var add = LastMethod(prod, "public string AddResourceToContext(");
        Check("S1 四个 AI 工具方法体都能定位", status.Length > 0 && list.Length > 0
            && select.Length > 0 && add.Length > 0, "方法体切片为空 = 判据静默失真");

        // ── 根因：ScenarioModel 裸访问 ────────────────────────────────────
        Check("S2 禁止裸访问 ScenarioModel.Name（默认就是 null）",
            !status.Contains("ScenarioModel.Name") && !status.Contains("ScenarioModel!.Name"),
            "必须为 ?.Name 并给「未选」兜底");
        Check("S3 业务场景用 ?. 且带默认值", status.Contains("ScenarioModel?.Name") && status.Contains("未选"),
            "缺 ?. 或缺兜底都会让模型拿到异常/空值");

        // ── 工具层绝不把异常抛进生成链 ────────────────────────────────────
        Check("S4 GetCurrentContextStatus 有 try/catch 且 catch 不再 throw",
            status.Contains("try") && status.Contains("catch (Exception") && !status.Contains("throw"),
            "AI 工具抛异常会直接打断整轮生成（铁律 46）");
        Check("S5 状态方法对 Selection 判空 / 走 EnsureSelection 自愈",
            status.Contains("_appContext?.Selection") || status.Contains("EnsureSelection()")
            || status.Contains("is null"),
            "_appContext 或 Selection 为 null 时必须有明确返回");
        Check("S6 catch 分支返回可解析 JSON，不是吞掉异常返回空串",
            status.Contains("JsonConvert.SerializeObject") && Count(status, "JsonConvert.SerializeObject") >= 2,
            "正常态与降级态都要给模型结构化结果");

        // ── 集合 / 聚合属性 null-safe ─────────────────────────────────────
        Check("S7 状态方法不裸读 RunnedTestCases.Count",
            !status.Contains("RunnedTestCases.Count") || status.Contains("RunnedTestCases?.Count"),
            "集合可能被 Clear()/反序列化/外部赋值成 null");
        Check("S8 SelectionContext 聚合名称属性对 null 集合安全",
            Count(ctx, "?.Any()") >= 3,
            "AllPRDNames / AllDSNames / AllRunnedCaseNames 都要 ?.Any()");
        Check("S9 GetSelectionSummary 的集合计数 null-safe",
            Count(ctx, "?.Count ?? 0") >= 3,
            "需求/设计/执行结果三处计数不能裸 .Count");
        Check("S10 Clear() 不因集合为 null 再抛一次",
            !ctx.Contains("PRDocuments.Clear()") && !ctx.Contains("DSDocuments.Clear()")
            && !ctx.Contains("RunnedTestCases.Clear()"),
            "改成 ?.Clear() 或整体重建，别在清理时二次崩");

        // ── 输出契约不变 ──────────────────────────────────────────────────
        foreach (var key in new[] { "需求文档", "设计文档", "测试方案", "业务场景", "生成模式", "附件说明", "是否生成思维导图" })
            Check($"S11 保留状态 JSON 键「{key}」", status.Contains(key + " ="),
                "模型按 SOP 依赖这些键，不许借修复改契约");

        // ── 同组其它两个工具 ──────────────────────────────────────────────
        Check("S12 ListAvailableResources 有 try/catch（存储返回 null 不炸）",
            list.Contains("try") && list.Contains("catch (Exception"), "资源列表是 SOP 第一步");
        Check("S13 ListAvailableResources 不再对 GetXxx() 直接 .Select",
            !list.Contains("_storage.GetPRDocuments().Select") && list.Contains("SafeNames("),
            "八个 Get 方法任一返回 null 都会 NRE，统一走 SafeNames");
        Check("S14 SelectResource 的 ClearCategory 在 try 保护内",
            select.Contains("try") && select.Contains("ClearCategory(category)")
            && select.IndexOf("try", StringComparison.Ordinal) < select.IndexOf("ClearCategory(category)", StringComparison.Ordinal),
            "旧实现 ClearCategory 在 try 外，空上下文时仍会抛");
        Check("S15 AddResourceToContext 有 try/catch", add.Contains("try") && add.Contains("catch (Exception"),
            "写路径同样不许抛");

        // ── 单一自愈入口 ──────────────────────────────────────────────────
        Check("S16 写路径统一走 EnsureSelection()，不再各自取 _appContext.Selection",
            !prod.Contains("var s = _appContext.Selection;") && prod.Contains("EnsureSelection()")
            && Count(prod, "EnsureSelection()") >= 4,
            "ClearCategory / ApplyToContext / HandleSpecialConfig / 状态查询都要走同一入口");
        var ensure = Slice(prod, "private SelectionContext EnsureSelection()", "\n    }");
        Check("S17 EnsureSelection 处理 _appContext 与 Selection 双重为空并回写",
            ensure.Contains("_appContext?.Selection") && ensure.Contains("is null")
            && ensure.Contains("_appContext.Selection ="),
            "只读兜底不够：写路径要能自愈出一个可用上下文");

        // ── 数据真源与挂载 ────────────────────────────────────────────────
        Check("S18 SelectionContext.ScenarioModel 仍声明为 nullable",
            ctx.Contains("ScenarioModel? ScenarioModel"),
            "不许靠把数据模型改成非 null 来「修」这次 NRE");
        var factory = CodeOnly(Read("src/Agent/Services/AgentFactory.cs"));
        Check("S19 工具仍挂在 AgentFactory 的生成链上",
            factory.Contains("AIFunctionFactory.Create(selectionTools.GetCurrentContextStatus)"),
            "修完别把工具摘掉");
        Check("S20 有运行时单测 Tests/StudioTest/ContextStatusTests.cs",
            Exists("Tests/StudioTest/ContextStatusTests.cs"),
            "静态形状之外要真跑空上下文 / Clear() / 坏集合");

        var all = Read("src/ChatModule/tools/verify-all.sh");
        var core = Slice(all, "CORE=(", ")");
        Check("S21 本套件在 verify-all.sh 的 CORE 默认门禁里", core.Contains("verify-context-status"),
            "没进总入口，改完没人看得住");

        Console.WriteLine($"汇总: {_pass} PASS / {_fail} FAIL");
        Environment.ExitCode = _fail == 0 ? 0 : 1;
    }
}
