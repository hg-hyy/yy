// ─────────────────────────────────────────────────────────────────────────────
// verify-mode-switch —— 工作模式切换的会话保持契约（2026-11-15 报障）
//
// 现象：切换「聊天 / 测试 / 自控」模式会在会话列表里凭空多出一条「新会话 …」，
//       当前对话被清空。根因：SwitchChatMode 末尾直接 NewSession()。
//
// 期望：切模式 = 换 SOP / 工具白名单 / 技能过滤，**不换会话**。
//       重建 Agent 后由 RestoreSessionAsync(CurrentSessionId) 把当前会话的历史与
//       AI 记忆恢复进新 Agent（RebuildAgent 本来就是这么做的）。
//
// ★ 判前一律 CodeOnly()：源码里有大段解释性注释，注释里出现的旧形状会误判命中。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;

namespace VerifyModeSwitch;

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

    /// <summary>逐行去注释（不整段正则吃块注释 —— 会一路吞到下一个 */ 让断言静默失真）。</summary>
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

    /// <summary>取两个代码锚点之间的方法体；缺锚点返回空串（判据会自动红）。</summary>
    private static string Slice(string src, string from, string to)
    {
        int a = src.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = src.IndexOf(to, a + from.Length, StringComparison.Ordinal);
        return b < 0 ? src[a..] : src[a..b];
    }

    private static void Main()
    {
        Console.WriteLine("===== verify-mode-switch：切模式不新建会话 =====");

        const string vmRel = "src/ChatModule/ViewModels/ChatPanelViewModel.cs";
        var vm = CodeOnly(Read(vmRel));
        var body = Slice(vm, "private void SwitchChatMode(ChatMode next)", "private static string ModeSwitchMessage");
        var notice = Slice(vm, "private static string ModeSwitchMessage", "private async Task InitializeTools()");
        var rebuild = Slice(vm, "private async void RebuildAgent(string reason", "private void OnSteerApplied(string text)");

        Check("M0  能定位 SwitchChatMode / ModeSwitchMessage / RebuildAgent 三个代码段",
            body.Length > 0 && notice.Length > 0 && rebuild.Length > 0,
            $"body={body.Length} notice={notice.Length} rebuild={rebuild.Length}");

        // ── 核心：切模式绝不新建 / 重置会话 ────────────────────────────────
        Check("M1  SwitchChatMode 不调用 NewSession()", !body.Contains("NewSession("),
            "切模式又开了新会话（2026-11-15 报障根因）");

        string[] newSessionShapes =
        [
            "Messages.Clear()", "_sessionStore.UpsertSession", "RefreshSessionList(",
            "SetActiveSession(", "CurrentSessionId =", "_chatAgent?.ResetSession()"
        ];
        var leaked = newSessionShapes.Where(body.Contains).ToArray();
        Check("M2  SwitchChatMode 不含任何「新建会话」的形状动作", leaked.Length == 0,
            leaked.Length == 0 ? null : "残留：" + string.Join(", ", leaked));

        Check("M3  切换提示不再宣称「会话已重置」", !notice.Contains("会话已重置"),
            "文案还在说已重置，与真实行为不一致");
        Check("M4  切换提示明确说明当前会话与历史保留",
            notice.Contains("当前会话") && (notice.Contains("保留") || notice.Contains("延续")),
            "提示未说明历史保留");

        // ── 重建仍然要做，且必须恢复当前会话 ──────────────────────────────
        Check("M5  切模式仍载入该模式工具集并重建 Agent（不能因不换会话而丢掉 SOP/白名单）",
            body.Contains("LoadModeTools(next)") && body.Contains("RebuildAgent("),
            "缺 LoadModeTools 或 RebuildAgent");
        Check("M6  RebuildAgent 仍以 CurrentSessionId 恢复会话",
            rebuild.Contains("_pendingSessionRestore ?? CurrentSessionId")
            && rebuild.Contains("RestoreSessionAsync(sessionToRestore, reason)"),
            "恢复入口被改坏，切模式后模型会丢上下文");

        var restore = Slice(vm, "private async Task RestoreSessionAsync(string sessionId, string reason)",
            "public void AskAiAssistant");
        Check("M7  恢复入口仍同时恢复 AI 记忆与历史（Import + LoadHistory）",
            restore.Contains("ImportSessionAsync(header.SessionStateJson)")
            && restore.Contains("LoadHistoryAsync(dbKey)"),
            "Import / LoadHistory 缺一，保留会话但模型记忆或 UI 记录会丢");

        // ── 提示必须等恢复完成后再显示（否则被 RestoreSessionAsync 的 Messages.Clear 冲掉）──
        int restoreAt = vm.IndexOf("RestoreSessionAsync(sessionToRestore, reason)", StringComparison.Ordinal);
        int noticeAt = vm.IndexOf("AddSystemMessage(modeNotice)", StringComparison.Ordinal);
        Check("M8  模式切换提示在会话恢复之后才发（避免被历史重建清掉）",
            restoreAt > 0 && noticeAt > restoreAt
            && vm.Contains("_pendingModeSwitchNotice") && vm.Contains("_pendingModeSwitchNotice = null;")
            && rebuild.Contains("AddSystemMessage(modeNotice)"),
            $"restoreAt={restoreAt} noticeAt={noticeAt}（需有 pending 字段并在 RebuildAgent 的 finally 消费）");

        // ── 边界与其它入口不能被顺手改坏 ──────────────────────────────────
        var setter = Slice(vm, "public ChatModeOption? SelectedChatModeOption", "public string ChatModeName");
        Check("M9  任务进行中仍禁止切模式（IsSending 守卫）", setter.Contains("IsSending"),
            "发送中切模式会把正在跑的一轮挂到新 Agent 上");
        Check("M10 「新建会话」按钮与启动路径仍然存在（修的是切模式，不是删功能）",
            vm.Contains("NewSessionCommand = new DelegateCommand(NewSession)")
            && vm.Contains("private void NewSession()"),
            "NewSession 被误删");
        Check("M11 切模式仍持久化模式与工具勾选",
            body.Contains("_storageService.SaveToolConfig()") || body.Contains("SaveCurrentModeTools()"),
            "配置没落盘，重启后模式会跳回去");

        // ── 挂起的会话恢复值不能把「保留当前会话」带偏 ────────────────────
        // SwitchSession 写入 _pendingSessionRestore 后由 LoadSessionAsync 消费，但不清空；
        // 只有 RebuildAgent 会清。若用户「切会话 → 新建会话 → 切模式」，
        // RebuildAgent 会优先恢复那个残留的旧 sessionId，等于又跳回旧会话。
        var newSession = Slice(vm, "private void NewSession()", "private async void OnRenameSession");
        Check("M12 切模式显式清掉挂起的会话恢复值（保证恢复的就是当前会话）",
            body.Contains("_pendingSessionRestore = null;"),
            "残留值会让 RebuildAgent 恢复到上次切换过的会话");
        Check("M13 NewSession 同样清掉挂起值（新建会话后切模式不跳回旧会话）",
            newSession.Length > 0 && newSession.Contains("_pendingSessionRestore = null;"),
            "新建会话未清挂起值，后续任意一次 Agent 重建都会恢复错会话");

        // ── 铁律：套件不在总入口里 = 没写 ────────────────────────────────
        var all = Read("src/ChatModule/tools/verify-all.sh");
        var core = Slice(all, "CORE=(", ")");
        Check("M14 本套件在 verify-all.sh 的 CORE 默认门禁里", core.Contains("verify-mode-switch"),
            "没进总入口，改完没人看得住");

        Console.WriteLine($"汇总: {_pass} PASS / {_fail} FAIL");
        Environment.ExitCode = _fail == 0 ? 0 : 1;
    }
}
