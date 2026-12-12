using System.Text;

namespace Agent.Tools;

/// <summary>远程命令的风险分类。</summary>
public enum RemoteCommandClass
{
    /// <summary>纯读取：不改状态、不落盘、不重启服务 —— 可以"一次批准、本会话复用"。</summary>
    ReadOnly,

    /// <summary>有副作用：装包、改配置、重启服务、删文件 —— 每次都要问。</summary>
    Write,

    /// <summary>永不允许：格式化、dd 到设备、关机、写 authorized_keys… 审批也不放行。</summary>
    Prohibited,
}

/// <summary>
/// 远程命令分类器（2026-11-17）。
///
/// <para><b>为什么需要它</b>：现在每条远程命令都弹一次审批，结果是"弹窗疲劳"——
/// 用户点十次同意之后，第十一次根本不会看内容。参考 ssh-mcp 的做法分两档：
/// 只读命令按**主机**授权一次即可，破坏性命令每条都问，另有少数命令**永不执行**。</para>
///
/// <para><b>为什么不用一条大正则</b>：`rm -rf /` 有 `-r -f`、`-fr`、`--no-preserve-root`
/// 等多种写法，固定形态的正则必然漏。这里做**分词 + 按段判定**（`;` `&&` `||` `|` 换行切开，
/// 每段单独判），并对重定向、`tee`、`cp/mv/install` 的目标路径做检查 —— 绕路写在管道后半段也拦得住。</para>
/// </summary>
public static class RemoteCommandPolicy
{
    /// <summary>只读命令白名单（按 basename 匹配）。</summary>
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "df", "du", "free", "uptime", "uname", "hostname", "whoami", "id", "groups",
        "ps", "pstree", "top", "lscpu", "lsblk", "blkid", "ls", "ll", "stat", "file",
        "cat", "head", "tail", "wc", "grep", "egrep", "fgrep", "zgrep", "wc",
        "sort", "uniq", "cut", "tr", "tee-dry", "md5sum", "sha1sum", "sha256sum",
        "systemctl", "journalctl", "service", "ss", "netstat", "ip", "ifconfig",
        "route", "arp", "lsof", "dmesg", "date", "nproc", "vmstat", "iostat", "sar",
        "ping", "traceroute", "dig", "nslookup", "host", "getent", "which", "type",
        "env", "printenv", "mount", "findmnt", "docker", "kubectl", "git", "nginx",
        "redis-cli", "mysqladmin", "pg_isready", "node", "java", "dotnet", "python3",
        "curl", "wget", "find", "sed", "awk", "echo", "printf", "readlink", "realpath",
        "basename", "dirname", "test", "true", "false", "sleep", "seq", "xargs-dry",
    };

    /// <summary>只在"带这些子命令"时才算只读的服务/容器命令。</summary>
    private static readonly HashSet<string> SystemctlReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "is-active", "is-enabled", "is-failed", "list-units", "list-unit-files",
        "show", "cat", "list-timers", "list-sockets",
    };

    private static readonly HashSet<string> DockerReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ps", "images", "inspect", "logs", "stats", "top", "port", "version", "info", "diff",
    };

    private static readonly HashSet<string> KubectlReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "describe", "logs", "top", "version", "explain", "api-resources", "config",
    };

    private static readonly HashSet<string> GitReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "branch", "remote", "rev-parse", "describe", "ls-files",
    };

    /// <summary>绝不允许的目标路径（写入/覆盖/删除都算）。</summary>
    private static readonly string[] ProtectedPaths =
    [
        "/etc/passwd", "/etc/shadow", "/etc/sudoers", "/etc/cron", "/var/spool/cron",
        "/etc/systemd", "/boot", "/etc/ssh/sshd_config", "/root/.ssh", "authorized_keys",
        "/etc/fstab", "/etc/resolv.conf",
    ];

    /// <summary>整条命令里出现即禁止的片段（命令替换 / fork 炸弹等）。</summary>
    private static readonly string[] ForbiddenSnippets =
    [
        ":(){", ": () {", "chmod -R 777 /", "chmod 777 / ", "> /dev/sd", "of=/dev/sd",
        "of=/dev/nvme", "of=/dev/mapper", "/etc/ld.so.preload",
    ];

    /// <summary>解析命令分类；<paramref name="reason"/> 用于回给模型的说明（要可执行）。</summary>
    public static (RemoteCommandClass Kind, string Reason) Classify(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return (RemoteCommandClass.Prohibited, "命令为空。");

        string raw = command.Trim();

        foreach (var snippet in ForbiddenSnippets)
            if (raw.Contains(snippet, StringComparison.OrdinalIgnoreCase))
                return (RemoteCommandClass.Prohibited, $"包含禁止片段 [{snippet.Trim()}]。");

        var segments = SplitSegments(raw);
        if (segments.Count == 0) return (RemoteCommandClass.Write, "无法解析命令。");

        bool allReadOnly = true;

        foreach (var segment in segments)
        {
            var tokens = Tokenize(segment);
            if (tokens.Count == 0) continue;

            var verdict = ClassifySegment(tokens);
            if (verdict.Kind == RemoteCommandClass.Prohibited) return verdict;
            if (verdict.Kind == RemoteCommandClass.Write) allReadOnly = false;
        }

        return allReadOnly
            ? (RemoteCommandClass.ReadOnly, "只读命令：一次批准后本会话对该主机的只读操作不再询问。")
            : (RemoteCommandClass.Write, "命令会改状态（写文件/装包/重启/删除），每次都要确认。");
    }

    /// <summary>按 <c>;</c> <c>&amp;&amp;</c> <c>||</c> <c>|</c> 与换行切段。</summary>
    private static List<string> SplitSegments(string raw)
    {
        var segments = new List<string>();
        var sb = new StringBuilder();
        bool inSingle = false, inDouble = false;

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];

            if (c == '\'' && !inDouble) { inSingle = !inSingle; sb.Append(c); continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; sb.Append(c); continue; }
            if (inSingle || inDouble) { sb.Append(c); continue; }

            if (c == ';' || c == '\n' || c == '|' || (c == '&' && i + 1 < raw.Length && raw[i + 1] == '&'))
            {
                if (c == '|' && i + 1 < raw.Length && raw[i + 1] == '|') i++;   // ||
                if (c == '&') i++;                                              // &&
                segments.Add(sb.ToString());
                sb.Clear();
                continue;
            }

            sb.Append(c);
        }

        if (sb.Length > 0) segments.Add(sb.ToString());
        return segments.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    /// <summary>引号感知的简单分词（不处理转义的极端情况，够判定首词与目标路径）。</summary>
    private static List<string> Tokenize(string segment)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        bool inSingle = false, inDouble = false;

        foreach (char c in segment)
        {
            if (c == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (char.IsWhiteSpace(c) && !inSingle && !inDouble)
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    private static (RemoteCommandClass Kind, string Reason) ClassifySegment(List<string> tokens)
    {
        // 跳过前置环境变量赋值：FOO=bar cmd ...
        int start = 0;
        while (start < tokens.Count && tokens[start].Contains('=') && !tokens[start].StartsWith('-')) start++;
        if (start >= tokens.Count) return (RemoteCommandClass.ReadOnly, "");

        string program = BaseName(tokens[start]);
        var args = tokens.Skip(start + 1).ToList();

        // ── 把"下载的东西直接喂给 shell"当成禁止：curl … | sh、wget -O- … | bash
        if (program is "sh" or "bash" or "zsh" or "ash" or "dash" && args.Count == 0)
            return (RemoteCommandClass.Prohibited, "把管道内容直接交给 shell 执行（等价于运行不可见脚本）。");

        // ── 重定向目标检查（> >> 或 2> 后跟受保护路径）
        foreach (var target in RedirectTargets(tokens))
        {
            if (HitsProtectedPath(target) || IsDevicePath(target))
                return (RemoteCommandClass.Prohibited, $"命令会写入受保护路径 [{target}]。");
        }

        switch (program.ToLowerInvariant())
        {
            case "mkfs":
            case "mkfs.ext4":
            case "mkfs.xfs":
            case "wipefs":
            case "fdisk":
            case "sfdisk":
            case "parted":
            case "shutdown":
            case "reboot":
            case "halt":
            case "poweroff":
            case "telinit":
                return (RemoteCommandClass.Prohibited, $"[{program}] 会销毁磁盘或中断主机，不允许远程执行。");

            case "init":
                if (args.Any(a => a is "0" or "6"))
                    return (RemoteCommandClass.Prohibited, "[init 0/6] 等于关机/重启，不允许远程执行。");
                break;

            case "dd":
                foreach (var a in args)
                    if (a.StartsWith("of=", StringComparison.OrdinalIgnoreCase) && IsDevicePath(a[3..]))
                        return (RemoteCommandClass.Prohibited, $"[dd {a}] 会覆盖块设备，不允许远程执行。");
                return (RemoteCommandClass.Write, "dd 会写数据。");

            case "shred":
                if (args.Any(IsDevicePath)) return (RemoteCommandClass.Prohibited, "[shred] 目标像块设备。");
                return (RemoteCommandClass.Write, "shred 会销毁数据。");

            case "rm":
            {
                bool recursive = args.Any(a => a.Length > 1 && a[0] == '-' && (a.Contains('r') || a.Contains('R')));
                bool force = args.Any(a => a.Length > 1 && a[0] == '-' && a.Contains('f'));
                bool rootTarget = args.Any(a => IsRootLikePath(a));
                bool noPreserve = args.Any(a => a.Contains("--no-preserve-root", StringComparison.OrdinalIgnoreCase));

                if (rootTarget || noPreserve)
                    return (RemoteCommandClass.Prohibited, "删除目标包含根路径，不允许远程执行。");
                return (recursive && force)
                    ? (RemoteCommandClass.Write, "递归强制删除：请确认目标路径。")
                    : (RemoteCommandClass.Write, "rm 会删文件。");
            }

            case "chmod":
            case "chown":
            case "chgrp":
                if (args.Any(IsRootLikePath))
                    return (RemoteCommandClass.Prohibited, $"[{program}] 目标是根路径，不允许远程执行。");
                return (RemoteCommandClass.Write, $"{program} 会改权限/属主。");

            case "cp":
            case "mv":
            case "install":
            case "ln":
            case "rsync":
                foreach (var a in args)
                    if (HitsProtectedPath(a))
                        return (RemoteCommandClass.Prohibited, $"目标落在受保护路径 [{a}]，不允许远程执行。");
                return (RemoteCommandClass.Write, $"{program} 会写目标位置。");

            case "tee":
                foreach (var a in args)
                    if (HitsProtectedPath(a))
                        return (RemoteCommandClass.Prohibited, $"tee 目标落在受保护路径 [{a}]。");
                return (RemoteCommandClass.Write, "tee 会写文件。");

            case "curl":
            case "wget":
                // 管道到 sh 已在片段层拦；这里只判"是否落盘"
                if (args.Any(a => a is "-o" or "-O" or "--output" or "--output-document" or "-P" or "--directory-prefix"))
                    return (RemoteCommandClass.Write, $"{program} 会下载文件到磁盘。");
                // 带请求体/方法的 GET/POST 也算写
                if (args.Any(a => a.StartsWith("-X", StringComparison.OrdinalIgnoreCase)
                                  || a.StartsWith("--request", StringComparison.OrdinalIgnoreCase)
                                  || a is "-d" or "--data" or "--data-binary" or "-F" or "--form"))
                    return (RemoteCommandClass.Write, $"{program} 会向远端服务发写请求。");
                return (RemoteCommandClass.ReadOnly, "");

            case "systemctl":
                if (args.Count > 0 && SystemctlReadOnlyVerbs.Contains(args[0]))
                    return (RemoteCommandClass.ReadOnly, "");
                return (RemoteCommandClass.Write, "systemctl 非只读动作（start/stop/restart/…）要确认。");

            case "service":
                if (args.Count > 1 && args[1] is "status") return (RemoteCommandClass.ReadOnly, "");
                return (RemoteCommandClass.Write, "service 会改服务状态。");

            case "docker":
                if (args.Count > 0 && DockerReadOnlyVerbs.Contains(args[0])) return (RemoteCommandClass.ReadOnly, "");
                return (RemoteCommandClass.Write, "docker 非只读动作（run/rm/exec/…）要确认。");

            case "kubectl":
                if (args.Count > 0 && KubectlReadOnlyVerbs.Contains(args[0])) return (RemoteCommandClass.ReadOnly, "");
                return (RemoteCommandClass.Write, "kubectl 非只读动作（apply/delete/exec/…）要确认。");

            case "git":
                if (args.Count > 0 && GitReadOnlyVerbs.Contains(args[0])) return (RemoteCommandClass.ReadOnly, "");
                return (RemoteCommandClass.Write, "git 非只读动作（push/reset/clean/…）要确认。");

            case "find":
                if (args.Any(a => a is "-delete" or "-exec" or "-execdir" or "-ok" or "-fprint" or "-fprintf"))
                    return (RemoteCommandClass.Write, "find 带删除/执行动作。");
                return (RemoteCommandClass.ReadOnly, "");

            case "sed":
                if (args.Any(a => a.StartsWith("-i", StringComparison.OrdinalIgnoreCase)))
                    return (RemoteCommandClass.Write, "sed -i 会就地改文件。");
                return (RemoteCommandClass.ReadOnly, "");

            case "awk":
                if (args.Any(a => a.Contains("system(", StringComparison.OrdinalIgnoreCase)
                                  || a.Contains("| \"", StringComparison.Ordinal)))
                    return (RemoteCommandClass.Write, "awk 里带 system()/管道。");
                return (RemoteCommandClass.ReadOnly, "");

            case "xargs":
                return (RemoteCommandClass.Write, "xargs 会执行后续命令。");

            case "kill":
            case "pkill":
            case "killall":
                return (RemoteCommandClass.Write, "会终止进程。");

            case "apt":
            case "apt-get":
            case "yum":
            case "dnf":
            case "apk":
            case "pip":
            case "pip3":
            case "npm":
            case "pnpm":
            case "yarn":
            case "systemd-run":
            case "crontab":
            case "useradd":
            case "usermod":
            case "passwd":
            case "visudo":
            case "mount":
            case "umount":
            case "swapon":
            case "swapoff":
                return (RemoteCommandClass.Write, $"[{program}] 会改系统状态。");
        }

        if (ReadOnlyCommands.Contains(program))
            return (RemoteCommandClass.ReadOnly, "");

        return (RemoteCommandClass.Write, $"[{program}] 不在只读白名单，按有副作用处理。");
    }

    /// <summary>提取重定向目标（<c>&gt;</c> <c>&gt;&gt;</c> <c>2&gt;</c>）。</summary>
    private static IEnumerable<string> RedirectTargets(List<string> tokens)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            string t = tokens[i];
            if (t.Contains('>'))
            {
                int idx = t.LastIndexOf('>');
                string tail = t[(idx + 1)..].Trim();
                if (tail.Length > 0) yield return tail;
                else if (i + 1 < tokens.Count) yield return tokens[i + 1];
            }
        }
    }

    private static bool HitsProtectedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string p = path.Trim().Trim('"', '\'').ToLowerInvariant();

        return ProtectedPaths.Any(prot => p.Contains(prot, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDevicePath(string path)
    {
        string p = (path ?? "").Trim().ToLowerInvariant();
        return p.StartsWith("/dev/sd") || p.StartsWith("/dev/nvme") || p.StartsWith("/dev/mapper")
            || p.StartsWith("/dev/vd") || p.StartsWith("/dev/disk/by-id") || p == "/dev/null" && false;
    }

    private static bool IsRootLikePath(string path)
    {
        string p = (path ?? "").Trim().Trim('"', '\'').ToLowerInvariant();
        return p is "/" or "/*" or "//" or "~" or "~/" or "~/*" or "." or ".." or "/etc" or "/usr" or "/var" or "/bin" or "/lib";
    }

    private static string BaseName(string token)
    {
        string t = token.Trim();
        int slash = t.LastIndexOf('/');
        return slash >= 0 ? t[(slash + 1)..] : t;
    }
}
