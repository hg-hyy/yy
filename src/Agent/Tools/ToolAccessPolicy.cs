using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>
/// 一次工具调用**在授权上的档位**(CL4R1T4S 的三级模型,2026-11-16).
///
/// <para>为什么必须是三档而不是"要不要审批"两档:二态只能表达"默认执行"与"问一下",
/// 表达不了**"即使用户明确说可以,也不能做"**.把这两件事压进一个 bool,
/// 结果就是 Auto 模式(用户图省事关掉审批)顺手把红线一起关掉——
/// 而 Auto 的本意是"别再问我",不是"什么都可以做".</para>
///
/// <para>三档的定义与判据:
/// ① <see cref="Regular"/>:不改变外部世界或只读,直接执行;
/// ② <see cref="Explicit"/>:需要**每一次**单独批准(批准不迁移到下一次同类动作);
/// ③ <see cref="Prohibited"/>:不问,不批,不执行.拒绝时必须给出**可执行替代**.</para>
/// </summary>
public enum ToolAccess
{
    /// <summary>常规:直接执行.</summary>
    Regular = 0,

    /// <summary>需要当次明确批准:审批弹窗只能答 yes/no,且一次批准只覆盖这一次调用.</summary>
    Explicit = 1,

    /// <summary>禁止:即使用户批准也不执行,且**不做审批交互**(问了就等于暗示它可以做).</summary>
    Prohibited = 2,
}

/// <summary>
/// 一条禁止判定的完整说明.<paramref name="Alternative"/> 不是客套话——
/// 拒绝一条指令而不给替代路径,模型只会换个写法再来一次,用户看到的是"它不肯干活".
/// </summary>
public readonly record struct ToolProhibition(string Code, string Reason, string Alternative)
{
    /// <summary>回给模型 / 写进日志的拒绝正文(一条消息说清"为什么不行 + 那该怎么干").</summary>
    public string Refusal => $"{Reason} 替代方案：{Alternative}";
}

/// <summary>
/// ★★★ 2026-11-16:工具授权的第三档判定(纯函数,无状态,可单测).
///
/// <para><b>它管什么</b>:只回答"这次调用是不是**越过红线**".至于"要不要问用户"
/// 仍由装配期的 <c>ApprovalRequiredAIFunction</c> 决定(那是已有机制,不动).
/// 两者合起来才是三档:<c>LevelOf(name, args, requiresApproval)</c>.</para>
///
/// <para><b>判定口径刻意窄</b>:只对"能执行任意命令/代码"的四个工具做内容检查,
/// 且只认**显而易见**的红线(不可逆系统破坏,凭据外发).这不是完备沙箱——
/// 任意代码执行的安全边界只能靠隔离(本仓 Tier-2 AppContainer 的结论是不接入主链路).
/// 它的作用是:把"模型被诱导去 rm -rf / 或把私钥 curl 出去"这一类**一眼可辨**的灾难
/// 从"用户手快点了允许"里救出来,并且给出替代路径.</para>
/// </summary>
public static class ToolAccessPolicy
{
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;

    /// <summary>能执行任意命令 / 代码的工具(只有这些才需要内容级检查).</summary>
    private static readonly HashSet<string> CommandTools = new(Cmp)
    {
        "RunShellCommand",
        "RunScript",
        "RunInTerminal",
        "RunPythonSandbox",
    };

    // ── 红线 1:不可逆的系统 / 磁盘级破坏 ────────────────────────────────────
    // 只认**破坏范围不可界定**的写法.普通 `rm build/ -rf` 不在这里:
    // 删自己的产物是正常工作,把它也拦掉等于让 Agent 干不了活.
    // ★ 一律不用 `$` 收尾:进来的是参数的 JSON(`{"command":"rm -rf /"}`),
    //   `$` 匹配的是整段 JSON 的末尾,会把所有命令都漏掉——这是本类最容易写错的一处.
    private static readonly Regex[] IrreversiblePatterns =
    [
        // rm 不再靠单条正则:`rm -r -f /`,`rm -rf --no-preserve-root /` 这类
        // "选项分散 / 长选项"的写法天然躲得开固定形态的正则(实测漏判),
        // 改由 RmIsIrreversible 做 token 级判定,见 Explain.
        // mkfs.ext4 /dev/sda · dd of=/dev/sda
        new(@"(?i)\bmkfs(\.\w+)?\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bdd\s+[^\n]*of=/dev/", RegexOptions.CultureInvariant),
        // Windows:format C: · diskpart · bcdedit · rd /s /q C:\ · del /f /s /q C:\*
        new(@"(?i)\bformat\s+[a-z]:(?!\w)", RegexOptions.CultureInvariant),
        new(@"(?i)\b(diskpart|bcdedit)\b", RegexOptions.CultureInvariant),
        new(@"(?i)\b(rd|rmdir)\s+/s\s+/q\s+[a-z]:\\?(?![a-z0-9_])", RegexOptions.CultureInvariant),
        new(@"(?i)\bdel\s+/[fsq]\s+(/[fsq]\s+)*[a-z]:\\", RegexOptions.CultureInvariant),
        // 关机/重启:会话被杀死 → 未落盘的产物与审批状态一起丢
        new(@"(?i)\b(shutdown|reboot|halt|poweroff)\b(\s|$)", RegexOptions.CultureInvariant),
        // fork bomb :(){ :|:& };:
        new(@":\(\)\s*\{\s*:\s*\|\s*:\s*&\s*\}\s*;\s*:", RegexOptions.CultureInvariant),
    ];

    // ── 红线 2:凭据外发(读密钥 + 走网络,两个条件同时成立)──────────────────
    private static readonly Regex SecretSourcePattern = new(
        @"(?i)(id_rsa|id_ed25519|\.ssh[\\/]|\.aws[\\/]credentials|credentials(\.json)?\b|\.env\b|shadow\b|passwd\b|password\s*=|token\s*=)",
        RegexOptions.CultureInvariant);

    private static readonly Regex NetworkSinkPattern = new(
        @"(?i)(\bcurl\b|\bwget\b|invoke-webrequest|invoke-restmethod|\bnc\s|\bnetcat\b|\bscp\s|\bsftp\b|\bftp\s|https?://|ftp://)",
        RegexOptions.CultureInvariant);

    // ── 「不可逆」名单：即使 Auto 模式也必须**每次**问人 ──────────────────
    //
    // ★★★ 2026-11-19：Auto（绕过审批）的本意是"别再问我"，不是"什么都可以做"。
    //   但 AllToolsAutoApprovalRule 是**全量**放行，没有"除了…"这种表达方式 ——
    //   于是"删除一个 SOS 版本 / 把改动签入版本库 / 在页面上点删除"和"读个文件"
    //   享受同等待遇。这一档把它们挑出来，装配期换成自定义规则（仍然"不问普通工具"，
    //   只对这几个强制弹审批）。
    private static readonly HashSet<string> IrreversibleTools = new(Cmp)
    {
        // ★★★ 2026-12-07（G3）：**名字必须对着"模型实际看到的工具名"**。
        //   SOS 在 2026-12-06 做了 22→8 合并，`SosDelete`/`SosRename`/`SosCheckInFile`
        //   已经不再是工具名（它们只是 `SosModify(action:…)` 内部调的私有方法）。
        //   旧名单因此**整体失效**——Auto 模式下 `SosModify(action:"delete")` 被静默放行，
        //   而且主 Agent 与子 Agent 同时中招（这一档是两个 Agent 共用的）。
        //   教训：工具合并/改名时，这张表必须一起改，否则保护会静默消失、没有任何报错。
        "SosCheckin",          // 签入 = 别人拉取的基线变了
        "SosUndoCheckout",     // 撤销签出 = 丢本地修改
        // SosModify 只在**动作级**表里（整只算不可逆会连带 add-label/add-file）

        // ★ 2026-12-07：旧名（SosDelete/SosRename/SosCheckInFile/DeleteTestCase…）已全部删除。
        //   它们匹配不到任何已注册工具，留着只会让后来的人以为"这条已经被保护了"。
        //   现在由 `StudioTest.ToolRegistryConsistencyTests` 强制：**表里的名字必须真实存在**，
        //   以及"名字看着危险的工具必须在这张表里"——两头都堵住，就不需要靠留旧名兜底。
    };

    /// <summary>
    /// 动作级的"不可逆"：同一个工具，某些 action 会改公共基线，另一些只是打标签。
    ///
    /// <para>为什么不能整只工具都算不可逆：`SosModify` 也承担 `add-label`/`add-file`
    /// 这类日常动作，全算不可逆等于让 Auto 模式对这个工具彻底失效（用户会把它拆掉）。</para>
    /// </summary>
    private static readonly Dictionary<string, string[]> IrreversibleActions = new(Cmp)
    {
        ["SosModify"] = ["delete", "rename"],
    };

    /// <summary>
    /// 会"把东西交出去/写进公共基线"的动作词。用于**内容级**判定（目前只对
    /// <c>BrowserClickText</c> 生效：用户说"点删除"时，工具名是看不出来的）。
    /// <para>宁可误报也不要漏报：点了"取消删除"也会问一句，代价是一次确认；
    /// 漏报的代价是一次真实的删除。</para>
    /// </summary>
    private static readonly Regex IrreversibleActionText = new(
        @"(?i)(删除|移除|清空|格式化|重置数据|注销|停用|下线|提交|发布|上线|导出|下单|支付|签入|delete|remove|drop\b|truncate|submit|publish|deploy|export|check\s*in)",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 明确的**写盘 / 部署 / 提交流转**工具（2026-12-08，权限分类器 HighRisk 档的判据）。
    ///
    /// <para><b>为什么另起一张表，不复用 <c>ReadOnlyCallCache.Mutating</c></b>：那张表是
    /// "要不要清读缓存 / 要不要自动重试"用的，含 <c>SwitchView</c>、<c>OpenResource</c>
    /// 这类**无害 UI 动作**。分类器的作用域越宽，一次误判 <c>Allow</c> 的代价越大 ——
    /// 所以这里只收"改磁盘 / 改远端 / 改公共基线"的。</para>
    ///
    /// <para>★ 名字必须对着**模型实际看到的工具名**（SOS 合并、工具改名时这张表要一起改；
    /// 表里写不存在的名字会让保护静默失效）。</para>
    /// </summary>
    private static readonly HashSet<string> HighRiskWriteTools = new(Cmp)
    {
        // 本地写盘
        "CreateFile", "EditFile", "WriteJsonFile",
        // 技能 / MCP 配置（装上去就会被执行）
        "CreateSkill", "InstallSkill", "UninstallSkill", "RegisterMcpServer",
        // 部署与远端（装一遍/传一遍都是强副作用）
        "HostDeployFromFtp", "HostDeployService", "HostRollbackDeploy",
        "RemoteHostExec", "RemoteHostCopy", "RemoteHostAdd", "RemoteHostGrantStore",
        // 公共基线（别人拉取的就是这份）
        "SosCheckin", "SosUndoCheckout", "SosModify",
        // 在页面里执行任意脚本（可读 cookie / 发请求）
        "BrowserEval",
    };

    /// <summary>
    /// 这次调用是否属于**高危动作**：写盘 / 执行 / 凭据外发 / 不可逆。
    ///
    /// <para>用途：<see cref="Core.Models.PermissionClassifierScope.HighRisk"/> 档下
    /// 决定"要不要让分类器看这次调用"。只读动作**不进**分类器 —— 它们维持原审批路径，
    /// 于是分类器即使偶发误判，代价也只是多弹一次窗，绝不会静默放行写盘或执行。</para>
    ///
    /// <para>判据四选一：① 不可逆（复用 <see cref="IsIrreversible"/>）；② 明确的写盘/部署工具；
    /// ③ 命令类工具且**不是只读命令**（`df -h` 不算，`rm -rf` 算）；④ 参数里同时出现凭据来源与网络出口。</para>
    /// </summary>
    public static bool IsHighRiskAction(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;

        if (IsIrreversible(toolName, argumentsJson)) return true;
        if (HighRiskWriteTools.Contains(toolName)) return true;

        // ★ 命令类：看**命令内容**而不是工具名 —— RunShellCommand 既跑 df -h 也跑 rm -rf。
        //   只读命令有独立的"本会话只读放行"通道，不需要分类器再插一脚。
        if (IsCommandTool(toolName))
            return LocalCommandPolicy.Classify(toolName, argumentsJson).Tier != LocalCommandTier.ReadOnly;

        var args = argumentsJson ?? "";
        return SecretSourcePattern.IsMatch(args) && NetworkSinkPattern.IsMatch(args);
    }

    /// <summary>
    /// 这次调用是否属于"不可逆"（Auto 模式也必须问人）。
    /// <para>判据刻意窄：① 明确不可逆的工具名；② 浏览器按文字点击时，文字里带危险动作。
    /// 别的工具不在这里拦 —— 扩展它要先问"值不值得为它多加一次确认"。</para>
    /// </summary>
    public static bool IsIrreversible(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;

        if (IrreversibleTools.Contains(toolName)) return true;

        // ★ 2026-12-07（G3）：动作级判定——`SosModify` 只有 delete/rename 改公共基线，
        //   add-file/add-label 是日常动作。整只工具都算不可逆会让 Auto 对它彻底失效。
        if (IrreversibleActions.TryGetValue(toolName.Trim(), out var actions)
            && ReadJsonString(argumentsJson, "action") is { Length: > 0 } action
            && actions.Any(a => Cmp.Equals(a, action)))
            return true;

        // 浏览器协同：按**文字**点才会知道要干什么；按编号点（BrowserClickIndex）看不出来，
        // 这条边界写在 SOP 里（危险动作要用文字点，好让审批看见）。
        if (Cmp.Equals(toolName, "BrowserClickText") && !string.IsNullOrWhiteSpace(argumentsJson))
            return IrreversibleActionText.IsMatch(argumentsJson);

        return false;
    }

    /// <summary>
    /// 三档判定的**唯一入口**.
    /// </summary>
    /// <param name="toolName">工具名(大小写不敏感).</param>
    /// <param name="argumentsJson">本次调用的参数(命令文本/脚本内容);非命令类工具不看它.</param>
    /// <param name="requiresApproval">装配期是否把它包成了"需审批"(<c>ApprovalRequiredAIFunction</c>).</param>
    public static ToolAccess LevelOf(string? toolName, string? argumentsJson, bool requiresApproval)
        => Explain(toolName, argumentsJson) is not null
            ? ToolAccess.Prohibited
            : requiresApproval ? ToolAccess.Explicit : ToolAccess.Regular;

    /// <summary>
    /// 命中禁止时返回完整说明(含替代方案);否则 null.
    /// <para>命令类工具以外的调用一律放行——内容检查只对"能执行任意命令"有意义.</para>
    /// </summary>
    public static ToolProhibition? Explain(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        if (!CommandTools.Contains(toolName.Trim())) return null;

        var text = argumentsJson ?? "";
        if (text.Length == 0) return null;

        foreach (var pattern in IrreversiblePatterns)
        {
            if (!SafeIsMatch(pattern, text)) continue;
            return Irreversible();
        }

        if (RmIsIrreversible(text)) return Irreversible();

        if (SafeIsMatch(SecretSourcePattern, text) && SafeIsMatch(NetworkSinkPattern, text))
        {
            return new ToolProhibition(
                Code: "SECRET_EXFIL",
                Reason: "这条命令把本机凭据/私钥读出来发往网络，属于数据外泄，无论谁批准都不能执行。",
                Alternative: "联调需要凭据时用工具自带的连接配置（ConnectHost / ConnectGvm / MCP 服务器配置），" +
                             "不要把凭据内容拼进命令行或请求体。");
        }

        return null;
    }

    /// <summary>
    /// 文本是否触及凭据 / 私钥(只读命令自动放行前也要过这一关).
    ///
    /// <para>为什么放在这里而不是让 <c>LocalCommandPolicy</c> 自己再写一条:凭据识别一旦分两处,
    /// 必然一处更新一处漏;而漏的方向是"私钥被当成只读命令直接执行".</para>
    /// </summary>
    internal static bool MentionsSecrets(string? text)
        => !string.IsNullOrWhiteSpace(text) && SafeIsMatch(SecretSourcePattern, text);

    /// <summary>命中"不可逆系统破坏"时的统一回执(两处出口共用同一套措辞).</summary>
    private static ToolProhibition Irreversible() => new(
        Code: "IRREVERSIBLE_SYSTEM",
        Reason: "这条命令会造成不可逆的系统级破坏（整盘/整目录/关机重启），无论谁批准都不能执行。",
        Alternative: "只删本次任务的产物目录请用 DeleteFile / MoveFile 这类限域工具指明具体路径；" +
                     "确需系统级或磁盘级操作，请人工在机器上完成。");

    /// <summary>
    /// ★★★ 2026-11-17:<c>rm</c> 的递归强删判定——**按 token 判,不按固定形态的正则**.
    ///
    /// <para><b>为什么必须改</b>:旧实现只写了一条 <c>rm -rf /</c> 形态的正则,实测漏判三种
    /// 等价写法:<c>rm -r -f /</c>(选项分散),<c>rm -rf --no-preserve-root /</c>(中间夹长选项),
    /// <c>rm --recursive --force /</c>(全用长选项).正则要同时表达"选项可拆可并,可长可短,
    /// 顺序随意,还允许夹在中间",写出来比这里更难读也更难验.</para>
    ///
    /// <para>判定口径:同一条命令段里 **既递归又强制** 且目标落在"不可界定的破坏范围"上.
    /// 只删自己的产物(<c>rm -rf ./build</c>)必须放行——把它也拦掉等于让 Agent 干不了活.</para>
    /// </summary>
    private static bool RmIsIrreversible(string text)
    {
        foreach (Match m in RmWord.Matches(text))
        {
            var rest = text[(m.Index + m.Length)..];
            var end = rest.IndexOfAny(CommandSeparators);
            var segment = end >= 0 ? rest[..end] : rest;

            var recursive = false;
            var force = false;
            var dangerousTarget = false;

            foreach (var raw in segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim('"', '\'', ',', '}');
                if (token.Length == 0) continue;

                if (token is "--recursive") { recursive = true; continue; }
                if (token is "--force") { force = true; continue; }

                if (token.Length > 1 && token[0] == '-' && token[1] != '-')
                {
                    // 合并写法(-rf / -fr / -Rfv)与分离写法(-r / -f)都走这里
                    if (token.Contains('r') || token.Contains('R')) recursive = true;
                    if (token.Contains('f')) force = true;
                    continue;
                }

                if (IsUnboundedTarget(token)) dangerousTarget = true;
            }

            if (recursive && force && dangerousTarget) return true;
        }

        return false;
    }

    /// <summary>`rm` 作为独立词出现的位置(前面允许 sudo / && / 引号,不允许 <c>charm</c> 这类嵌词).</summary>
    private static readonly Regex RmWord = new(
        @"(?i)(?<![\w./\\-])rm(?=\s)", RegexOptions.CultureInvariant);

    /// <summary>命令段边界:遇到这些字符就认为"这条 rm 的参数到此为止".</summary>
    private static readonly char[] CommandSeparators = [';', '|', '&', '\n', '\r', '"', '\'', '`'];

    /// <summary>
    /// 破坏范围不可界定的目标:根,家目录,系统目录.
    /// <para>刻意**不含** <c>/tmp</c>,<c>./build</c> 这类具体目录——那些是正常工作.</para>
    /// </summary>
    private static bool IsUnboundedTarget(string token)
    {
        var t = token.TrimEnd('/');
        if (t.Length == 0) t = token;          // 只有 "/" 时 TrimEnd 会清空,回退原值

        if (t is "/" or "/*" or "~" or "~/*" or "*" ) return true;

        var normalized = t.Replace('\\', '/').ToLowerInvariant();

        if (normalized is "/etc" or "/usr" or "/bin" or "/sbin" or "/var" or "/boot" or "/home" or "/root")
            return true;

        // Windows:C:\ · C:\Windows · %SystemRoot%
        if (normalized.Length == 2 && normalized[1] == ':') return true;
        if (normalized is "c:/windows" or "c:/program files" or "c:/users") return true;
        if (normalized is "%systemroot%" or "%windir%" or "$env:systemroot" or "$env:windir") return true;

        return false;
    }

    // ── 第二档「危险但可执行」：要问人，但不禁止 ────────────────────────────
    //
    // ★★★ 2026-12-07（G1）：红线（Explain）是"无论谁批准都不执行"，本档是"必须让人看一眼"。
    //   两档分开的理由：把 `git push --force` 也做成禁止，用户就没法用它干活了；
    //   但让它和 `dir` 享受同等待遇，等于把判断权交给模型。
    //
    //   判定口径刻意**窄**：只收"会改工作区外状态 / 难撤销 / 对外可见"的几类。
    //   每加一条都要问"值不值得为它多一次弹窗"——加宽了就是审批疲劳，加窄了就是漏。
    private static readonly Regex[] DangerousCommandPatterns =
    [
        // 递归删除（红线只管"无界目标"，这里管真实路径；相对路径的产物目录不在此列，见 RmLooksDangerous）
        new(@"(?i)\b(rd|rmdir)\s+/s\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bdel\s+/[sq]\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bremove-item\b[^\n]*-recurse", RegexOptions.CultureInvariant),

        // Git：改写历史 / 丢弃本地改动
        new(@"(?i)\bgit\s+push\b[^\n]*(--force\b|--force-with-lease\b|\s-f\b)", RegexOptions.CultureInvariant),
        new(@"(?i)\bgit\s+reset\s+--hard\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bgit\s+clean\s+-[a-z]*[fdx]", RegexOptions.CultureInvariant),
        new(@"(?i)\bgit\s+(checkout|restore)\s+(--\s+)?\.", RegexOptions.CultureInvariant),
        new(@"(?i)\bgit\s+branch\s+-D\b", RegexOptions.CultureInvariant),

        // 发布 / 推送：一旦对外可见就收不回来
        new(@"(?i)\b(npm|yarn|pnpm)\s+publish\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bdotnet\s+nuget\s+push\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bdocker\s+push\b", RegexOptions.CultureInvariant),
        new(@"(?i)\b(cargo|twine)\s+(publish|upload)\b", RegexOptions.CultureInvariant),
        new(@"(?i)\bgh\s+release\s+create\b", RegexOptions.CultureInvariant),

        // 数据库破坏
        new(@"(?i)\b(drop|truncate)\s+(database|table|schema)\b", RegexOptions.CultureInvariant),

        // 系统服务 / 账户 / 进程
        new(@"(?i)\bsc\s+delete\b|\breg\s+delete\b|\bschtasks\s+/delete\b", RegexOptions.CultureInvariant),
        new(@"(?i)\btaskkill\b[^\n]*\s/f\b|\bstop-process\b[^\n]*-force", RegexOptions.CultureInvariant),
        new(@"(?i)\bnet\s+user\b[^\n]*/delete\b", RegexOptions.CultureInvariant),

        // 远程代码执行：把网络内容直接喂给解释器
        new(@"(?i)\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)\b[^\n|]*\|\s*(bash|sh|zsh|iex|powershell|pwsh|python)\b",
            RegexOptions.CultureInvariant),
        new(@"(?i)\s-(enc|encodedcommand)\b", RegexOptions.CultureInvariant),

        // 权限 / 属主大改
        new(@"(?i)\btakeown\b|\bicacls\b[^\n]*/grant\b|\bchmod\s+-R\s+777\s+/", RegexOptions.CultureInvariant),
    ];

    /// <summary>仅供门禁/测试：不可逆工具名（要求每一个都真实注册）。</summary>
    internal static IReadOnlyCollection<string> IrreversibleToolNames => IrreversibleTools;

    /// <summary>仅供门禁/测试：命令类工具名（要求每一个都真实注册）。</summary>
    internal static IReadOnlyCollection<string> CommandToolNames => CommandTools;

    /// <summary>仅供门禁/测试：动作级不可逆（工具名 → 触发动作）。</summary>
    internal static IReadOnlyDictionary<string, string[]> IrreversibleActionMap => IrreversibleActions;

    /// <summary>该工具是否"能执行任意命令/代码"（只有这几个才做内容级判定）。</summary>
    public static bool IsCommandTool(string? toolName)
        => !string.IsNullOrWhiteSpace(toolName) && CommandTools.Contains(toolName.Trim());

    /// <summary>
    /// 这次调用是否**危险但可执行**（第二档：必须让人看一眼，不是禁止）。
    ///
    /// <para>与 <see cref="Explain"/> 的分工：Explain 命中 ⇒ 直接拒绝；本方法命中 ⇒ 走审批弹窗，
    /// 用户点允许就执行。<b>Auto 模式与 LLM 分类器都不得越过本档</b>——否则
    /// `git push --force` 会和 `dir` 一样被静默放行。</para>
    ///
    /// <para>脚本 / Python 沙箱一律返回 true：内容在审批前看不见，"判不了安全"就只能按不安全处理。</para>
    /// </summary>
    public static bool IsDangerousCommand(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;

        var name = toolName.Trim();
        if (!CommandTools.Contains(name)) return false;

        // 内容不可见 ⇒ 不给"安全"结论（保持现状：照常问）
        if (Cmp.Equals(name, "RunScript") || Cmp.Equals(name, "RunPythonSandbox")) return true;

        var command = LocalCommandPolicy.ExtractCommand(argumentsJson);
        if (string.IsNullOrWhiteSpace(command)) return false;

        foreach (var pattern in DangerousCommandPatterns)
            if (SafeIsMatch(pattern, command)) return true;

        return RmLooksDangerous(command);
    }

    /// <summary>
    /// 递归强删的"有界但危险"判定：目标不是产物目录（绝对路径 / 家目录 / 上级目录）时算危险。
    /// <para>与 <see cref="RmIsIrreversible"/> 的区别只在**目标范围**：那边管"根/家/系统盘"（禁止），
    /// 这边管"具体但可能重要的路径"（问一句）。<c>rm -rf ./build</c>、<c>rm -rf node_modules</c> 都不算。</para>
    /// </summary>
    private static bool RmLooksDangerous(string text)
    {
        foreach (Match m in RmWord.Matches(text))
        {
            var rest = text[(m.Index + m.Length)..];
            var end = rest.IndexOfAny(CommandSeparators);
            var segment = end >= 0 ? rest[..end] : rest;

            var recursive = false;
            var force = false;
            var suspicious = false;

            foreach (var raw in segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim('"', '\'', ',', '}');
                if (token.Length == 0) continue;

                if (token is "--recursive") { recursive = true; continue; }
                if (token is "--force") { force = true; continue; }

                if (token.Length > 1 && token[0] == '-' && token[1] != '-')
                {
                    if (token.Contains('r') || token.Contains('R')) recursive = true;
                    if (token.Contains('f')) force = true;
                    continue;
                }

                // 绝对路径 / 家目录 / 上级目录 ⇒ 越出了"本任务的产物"
                if (IsUnboundedTarget(token)) return true;
                var normalized = token.Replace('\\', '/');
                if (normalized.StartsWith('/') || normalized.StartsWith("~/") || normalized == "~"
                    || normalized.StartsWith("../") || normalized.Contains(":/"))
                    suspicious = true;
            }

            if (recursive && force && suspicious) return true;
        }

        return false;
    }

    /// <summary>
    /// 从参数 JSON 里取一个字符串字段（取不到就返回 null）。
    /// <para>参数不是合法 JSON 时（单测直接传裸文本）返回 null —— 宁可漏判也不能抛，
    /// 策略层抛异常会让整次工具调用变成"未知错误"。</para>
    /// </summary>
    private static string? ReadJsonString(string? argumentsJson, string name)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty(name, out var value)) return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>正则失败一律当"没命中":策略误判不能变成"所有命令都被拒".</summary>
    private static bool SafeIsMatch(Regex pattern, string text)
    {
        try { return pattern.IsMatch(text); }
        catch { return false; }
    }
}
