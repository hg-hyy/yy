using System.Text.RegularExpressions;

namespace Tools.Services;

/// <summary>
/// 安装脚本的交互应答规则（2026-11-20 从 HostDeployService 内联 if-else 抽出）。
///
/// <para><b>为什么抽出来</b>：这些提示是"脚本说什么、我们答什么"的硬契约，埋在执行循环里
/// 既无法单测、也容易改一处漏一处。实测踩到的问题：</para>
/// <list type="number">
/// <item>密码提示只认 <c>"gaussdb 的密码:"</c> 一种写法 —— 中文冒号、英文 "Password:"、
///   提示被 PTY 折行都会漏 ⇒ 脚本一直等输入，最后被当成"3 分钟超时卡死"。</item>
/// <item><c>(0: 不备份, 1: 备份)</c> 被**写死答 0**，与「部署」页的"是否备份"开关无关 ⇒
///   用户勾了备份也不会备份。</item>
/// <item>未识别的 <c>[y/n]</c> 一律答 n，脚本 exit 0 ⇒ 状态显示"部署成功"，实际可能装了一半。</item>
/// </list>
///
/// <para>现在的口径：能识别就按配置答；识别不了就**判失败并说明**，绝不猜 y、也不谎报成功。</para>
/// </summary>
public static class InstallInteraction
{
    public enum Kind
    {
        None,
        Password,
        BackupChoice,
        KeepChoice,
        OverwriteChoice,
        DpdkChoice,
        UseOldConfig,
        UnknownConfirm,
    }

    public sealed class Decision
    {
        public Kind Kind { get; init; }
        public string? Answer { get; init; }

        /// <summary>非空 = 该提示无法安全自动应答，应判失败。</summary>
        public string? FailReason { get; init; }

        public string Log { get; init; } = "";
    }

    // 数字选择类：容忍全角/半角冒号、空格、括号差异
    private static readonly Regex BackupChoice = new(@"0\s*[:：]\s*不备份.*?1\s*[:：]\s*备份", RegexOptions.Compiled);
    private static readonly Regex KeepChoice = new(@"0\s*[:：]\s*不保留.*?1\s*[:：]\s*保留", RegexOptions.Compiled);
    private static readonly Regex OverwriteChoice = new(@"0\s*[:：]\s*(?:否|不覆盖).*?1\s*[:：]\s*(?:是|保留|覆盖)", RegexOptions.Compiled);
    private static readonly Regex DpdkChoice = new(@"0\s*[:：]\s*dpdk.*?1\s*[:：]\s*usb", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>连续询问同一密码超过这个次数就判"密码错"，不再傻等超时。</summary>
    public const int MaxPasswordPrompts = 3;

    /// <summary>
    /// 根据当前光标行决定怎么答。<paramref name="passwordPromptCount"/> 是**已答过**的次数。
    /// </summary>
    public static Decision Decide(
        string? currentLine,
        bool autoBackup,
        bool useOldConfig,
        string? dbPassword,
        int passwordPromptCount)
    {
        if (string.IsNullOrWhiteSpace(currentLine)) return new Decision { Kind = Kind.None };

        // 1) 数据库密码（最需要精确的一条）
        if (IsPasswordPrompt(currentLine))
        {
            if (string.IsNullOrEmpty(dbPassword))
                return new Decision
                {
                    Kind = Kind.Password,
                    FailReason = "安装脚本要求输入数据库密码，但「部署」配置里的数据库密码为空。"
                               + "请在部署页填写后重试（不填只会让脚本一直等输入）。",
                };

            if (passwordPromptCount >= MaxPasswordPrompts)
                return new Decision
                {
                    Kind = Kind.Password,
                    FailReason = $"数据库密码已被连续询问 {MaxPasswordPrompts} 次，疑似密码错误或数据库服务未就绪。",
                };

            return new Decision
            {
                Kind = Kind.Password,
                Answer = dbPassword,
                Log = $"发送数据库密码（第 {passwordPromptCount + 1} 次）",
            };
        }

        // 2) 备份（★ 跟随配置，不再写死 0）
        if (BackupChoice.IsMatch(currentLine))
        {
            var answer = autoBackup ? "1" : "0";
            return new Decision
            {
                Kind = Kind.BackupChoice,
                Answer = answer,
                Log = $"备份选择: {answer}（0 不备份 / 1 备份；来源：部署配置 AutoBackup={autoBackup}）",
            };
        }

        // 3) 保留 / 覆盖（保守：保留旧数据）
        if (KeepChoice.IsMatch(currentLine))
            return new Decision { Kind = Kind.KeepChoice, Answer = "1", Log = "保留旧数据: 1" };

        if (OverwriteChoice.IsMatch(currentLine))
            return new Decision { Kind = Kind.OverwriteChoice, Answer = "1", Log = "保留旧配置: 1" };

        // 4) 网卡类型（默认 DPDK，与现场常规一致）
        if (DpdkChoice.IsMatch(currentLine))
            return new Decision { Kind = Kind.DpdkChoice, Answer = "0", Log = "网卡类型: 0（DPDK）" };

        // 5) 使用旧配置
        if (currentLine.Contains("安装配置") && (currentLine.Contains("[y/n]") || currentLine.Contains("[Y/n]")))
        {
            var answer = useOldConfig ? "y" : "n";
            return new Decision { Kind = Kind.UseOldConfig, Answer = answer, Log = $"使用旧安装配置: {answer}" };
        }

        // 6) 兜底：不猜。答 n 并判失败 —— 比"答 n 却报成功"诚实。
        if (ContainsYesNoPrompt(currentLine))
            return new Decision
            {
                Kind = Kind.UnknownConfirm,
                Answer = "n",
                FailReason = "遇到未识别的确认提示，已答 n 并按失败处理（避免装一半却显示成功）。"
                           + $"提示内容：{currentLine.Trim()}",
            };

        return new Decision { Kind = Kind.None };
    }

    /// <summary>
    /// 是否是"要数据库密码"的提示。中英文、全/半角冒号、折行都算；
    /// 用「密码词 + 数据库语境」双条件，避免把 "确认密码强度" 之类误判。
    /// </summary>
    public static bool IsPasswordPrompt(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;

        var l = line.ToLowerInvariant();
        var hasPasswordWord = l.Contains("密码") || l.Contains("password") || l.Contains("passwd");
        if (!hasPasswordWord) return false;

        var hasDbContext = l.Contains("gauss") || l.Contains("数据库") || l.Contains("database")
                           || l.Contains("db") || l.Contains("请输入") || l.Contains("enter")
                           || l.Contains("input");

        return hasDbContext;
    }

    private static bool ContainsYesNoPrompt(string line)
    {
        var l = line.ToLowerInvariant().Replace(" ", "");
        return l.Contains("[y/n]") || l.Contains("(y/n)") || l.Contains("[y/n]") || l.Contains("[是/否]");
    }
}
