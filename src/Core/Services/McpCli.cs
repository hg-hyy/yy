using System.Text;
using Core.Helpers;
using Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Core.Services;

/// <summary>
/// <c>mcp</c> 命令行（2026-12-07）：按 Claude Code <c>claude mcp add</c> 的用法安装 MCP 服务器。
///
/// <para><b>用法</b>：</para>
/// <code>
/// TestStudio.AgentHost.exe mcp add pixelwise -- npx -y pixelwise mcp
/// TestStudio.AgentHost.exe mcp add web-search --transport sse --url http://127.0.0.1:8080/sse
/// TestStudio.AgentHost.exe mcp add-json pixelwise "{\"command\":\"npx\",\"args\":[\"-y\",\"pixelwise\",\"mcp\"]}"
/// TestStudio.AgentHost.exe mcp list
/// TestStudio.AgentHost.exe mcp get pixelwise
/// TestStudio.AgentHost.exe mcp remove pixelwise
/// </code>
///
/// <para><b>为什么落在"技能"上而不是另造一份配置</b>：本产品的 MCP 服务器本来就是
/// <see cref="SkillModel"/>(ImplementationType=MCP) 存成 JSON —— UI 就是这样建的，
/// <c>McpService</c>/<c>GetSkills</c> 也按这条路读。命令行再发明一种格式，
/// 必然出现"命令行装的和界面装的两套互不可见"。所以这里只做「参数 → 同一份 SkillModel JSON」。</para>
///
/// <para><b>两个 scope</b>（与 Claude Code 的 user/project 同构）：</para>
/// <list type="bullet">
/// <item><c>user</c>（默认）：<c>&lt;数据根&gt;\skills\&lt;name&gt;.json</c>——个人级，跨工作区生效；</item>
/// <item><c>project</c>：<c>&lt;数据根&gt;\Workspaces\&lt;当前工作区&gt;\Templates\SkillTemplates\&lt;name&gt;.json</c>。</item>
/// </list>
///
/// <para><b>必须同时写 mcp_state.json</b>：<c>McpService.InitializeAsync</c> 的规则是
/// "状态文件为空才全开，否则按条目启动"。只写技能文件不写状态 ⇒ 装完重启**不会启动**
/// （状态里没有这条，默认 false），用户看到的是"装了没反应"。这里顺手置 true。</para>
///
/// <para>本类只依赖 Core（Newtonsoft + DataRoot + SkillPaths），产品与宿主都能直接调。</para>
/// </summary>
public static class McpCli
{
    /// <summary>
    /// 执行一条 <c>mcp</c> 子命令（args **不含** 开头的 "mcp"）。
    /// 返回进程退出码：0 成功 / 1 失败 / 2 用法错误。
    /// </summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            // 全局 --data-root：任何位置都认（`mcp --data-root D:\x add ...` 与
            // `mcp add ... --data-root D:\x` 等价）。先摘掉它再分派，否则 args[0] 会变成选项名。
            var filtered = new List<string>(args.Length);
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--data-root" && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    DataRoot.Override = args[++i];
                    continue;
                }
                filtered.Add(args[i]);
            }

            return Dispatch(filtered.ToArray(), output, error);
        }
        catch (Exception ex)
        {
            error.WriteLine("✘ " + ex.Message);
            return 1;
        }
    }

    private static int Dispatch(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintHelp(output);
            return args.Length == 0 ? 2 : 0;
        }

        var command = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        switch (command)
        {
            case "add": return Add(rest, output, error);
            case "add-json": return AddJson(rest, output, error);
            case "list": case "ls": return List(output, error);
            case "get": return Get(rest, output, error);
            case "remove": case "rm": case "delete": return Remove(rest, output, error);
            default:
                error.WriteLine($"✘ 未知子命令: mcp {args[0]}");
                PrintHelp(error);
                return 2;
        }
    }

    private static bool IsHelp(string arg)
        => arg is "-h" or "--help" or "help" or "/?";

    // ── mcp add ───────────────────────────────────────────────────────────
    private static int Add(string[] args, TextWriter output, TextWriter error)
    {
        var transport = "stdio";
        var scope = "user";
        string? url = null;
        string? dataRoot = null;
        string? workspace = null;
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? name = null;
        var tail = new List<string>();
        var commandStarted = false;
        var sawSeparator = false;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];

            // `--` 之后一律算"子进程参数"（与 Claude/docker 同一约定）：
            // 有了它，`npx -y xxx` 里以 - 开头的参数才不会被误当成本命令的选项。
            if (sawSeparator)
            {
                tail.Add(a);
                continue;
            }

            if (a == "--")
            {
                sawSeparator = true;
                commandStarted = true; // `--` 之后不能再认"服务器名"
                continue;
            }

            if (commandStarted)
            {
                tail.Add(a);
                continue;
            }

            switch (a)
            {
                case "-t": case "--transport":
                    transport = NextValue(args, ref i, a, error) ?? transport;
                    break;
                case "-s": case "--scope":
                    scope = NextValue(args, ref i, a, error) ?? scope;
                    break;
                case "-u": case "--url":
                    url = NextValue(args, ref i, a, error);
                    break;
                case "-e": case "--env":
                    AddKeyValue(env, NextValue(args, ref i, a, error), a, error);
                    break;
                case "-H": case "--header":
                    AddKeyValue(headers, NextValue(args, ref i, a, error), a, error, headerStyle: true);
                    break;
                case "--data-root":
                    dataRoot = NextValue(args, ref i, a, error);
                    break;
                case "--workspace":
                    workspace = NextValue(args, ref i, a, error);
                    break;
                default:
                    if (a.StartsWith("-", StringComparison.Ordinal))
                    {
                        error.WriteLine($"✘ 未知选项 {a}（mcp add --help 看用法；子进程自己的参数请放在 -- 之后）");
                        return 2;
                    }
                    if (name == null) name = a;         // 第一个非选项 = 服务器名
                    else { commandStarted = true; tail.Add(a); }  // 第二个非选项 = 命令起点
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            error.WriteLine("✘ 缺少服务器名。例：mcp add pixelwise -- npx -y pixelwise mcp");
            return 2;
        }

        if (ValidateName(name) is { } nameError)
        {
            error.WriteLine("✘ " + nameError);
            return 2;
        }

        // --transport sse <name> <url>：Claude 的顺序是"先 name 后 url"，这里兼容两种写法
        if (string.Equals(transport, "sse", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(transport, "http", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                if (tail.Count == 0)
                {
                    error.WriteLine("✘ --transport sse 需要 <url>（--url 或紧跟服务器名之后）");
                    return 2;
                }
                url = tail[0];
                tail.RemoveAt(0);
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                error.WriteLine($"✘ URL 必须是 http/https 绝对地址：{url}");
                return 2;
            }
            transport = "sse";
        }
        else
        {
            transport = "stdio";
            if (tail.Count == 0)
            {
                error.WriteLine("✘ 缺少启动命令。例：mcp add pixelwise -- npx -y pixelwise mcp");
                return 2;
            }
            url = "";
        }

        var skill = new SkillModel
        {
            Id = name,
            Name = name,
            Description = $"MCP 服务器：{name}（{transport}）",
            ImplementationType = "MCP",
            IsEnabled = true,
            CreateBy = "cli",
            ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = DateTime.Now,
            McpServer = new McpServerConfig
            {
                Transport = transport,
                Command = transport == "stdio" ? tail[0] : "",
                Args = transport == "stdio" ? tail.Skip(1).ToArray() : Array.Empty<string>(),
                Url = url ?? "",
                Env = env,
                Headers = headers,
            },
        };

        ApplyDataRoot(dataRoot, workspace);

        var target = ResolveTargetDir(scope, workspace, out var scopeError);
        if (target.Directory == null)
        {
            error.WriteLine("✘ " + scopeError);
            return 1;
        }

        var ok = Save(skill, target.Directory, out var file, out var saveError);
        if (!ok)
        {
            error.WriteLine("✘ 保存失败：" + saveError);
            return 1;
        }

        var startHint = transport == "stdio"
            ? string.Join(" ", tail)
            : url!;

        output.WriteLine($"✔ 已添加 MCP 服务器 [{name}]（scope: {scope}）");
        output.WriteLine($"  文件: {file}");
        output.WriteLine($"  启动: {startHint}");
        output.WriteLine(target.Note);
        output.WriteLine("  提示: 重启产品/宿主后生效；MCP 工具总闸（Toolconfig.IsMcpEnabled）未开时会自动打开。");
        return 0;
    }

    private static int AddJson(string[] args, TextWriter output, TextWriter error)
    {
        var scope = "user";
        string? dataRoot = null;
        string? workspace = null;
        string? name = null;
        string? json = null;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "-s": case "--scope":
                    scope = NextValue(args, ref i, a, error) ?? scope; break;
                case "--data-root":
                    dataRoot = NextValue(args, ref i, a, error); break;
                case "--workspace":
                    workspace = NextValue(args, ref i, a, error); break;
                default:
                    if (name == null) name = a;
                    else json = json == null ? a : json + " " + a;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(json))
        {
            error.WriteLine("✘ 用法: mcp add-json <name> '<json>'");
            return 2;
        }

        if (ValidateName(name) is { } nameError)
        {
            error.WriteLine("✘ " + nameError);
            return 2;
        }

        var (ok, entries, parseError) = McpConfigPasteParser.Parse(json);
        if (!ok || entries.Count == 0)
        {
            error.WriteLine("✘ " + (string.IsNullOrWhiteSpace(parseError) ? "无法解析 JSON" : parseError));
            return 2;
        }

        var entry = entries[0];
        var skill = new SkillModel
        {
            Id = name,
            Name = name,
            Description = $"MCP 服务器：{name}（{entry.Transport}）",
            ImplementationType = "MCP",
            IsEnabled = true,
            CreateBy = "cli",
            ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = DateTime.Now,
            McpServer = new McpServerConfig
            {
                Transport = entry.Transport,
                Command = entry.Command,
                Args = entry.Args,
                Url = entry.Url,
                Env = entry.Env,
                Headers = entry.Headers,
            },
        };

        ApplyDataRoot(dataRoot, workspace);

        var target = ResolveTargetDir(scope, workspace, out var scopeError);
        if (target.Directory == null)
        {
            error.WriteLine("✘ " + scopeError);
            return 1;
        }

        if (!Save(skill, target.Directory, out var file, out var saveError))
        {
            error.WriteLine("✘ 保存失败：" + saveError);
            return 1;
        }

        output.WriteLine($"✔ 已添加 MCP 服务器 [{name}]（scope: {scope}）");
        output.WriteLine($"  文件: {file}");
        output.WriteLine(target.Note);
        return 0;
    }

    // ── mcp list / get / remove ──────────────────────────────────────────
    private static int List(TextWriter output, TextWriter error)
    {
        var roots = EnumerateRoots(out var projectPath);
        var any = false;

        output.WriteLine($"数据根: {DataRoot.Resolve()}");
        output.WriteLine($"个人级: {SkillPaths.UserRoot}");
        output.WriteLine($"项目级: {projectPath ?? "(当前没有选中工作区)"}");
        output.WriteLine();

        foreach (var (dir, scope) in roots)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                var skill = TryLoad(file);
                if (skill?.McpServer == null) continue;
                if (!string.Equals(skill.ImplementationType, "MCP", StringComparison.OrdinalIgnoreCase) &&
                    skill.McpServer.Command is null or "" && string.IsNullOrWhiteSpace(skill.McpServer.Url))
                    continue;

                any = true;
                var m = skill.McpServer;
                var how = string.Equals(m.Transport, "sse", StringComparison.OrdinalIgnoreCase)
                    ? m.Url
                    : string.Join(" ", new[] { m.Command }.Concat(m.Args ?? Array.Empty<string>()));
                output.WriteLine($"- {skill.Name}  [{scope}]  {m.Transport}: {how}{(skill.IsEnabled ? "" : "  (已禁用)")}");
            }
        }

        if (!any) output.WriteLine("（没有安装任何 MCP 服务器）");
        return 0;
    }

    private static int Get(string[] args, TextWriter output, TextWriter error)
    {
        var name = args.FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(name))
        {
            error.WriteLine("✘ 用法: mcp get <name>");
            return 2;
        }
        if (ValidateName(name) is { } nameError)
        {
            error.WriteLine("✘ " + nameError);
            return 2;
        }

        foreach (var (dir, scope) in EnumerateRoots(out _))
        {
            var file = Path.Combine(dir, name + ".json");
            if (!File.Exists(file)) continue;

            output.WriteLine($"# scope: {scope}");
            output.WriteLine($"# file: {file}");
            output.WriteLine(File.ReadAllText(file, Encoding.UTF8));
            return 0;
        }

        error.WriteLine($"✘ 找不到 MCP 服务器 [{name}]");
        return 1;
    }

    private static int Remove(string[] args, TextWriter output, TextWriter error)
    {
        var name = args.FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(name))
        {
            error.WriteLine("✘ 用法: mcp remove <name> [--data-root <dir>]");
            return 2;
        }
        if (ValidateName(name) is { } nameError)
        {
            error.WriteLine("✘ " + nameError);
            return 2;
        }

        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == "--data-root") DataRoot.Override = args[i + 1];

        var removed = false;
        foreach (var (dir, scope) in EnumerateRoots(out _))
        {
            var file = Path.Combine(dir, name + ".json");
            if (!File.Exists(file)) continue;

            try
            {
                File.Delete(file);
                RemoveState(name);
                removed = true;
                output.WriteLine($"✔ 已删除 MCP 服务器 [{name}]（scope: {scope}）");
                output.WriteLine($"  {file}");
            }
            catch (Exception ex)
            {
                error.WriteLine($"✘ 删除失败：{ex.Message}");
                return 1;
            }
        }

        if (!removed)
        {
            error.WriteLine($"✘ 找不到 MCP 服务器 [{name}]");
            return 1;
        }
        return 0;
    }

    // ── 落盘 ─────────────────────────────────────────────────────────────
    private readonly record struct TargetInfo(string? Directory, string Note);

    /// <summary>
    /// 服务器名校验：它是**文件名**（<c>&lt;name&gt;.json</c>）的唯一来源，
    /// 带路径分隔符/`..` 就能写到任意目录；空格与引号会让命令行调用方（脚本）天天踩坑。
    /// 只允许字母/数字/`-`/`_`/`.`。
    /// </summary>
    private static string? ValidateName(string? raw)
    {
        var name = (raw ?? "").Trim();
        if (name.Length == 0) return "服务器名不能为空";

        if (name.Contains('/') || name.Contains('\\') || name.Contains(".."))
            return $"服务器名 [{name}] 非法：不允许路径分隔符与 '..'";

        foreach (var ch in name)
            if (!(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
                return $"服务器名 [{name}] 含非法字符 '{ch}'：只支持字母/数字/-/_/.";

        return null;
    }

    private static TargetInfo ResolveTargetDir(string scope, string? workspaceOverride, out string error)
    {
        error = "";

        if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scope, "local", StringComparison.OrdinalIgnoreCase))
        {
            var ws = workspaceOverride ?? ReadCurrentWorkspace();
            if (string.IsNullOrWhiteSpace(ws))
            {
                error = "scope=project 需要已选中的工作区：请先在产品里打开一个工作区，或用 --workspace <name> 指定。";
                return new TargetInfo(null, "");
            }

            var dir = Path.Combine(DataRoot.Resolve(), "Workspaces", ws, "Templates", "SkillTemplates");
            Directory.CreateDirectory(dir);
            return new TargetInfo(dir, $"  作用域: 项目（工作区 {ws}）——只在这个工作区生效");
        }

        if (!string.Equals(scope, "user", StringComparison.OrdinalIgnoreCase))
        {
            error = $"未知 scope [{scope}]：只支持 user / project。";
            return new TargetInfo(null, "");
        }

        var userDir = SkillPaths.UserRoot;
        Directory.CreateDirectory(userDir);
        return new TargetInfo(userDir, "  作用域: 个人（%USERPROFILE%\\TestStudio\\skills）——所有工作区都生效");
    }

    private static bool Save(SkillModel skill, string dir, out string file, out string error)
    {
        error = "";
        file = Path.Combine(dir, skill.Id + ".json");
        try
        {
            // 已存在则保留原 Id（同名覆盖 = 更新配置，与界面的"粘贴导入"一致）
            Core.Helpers.AtomicFile.WriteAllText(file,
                JsonConvert.SerializeObject(skill, Formatting.Indented));
            SetState(skill.Id);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>把该服务器在 mcp_state.json 里置为「应启动」。文件不存在就建（空文件 = 全开）。</summary>
    private static void SetState(string id)
    {
        try
        {
            var path = Path.Combine(DataRoot.Resolve(), "mcp_state.json");
            var obj = File.Exists(path) ? (TryLoadJson(path) ?? new JObject()) : new JObject();

            // 空对象 = "状态文件不存在" 的等价物（McpService 里 Count==0 ⇒ 全开）。
            // 但只要开始记录，就必须显式列上这条，否则默认 false。
            var prop = obj.Properties().FirstOrDefault(p => string.Equals(p.Name, id, StringComparison.OrdinalIgnoreCase));
            if (prop is null) obj[id] = true;
            else prop.Value = true;

            Core.Helpers.AtomicFile.WriteAllText(path, obj.ToString(Formatting.Indented));
        }
        catch { /* 状态只是启动偏好，写不进去不影响技能本身 */ }
    }

    private static void RemoveState(string id)
    {
        try
        {
            var path = Path.Combine(DataRoot.Resolve(), "mcp_state.json");
            if (!File.Exists(path)) return;
            var obj = TryLoadJson(path);
            if (obj is null) return;

            var prop = obj.Properties().FirstOrDefault(p => string.Equals(p.Name, id, StringComparison.OrdinalIgnoreCase));
            if (prop is null) return;

            prop.Remove();
            Core.Helpers.AtomicFile.WriteAllText(path, obj.ToString(Formatting.Indented));
        }
        catch { }
    }

    private static SkillModel? TryLoad(string file)
    {
        try { return JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(file)); }
        catch { return null; }
    }

    /// <summary>宽容读 JSON 对象（损坏/不是对象 ⇒ null；调用方各自决定"当空"还是"当没有"）。</summary>
    private static JObject? TryLoadJson(string file)
    {
        try
        {
            var token = JToken.Parse(File.ReadAllText(file));
            return token as JObject;
        }
        catch { return null; }
    }

    /// <summary>个人级 + 项目级（存在才列）；顺序 = 优先级（项目覆盖个人）。</summary>
    private static List<(string Dir, string Scope)> EnumerateRoots(out string? projectPath)
    {
        var list = new List<(string, string)>();

        var ws = ReadCurrentWorkspace();
        projectPath = string.IsNullOrWhiteSpace(ws)
            ? null
            : Path.Combine(DataRoot.Resolve(), "Workspaces", ws, "Templates", "SkillTemplates");
        if (projectPath != null) list.Add((projectPath, "project"));

        list.Add((SkillPaths.UserRoot, "user"));
        return list;
    }

    private static string? ReadCurrentWorkspace()
    {
        try
        {
            var path = Path.Combine(DataRoot.Resolve(), "config.json");
            if (!File.Exists(path)) return null;
            var obj = TryLoadJson(path);
            if (obj is null) return null;

            foreach (var prop in obj.Properties())
                if (string.Equals(prop.Name, "currentWorkspaceName", StringComparison.OrdinalIgnoreCase))
                    return prop.Value.Type == JTokenType.String ? prop.Value.Value<string>() : null;
            return null;
        }
        catch { return null; }
    }

    private static void ApplyDataRoot(string? dataRoot, string? workspace)
    {
        if (!string.IsNullOrWhiteSpace(dataRoot)) DataRoot.Override = dataRoot;
        // workspace 只影响 project scope 的目标目录，通过参数传递，不改全局配置
    }

    private static string? NextValue(string[] args, ref int index, string option, TextWriter error)
    {
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            error.WriteLine($"✘ {option} 缺少取值");
            return null;
        }
        return args[++index];
    }

    private static void AddKeyValue(
        Dictionary<string, string> map, string? raw, string option, TextWriter error, bool headerStyle = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;

        var sep = headerStyle ? raw.IndexOf(':') : raw.IndexOf('=');
        if (sep <= 0)
        {
            error.WriteLine($"✘ {option} 需要 K{(headerStyle ? ":" : "=")}V 形式，收到 [{raw}]");
            return;
        }
        map[raw[..sep].Trim()] = raw[(sep + 1)..].Trim();
    }

    // ── 帮助 ─────────────────────────────────────────────────────────────
    public static void PrintHelp(TextWriter output)
    {
        output.WriteLine("""
            mcp —— 安装 / 查看 / 删除 MCP 服务器（对齐 `claude mcp add` 的用法）

            用法:
              mcp add <name> [选项] -- <command> [args...]
              mcp add <name> --transport sse --url <url> [选项]
              mcp add-json <name> '<json>'
              mcp list
              mcp get <name>
              mcp remove <name>

            选项:
              -t, --transport <stdio|sse>   传输方式，默认 stdio
              -u, --url <url>               sse 端点（http/https 绝对地址）
              -s, --scope <user|project>    安装位置，默认 user
                                            user    = <数据根>\skills（所有工作区生效）
                                            project = 当前工作区 Templates\SkillTemplates
              -e, --env KEY=VALUE           stdio 服务器环境变量（可重复）
              -H, --header "K: V"           sse 请求头（可重复）
                  --data-root <dir>         指定数据根（默认 %USERPROFILE%\TestStudio）
                  --workspace <name>        project scope 的目标工作区（默认取配置里的当前工作区）

            示例:
              mcp add pixelwise -- npx -y pixelwise mcp
              mcp add web-search --transport sse --url http://127.0.0.1:8080/sse -H "Authorization: Bearer xx"
              mcp add fs -e ROOT=D:\data -- npx -y @modelcontextprotocol/server-filesystem D:\data
              mcp add-json pixelwise {"command":"npx","args":["-y","pixelwise","mcp"]}
              mcp list

            说明:
              · 安装后重启产品/宿主生效；MCP 工具总闸会自动打开。
              · 同名重复安装 = 覆盖更新（与界面"粘贴导入"一致）。
            """);
    }
}
