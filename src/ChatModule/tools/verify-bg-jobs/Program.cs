// ─────────────────────────────────────────────────────────────────────────────
// verify-bg-jobs —— 后台任务"跑完能回到 agent"的静态契约(2026-11-16)
//
// 要钉住的一条链:rg 搜索 → 脱离本轮 → 跑完投收件箱 → 叫醒 agent → 汇报给用户 → 出声.
//
// 为什么值得单独一套:这条链上每一环都是**静默失效**——
//   · Task.Run 传了 token ⇒ 派出即取消,快照永远"运行中"
//   · 结果只进内存队列 ⇒ 进程一重启就没了(而任务其实跑完了)
//   · 完成只插一条 UI 消息 ⇒ 人知道,agent 不知道
//   · 用 Steer 送通知 ⇒ 把用户正在做的事打断(比不通知更糟)
//   · 先 ack 再投递 ⇒ 崩一次就永久丢
// 这些都不会报错,只会在真实使用中表现为"它说在跑,然后什么都没有".
//
// ★ 判前一律 CodeOnly():注释里写的旧写法会误判命中.
// ─────────────────────────────────────────────────────────────────────────────

using Core.Services;
using System.Text;

namespace VerifyBgJobs;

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

    private static int Count(string text, string token)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(token, i, StringComparison.Ordinal)) >= 0) { n++; i += token.Length; }
        return n;
    }

    private static int Index(string text, string token)
        => text.IndexOf(token, StringComparison.Ordinal);

    /// <summary>取某段之后的正文(用来判"这一段里到底写了什么",而不是全文里出现过什么).</summary>
    private static string After(string text, string token)
    {
        var i = text.IndexOf(token, StringComparison.Ordinal);
        return i < 0 ? "" : text[(i + token.Length)..];
    }

    private static int Main()
    {
        Console.WriteLine("== 后台任务：从派出到叫醒 ==");
        Console.WriteLine();

        string[] required =
        [
            "src/Core/Services/AgentNoticeInbox.cs",   // 2026-12-12：已从 Shared 迁到 Core
            "src/Shared/Services/NotificationCenter.cs",
            "src/Agent/Services/BackgroundJobService.cs",
            "src/Agent/Tools/SearchTools.cs",
            "Tests/StudioTest/AgentNoticeInboxTests.cs",
            "Tests/StudioTest/BackgroundJobTests.cs",
            "Tests/StudioTest/SearchToolsTests.cs",
        ];
        foreach (var rel in required)
            Check($"B0 存在 {Path.GetFileName(rel)}", Exists(rel), "链路少一环就等于没做");

        if (!Exists("src/Agent/Services/BackgroundJobService.cs") || !Exists("src/Agent/Tools/SearchTools.cs"))
        {
            Console.WriteLine();
            Console.WriteLine($"========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
            return 1;
        }

        var jobSvc = CodeOnly(Read("src/Agent/Services/BackgroundJobService.cs"));
        var tools = CodeOnly(Read("src/Agent/Tools/SearchTools.cs"));
        var inbox = CodeOnly(Read("src/Core/Services/AgentNoticeInbox.cs"));   // 2026-12-12：已从 Shared 迁到 Core
        var notify = CodeOnly(Read("src/Shared/Services/NotificationCenter.cs"));
        var agentSvc = CodeOnly(Read("src/Agent/Services/AgentService.cs"));
        var factory = CodeOnly(Read("src/Agent/Services/AgentFactory.cs"));
        var panel = CodeOnly(Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs"));
        var routing = CodeOnly(Read("src/Agent/Tools/ToolRoutingCatalog.cs"));
        var queued = CodeOnly(Read("src/Core/Models/AgentModels.cs"));

        // ── ① 派出:必须真的脱离本轮 ──────────────────────────────────────────
        Check("B1 作业用 Task.Run 脱离本轮，且**不传令牌**",
            Count(jobSvc, "Task.Run(") == 1
            && !jobSvc.Contains("Task.Run(() => RunAsync(job, work, cts), cts.Token)")
            && jobSvc.Contains("await _slots.WaitAsync(cts.Token)"),
            "传令牌 ⇒ 派出后立刻取消会让任务体一次都不跑 ⇒ 收尾不执行 ⇒ 快照永远「运行中」");

        Check("B2 并发有上限（rg 是 IO 密集，同时开一堆会把磁盘抢死）",
            jobSvc.Contains("MaxConcurrent = 4") && jobSvc.Contains("SemaphoreSlim _slots"),
            "没有闸门时「批量搜索」会把整机 IO 打满，主链的路由也跟着变慢");

        // ── ② 完成:落文件 → 黑板 → 收件箱 → 广播(顺序即正确性)─────────────
        var iWrite = Index(jobSvc, "WriteResult(");
        var iPost = Index(jobSvc, "AgentNoticeInbox.Post(");
        var iBroadcast = Index(jobSvc, "Completed?.Invoke(");

        Check("B3 完整结果落文件，通知只带摘要",
            jobSvc.Contains("private string? WriteResult(") && jobSvc.Contains("job.ResultPath"),
            "把上万行命中塞进通知会挤爆下一轮上下文，模型也不再回去核实");

        Check("B4 完成三件套齐备且顺序正确：落盘 → 投递 → 广播",
            iWrite >= 0 && iPost > iWrite && iBroadcast > iPost,
            "先广播后落盘 ⇒ 界面已经说「完成了」，收件箱里却还没有；重启后通知就没了");

        Check("B5 只有成功才叫醒 agent（失败/取消只让人知道）",
            jobSvc.Contains("wake: state == BackgroundJobState.Succeeded"),
            "失败也叫醒 ⇒ 每次都花一轮模型调用去解释「为什么失败」");

        // ── ③ 收件箱:跨轮次,至少一次 ────────────────────────────────────────
        Check("B6 收件箱落盘（不是内存队列）",
            inbox.Contains("File.AppendAllText") && inbox.Contains("ReadPending"),
            "内存队列一重启就空，而任务可能正在外部进程里正常跑完——结果没有理由跟着内存消失");

        // ★ 只看补投那一段里的顺序:文件里另有一处 ack(叫醒路径投完立刻 ack),
        //   用全文 Index 比会把它当成"先 ack 后投"的违规.
        var appendSeg = After(panel, "private string AppendPendingNotices");
        var iReadPending = Index(appendSeg, "ReadPending(");
        var iAck = Index(appendSeg, "MarkRead(");

        Check("B7 先投递、后 ack（宁重复不丢）",
            inbox.Contains("AppendAll") && inbox.Contains("MarkRead")
            && appendSeg.Length > 0 && iReadPending >= 0 && iAck > iReadPending,
            "先 ack 再投 ⇒ 「ack 写了、这一轮崩了」就永久丢；重复一句摘要远好过丢结果");

        Check("B8 注入措辞声明「不是用户新指令」",
            inbox.Contains("不是用户的新指令") && inbox.Contains("这不是用户的新指令"),
            "模型分不清「用户说的话」和「系统塞给它的话」⇒ 会把「搜到 3 处 error」读成「去改这 3 处」");

        Check("B9 单条摘要受长度约束",
            inbox.Contains("MaxBodyChars") && inbox.Contains("完整结果见结果文件"),
            "通知是钩子不是结果本身；没有上限就会变成把整个结果塞进上下文");

        // ── ④ 叫醒:与插话分开 ────────────────────────────────────────────────
        Check("B10 后台通知是独立队列，不复用 Steer",
            agentSvc.Contains("_noticeQueue") && agentSvc.Contains("public bool Notify(string text)")
            && agentSvc.Contains("_noticeQueue.TryDequeue"),
            "插话＝「用户改主意，停下原任务」；通知＝「活干完了，继续」。合成一条＝让搜索完成把当前任务打断");

        Check("B11 通知注入形态不带打断语义",
            After(Read("src/Agent/Services/AgentService.cs"), "public static string BuildNoticeMessage")
                is var noticeText
            && noticeText.Contains("不是用户的新指令")
            && noticeText.Contains("不要因此中止")
            && !noticeText[..Math.Min(noticeText.Length, 400)].Contains("请立即停止执行原任务"),
            "复用插话措辞会明确要求「立即停止原任务中尚未完成的步骤」——正好是反的");

        Check("B12 Notify 声明进接口（界面才调得到），且有默认实现",
            Read("src/Core/Interfaces/IAgentService.cs").Contains("bool Notify(string text) => false;"),
            "不给默认实现会打碎所有只实现最小集的桩对象");

        // ── ⑤ 界面:先出声,再决定要不要叫醒 ──────────────────────────────────
        Check("B13 订阅后台完成事件，且三路分流（别的会话 / 正在跑 / 空闲）",
            panel.Contains("BackgroundJobCompletedEvent") && panel.Contains("OnBackgroundJobCompleted")
            && panel.Contains("_chatAgent?.Notify(prompt)")
            && panel.Contains("IsNotice = true"),
            "少了「正在跑」这一路，通知要等用户下次说话才生效；少了会话判断，会往别人的对话里插嘴");

        Check("B14 叫醒时不画用户气泡（那句话不是用户说的）",
            panel.Contains("SendChatMessageAsync(bool asNotice = false)")
            && panel.Contains("if (!asNotice)") && panel.Contains("next.IsNotice"),
            "画成用户气泡 ⇒ 界面出现一句「我明明没说过」的话");

        Check("B15 先出声/弹气泡，再叫醒 agent（顺序不能反）",
            Index(panel, "NotificationCenter.TaskCompleted()") < Index(panel, "_chatAgent?.Notify(prompt)"),
            "反过来：模型慢或失败时，用户什么感觉都没有，还以为任务没跑完");

        // ── ⑥ 出声:走系统声音方案,且能关 ────────────────────────────────────
        Check("B16 用 MessageBeep（跟随系统声音方案），不自己塞 wav",
            notify.Contains("MessageBeep") && notify.Contains("MB_ICONASTERISK"),
            "自己播 wav 等于绕过用户已经设过的静音/提示音偏好");

        Check("B17 音效可以关（文件或环境变量）",
            notify.Contains("notification.txt") && notify.Contains("TESTSTUDIO_NO_SOUND"),
            "会自己响又关不掉的应用，用户会去关系统音量——之后所有提示一起失效");

        // ── ⑦ 工具:只读,免审批,已收录进路由 ────────────────────────────────
        Check("B18 SearchFiles 是只读工具，**不包**审批",
            factory.Contains("new Agent.Tools.SearchTools(")
            && !factory.Contains("ApprovalRequiredAIFunction(new Agent.Tools.SearchTools")
            && !factory.Contains("new ApprovalRequiredAIFunction(\r\n                AIFunctionFactory.Create(BuiltinTools.SearchFiles)"),
            "搜索是最高频的只读动作，每次弹窗会把交互磨死；后台跑一个「审批过一次、实际跑了十条」更危险");

        Check("B19 两个工具都进了路由目录（否则走「不认识一律常挂」）",
            routing.Contains("\"SearchFiles\"") && routing.Contains("\"CheckBackgroundJob\""),
            "漏收录 ⇒ 每轮全量发 schema，且 verify-tool-routing-coverage 会红");

        // ★ 2026-11-17 定版:搜索改为**常驻内置 + 同步**(用户明确要求:不用勾选,不用后台).
        //   后台任务设施仍在(服务/收件箱/叫醒),只是不再由搜索触发.
        Check("B20 搜索工具常驻且同步（不用勾选、不用后台）",
            routing.Contains("\"SearchFiles\"") && !tools.Contains("bool background")
            && tools.Contains("SyncTimeoutSeconds"),
            "又回到「要勾选 / 要后台」 ⇒ 模型搜文件时要么没工具、要么整轮挂着等通知");

        Check("B21 没有 rg 时回退，且如实说明结果可能不全",
            tools.Contains("ResolveRg()") && tools.Contains("回退到进程内扫描") && tools.Contains("结果可能不全"),
            "静默返回「没命中」会让模型断言「不存在」，而其实只是没搜到");

        Check("B22 rg 解析链不只靠 PATH",
            tools.Contains("TESTSTUDIO_RG") && tools.Contains(".hyy") && tools.Contains("AppContext.BaseDirectory"),
            "产品由 explorer 启动时继承的是桌面会话环境变量，用户在终端里加的 PATH 它看不到");

        // ── ⑧ 重启后的第三态 ──────────────────────────────────────────────────
        Check("B23 重启把「运行中」标成 Interrupted（既非成功也非失败）",
            jobSvc.Contains("BackgroundJobState.Interrupted") && jobSvc.Contains("结果未知"),
            "当成成功会相信一份不存在的结果；当成失败会重跑一次可能有副作用的活");

        Check("B24 索引落盘，且 Find 会补加载（新进程也能查上次的任务）",
            jobSvc.Contains("EnsureLoadedAll") && jobSvc.Contains("index.json")
            && jobSvc.Contains("File.Move(tmp, path, overwrite: true)"),
            "半份索引比没有索引更难查：原子替换不可省");

        // ── ⑨ 队列项来源标记 ──────────────────────────────────────────────────
        Check("B25 队列项能区分「用户打的」与「系统排的」",
            queued.Contains("bool IsNotice") && panel.Contains("IsNotice = true")
            && panel.Contains("if (!asNotice)"),
            "没有这个标记，系统消息只能靠文案猜——猜错就把用户没说过的话显示成他说的");

        Check("B26 收件箱与会话隔离（别的会话的通知不会跑到这里）",
            inbox.Contains("__default__") && inbox.Contains("Key(string? sessionId)")
            && jobSvc.Contains("Path.GetInvalidFileNameChars"),
            "会话 id 直接当文件名会踩非法字符；不分区则 B 会话的 agent 会汇报一件与它无关的事");

        Check("B27 叫醒投递后要 ack，且通知 id 就是 jobId",
            jobSvc.Contains("id: job.Id") && panel.Contains("AckDeliveredNotice(e.JobId)")
            && panel.Contains("AgentNoticeInbox.MarkRead(CurrentSessionId, [jobId])"),
            "不 ack ⇒ 下一轮开头补投再来一遍同一件事，用户看到两次汇报");

        Check("B28 后台搜索用真实 rg（端到端测试只在装了 rg 时跑）",
            Read("Tests/StudioTest/SearchToolsTests.cs").Contains("RealRg_FindsContent_WhenInstalled"),
            "只有回退路径被测到时，rg 的参数/JSON 字段名写错永远不会现形");

        // ── ⑩ 2026-11-17 并发与边界(都由"静默失效"型 bug 换来) ────────────
        var saveStart = Index(jobSvc, "private void SaveIndex(");
        var saveBody = saveStart > 0 ? jobSvc[saveStart..] : "";
        var loadAt = saveBody.IndexOf("EnsureLoadedByDir(dir)", StringComparison.Ordinal);
        var snapshotAt = saveBody.IndexOf("_jobs.Values", StringComparison.Ordinal);

        Check("B29 写索引前先并入历史（新进程第一次写会把老索引整份冲掉）",
            loadAt > 0 && snapshotAt > loadAt,
            "新进程的 _jobs 里只有刚建的那条：不先加载就写盘，等于把历史任务从索引里删掉");

        Check("B30 索引写盘的 tmp 名字唯一（并发两个作业同时收尾会互相覆盖）",
            jobSvc.Contains("var tmp = path + \".\" + Guid.NewGuid().ToString(\"N\")[..8] + \".tmp\";"),
            "固定 tmp 名 + 并发 WriteAllText ⇒ File.Move 抛异常被 catch 吞掉 ⇒ 状态更新静默丢失");

        Check("B31 后台搜索的同步路径接工具取消令牌",
            tools.Contains("CancellationToken cancellationToken = default")
            && tools.Contains("maxHits, SyncTimeoutSeconds, cancellationToken"),
            "写死 None ⇒ 用户点停止后搜索还要跑满 45 秒，界面表现为「停止没反应」");

        Check("B32 文件名模式的用户 glob 是过滤而不是并集",
            tools.Contains("MatchesGlobsRel")
            && !tools.Contains("[.. globs, $\"*{pattern}*\"]"),
            "rg 的多个 --glob 是并集：`*.md` + `*report*` 会把所有 md 都带进来，过滤形同虚设");

        Check("B33 目录解析失败不回落到工作区",
            !tools.Contains("catch { return BuiltinTools.WorkspaceRoot; }"),
            "静默改搜别处 ⇒ 模型得到「那里没有这个文件」，而它压根没被搜过");

        // ── ⑪ 2026-11-17 异步委派完成也要叫醒(与后台作业同一条链)────────────
        var subHost = CodeOnly(Read("src/Agent/Services/SubAgentHost.cs"));
        var subTools = CodeOnly(Read("src/Agent/Tools/SubAgentTools.cs"));
        var events = CodeOnly(Read("src/Core/Events/AppEvents.cs"));
        var snapModel = CodeOnly(Read("src/Core/Models/SubAgentTaskSnapshot.cs"));

        Check("B34 只有异步委派置 notifyOnFinish（同步当场返回，再叫醒=汇报两遍）",
            Count(subTools, "notifyOnFinish: true") == 1
            && Index(subTools, "notifyOnFinish: true") > Index(subTools, "public string StartSubAgent"),
            "两条路径都置 true ⇒ 每次同步委派完成都白烧一次模型调用；都不置 ⇒ 异步跑完没人汇报");

        Check("B35 FinishTask 先落结果文件再投通知",
            Index(subHost, "var resultPath = WriteResultFile(") is var iw && iw > 0
            && Index(subHost, "PostCompletionNotice(") > iw,
            "通知里带着结果路径：先投后写会给出一个读不到的路径，比不给更糟");

        Check("B36 只有成功才 wake（失败/超时/取消只让人知道）",
            subHost.Contains("wake: state == SubAgentTaskState.Succeeded"),
            "失败也叫醒 ⇒ 一次模型调用换来一句「它失败了」，而用户早就看见红字了");

        Check("B37 通知 id 就是 taskId（否则无法精确 ack）",
            subHost.Contains("id: snapshot.Id"),
            "用随机 id ⇒ 叫醒路径 ack 不掉 ⇒ 下一轮开头补投同一件事，用户看到两次汇报");

        Check("B38 同步委派不投通知",
            subHost.Contains("if (snapshot.NotifyOnFinish)"),
            "无条件投递 ⇒ 同步委派的结论在对话里出现两遍（工具返回值 + 叫醒汇报）");

        Check("B39 孙层 host 继承会话 id 与通知根目录",
            Count(subHost, "SessionIdProvider = SessionIdProvider") == 1
            && Count(subHost, "NoticesRoot = NoticesRoot") == 1,
            "漏了继承 ⇒ 孙层通知落 __default__ 分区，界面按当前会话永远读不到");

        Check("B40 结果文件与通知用同一套会话分区规则",
            subHost.Contains("AgentNoticeInbox.PartitionKey(sessionId)"),
            "各写一套清洗规则 ⇒ 同一条通知与它的结果文件落在两个目录");

        Check("B41 界面按 NotifyOnFinish 判定要不要叫醒",
            panel.Contains("e.NotifyOnFinish && e.State == SubAgentTaskState.Succeeded"),
            "只看「成功」就 wake ⇒ 同步委派也叫醒，同一件事说两遍");

        Check("B42 叫醒路径先投递后 ack",
            Index(panel, "AckDeliveredNotice(e.TaskId);") is var ia && ia > 0
            && Index(panel, "MessageQueue.Add(new QueuedMessage { Text = prompt, IsNotice = true });") > ia,
            "先 ack 后投递 ⇒ 「ack 写了、这轮崩了」时通知永久丢失");

        Check("B43 事件带上 SessionId（别把结果插进别人正在看的对话）",
            events.Contains("SubAgentTaskCompletedEvent")
            && events.Contains("string? SessionId, string AgentKey")
            && events.Contains("bool NotifyOnFinish"),
            "没有 SessionId 就无法区分「这条结果属于哪个对话」");

        Check("B44 契约测试存在且与登记表测试同 collection",
            Exists("Tests/StudioTest/SubAgentCompletionNoticeTests.cs")
            && Read("Tests/StudioTest/SubAgentCompletionNoticeTests.cs").Contains("[Collection(\"SubAgentHostRegistry\")]")
            && Read("Tests/StudioTest/SubAgentHostRegistryTests.cs").Contains("[Collection(\"SubAgentHostRegistry\")]"),
            "静态登记表是进程级的：两个测试类并行各自 Reset，会随机把对方搅乱（已实测过一次）");

        Check("B45 快照模型带 NotifyOnFinish 与 SessionId",
            snapModel.Contains("public bool NotifyOnFinish")
            && snapModel.Contains("public string? SessionId"),
            "缺字段 ⇒ 落盘再读回来就不知道这次该不该叫醒（重启后补投全部沉默）");

        // ── ⑨ 工具必须真的能到手(2026-11-17 实测:进了路由目录 ≠ 进了默认勾选)──
        var modeCatalog = CodeOnly(Read("src/ChatModule/ViewModels/ChatModeCatalog.cs"));
        Check("B46 SearchFiles 在模式默认工具集里（且不需要 CheckBackgroundJob 陪跑）",
            modeCatalog.Contains("\"SearchFiles\"") && !modeCatalog.Contains("\"CheckBackgroundJob\","),
            "只进路由目录、不进默认集 ⇒ 面板里从来没这两个工具 ⇒ 模型搜文件只能 run_shell "
            + "`Get-ChildItem -Recurse`（单次 4~16 秒、6 万字符输出、连做 9 次），会话一直「正在处理」");

        // 版本号只判下限(今后还会往上加),断言具体值会让每次加工具都要改门禁
        var versionMatch = System.Text.RegularExpressions.Regex.Match(
            modeCatalog, @"DefaultToolsVersion\s*=\s*(\d+)");
        var toolVersion = versionMatch.Success ? int.Parse(versionMatch.Groups[1].Value) : 0;

        Check("B47 默认集版本已升（老配置槽位不会永久盖住新工具）",
            toolVersion >= 3,
            $"当前 v{toolVersion}；版本不升 ⇒ 已存在的 EnabledToolsByMode 槽位永不补入新工具（GenerateTestPlan 就是这样丢的）");

        Check("B49 SearchFiles 锁进核心勾选（任何模式、任何配置都开箱可用）",
            panel.Contains("\"SearchFiles\","),
            "只进默认集不够：用户的历史勾选清单里没有它，面板就永远显示不出来");

        Check("B48 搜索工具要有「优先用它、别用 shell 递归找」的提示",
            Read("src/Agent/Providers/WorkflowHintsProvider.cs").Contains("SearchFiles"),
            "工具在手边但模型不知道优先顺序时，它照样会挑最熟的那条路（run_shell）");

        Console.WriteLine();
        Console.WriteLine($"========== 汇总: {_pass} PASS / {_fail} FAIL ==========");
        Console.WriteLine($"{_pass}/{_fail} —— 后台任务链路");
        return _fail == 0 ? 0 : 1;
    }
}
