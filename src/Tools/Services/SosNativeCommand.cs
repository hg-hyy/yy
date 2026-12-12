using System.Text;
using Core.Models;

namespace Tools.Services;

/// <summary>
/// 命令层：把 ViewModel 的命令名 + 参数映射到自研线协议客户端的调用上。
///
/// **数据出口是 SosCommandResult.Data**：目录树 / 文件清单 / 版本历史 / 文件信息 /
/// 已删列表都由协议层解析一次就交出去，ViewModel 直接取结构化对象，不再有
/// 「拼文本 → 再解析回结构」的往返。Output 只是给日志和排错看的可读文本。
///
/// 与官方命令行客户端的行为差异（都是抓包实测后有意为之）：
/// - AddFolder 先 103 建目录再逐个 104 加文件（409 按警告处理）；
/// - CheckOutProject / CheckInProject / UndoProjectCheckout 由客户端按目录树展开逐文件发，
///   因为实测官方客户端 4.1 发完 101+102 就访问违规崩掉（exit 3221225477）；
/// - GetDeletedList / Undelete / Purge 走 126/127/128：官方客户端对这三条**一发帧都不发**就挂死，
///   码是用「指令码扫描 + 状态变化验证」反推的（详见 docs/sos-wire-protocol.md）。
///   其中 127 服务器恒回 300，所以恢复前必须先用 126 校验目标在不在已删列表里。
/// </summary>
public static class SosNativeCommand
{
    private static readonly Encoding Gbk;

    static SosNativeCommand()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Gbk = Encoding.GetEncoding(936);
    }

    /// <summary>命令总入口：command 与 parameters 沿用既有命令表，参数键与协议头的语义一一对应</summary>
    public static SosCommandResult Execute(SosConfig cfg, string command, Dictionary<string, string?> p, bool skipAuth)
    {
        var cmdline = $"SOS/{command} " + string.Join(" ", p.Where(x => !string.IsNullOrEmpty(x.Value)).Select(x => $"{x.Key}={x.Value}"));
        try
        {
            return command switch
            {
                "GetDatabases" => GetDatabases(cfg, cmdline),
                "GetProjectTree" => GetProjectTree(cfg, p, cmdline),
                "GetFileList" => GetFileList(cfg, p, cmdline),
                "SearchFiles" => SearchFiles(cfg, p, cmdline),
                "GetFile" => GetFile(cfg, p, cmdline),
                "GetProject" => GetProject(cfg, p, cmdline),
                "GetFileHistory" => GetFileHistory(cfg, p, cmdline),
                "GetProjectHistory" => GetProjectHistory(cfg, p, cmdline),
                "GetFileInfo" => GetFileInfo(cfg, p, cmdline),
                "CheckOutFile" => CheckOutFile(cfg, p, cmdline),
                "CheckOutProject" => CheckOutProject(cfg, p, cmdline),
                "CheckInFile" => CheckInFile(cfg, p, cmdline),
                "CheckInProject" => CheckInProject(cfg, p, cmdline),
                "UndoCheckOut" => UndoCheckOut(cfg, p, cmdline),
                "UndoProjectCheckout" => UndoProjectCheckout(cfg, p, cmdline),
                "AddFile" => AddFile(cfg, p, cmdline),
                "AddFolder" => AddFolder(cfg, p, cmdline),
                "CreateProject" => CreateProject(cfg, p, cmdline),
                "AddLabel" => AddLabel(cfg, p, cmdline),
                "Delete" => Delete(cfg, p, cmdline),
                "Rename" => Rename(cfg, p, cmdline),
                "ShareFile" => ShareFile(cfg, p, cmdline),
                "ShareProject" => ShareProject(cfg, p, cmdline),
                "GetDeletedList" => GetDeletedList(cfg, p, cmdline),
                "Undelete" => Undelete(cfg, p, cmdline),
                "Purge" => Purge(cfg, p, cmdline),
                _ => SosCommandResult.Fail(2, $"自研客户端未实现命令：{command}", "", cmdline),
            };
        }
        catch (SosWireException e)
        {
            return SosCommandResult.Fail(e.Status == 0 ? 2 : e.Status, e.Message, "", cmdline);
        }
        catch (Exception e)
        {
            return SosCommandResult.Fail(2, $"自研客户端异常：{e.GetType().Name}: {e.Message}", "", cmdline);
        }
    }

    // ================= 只读 =================

    private static SosCommandResult GetDatabases(SosConfig cfg, string cmdline)
    {
        var (_, paths) = SosWireClient.ReadBanner(cfg.Server);
        var output = string.Join("\r\n", paths);
        return SosCommandResult.Ok(output, cmdline, paths.ToList());
    }

    private static SosCommandResult GetProjectTree(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        using var c = SosWireClient.Open(cfg);
        var rows = c.GetProjectTree(project);
        return SosCommandResult.Ok(FormatTree(project, rows), cmdline, rows);
    }

    private static SosCommandResult GetFileList(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        using var c = SosWireClient.Open(cfg);
        var rows = c.GetFileList(project);
        return SosCommandResult.Ok(FormatFiles(rows), cmdline, rows);
    }

    /// <summary>
    /// 按文件名在指定项目（含全部子项目）下搜索。Data 是 SosSearchOutcome，
    /// 里面有「扫了几个目录、有没有被上限/时间截断」的账，调用方别把没扫到的当成不存在。
    /// </summary>
    private static SosCommandResult SearchFiles(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var pattern = Arg(p, "-pattern");
        if (pattern.Length == 0)
            return SosCommandResult.Fail(2, "缺少搜索关键字（-pattern）", "", cmdline);

        var outcome = SosWireClient.SearchFiles(
            cfg, project, pattern,
            maxProjects: ParseInt(Arg(p, "-maxprojects"), 2000),
            maxHits: ParseInt(Arg(p, "-maxhits"), 300));

        // Output 只给日志/排错看；真正的数据在 Data
        var sb = new StringBuilder();
        sb.AppendLine($"Search \"{pattern}\" under {project}: {outcome.Hits.Count} hit(s), "
                    + $"{outcome.Scanned}/{outcome.Total} 目录已扫");
        foreach (var h in outcome.Hits)
            sb.AppendLine($"{h.Path}\t{h.Version}\t{h.Date}\t{h.LockedBy}");
        if (outcome.ProjectLimitHit) sb.AppendLine($"(目录数超过上限，只扫了前 {outcome.Total} 个)");
        if (outcome.TimedOut) sb.AppendLine("(时间预算用完，剩余目录未扫)");
        if (outcome.HitLimitHit) sb.AppendLine($"(命中数达到上限，只返回前 {outcome.Hits.Count} 条)");
        foreach (var e in outcome.Errors) sb.AppendLine($"! {e}");

        return SosCommandResult.Ok(sb.ToString(), cmdline, outcome);
    }

    private static int ParseInt(string v, int fallback)
        => int.TryParse(v, out int n) && n > 0 ? n : fallback;

    private static SosCommandResult GetFileHistory(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = SosWireClient.CleanFileName(Arg(p, "-file"));
        using var c = SosWireClient.Open(cfg);
        var rows = c.GetFileHistory(project, file);
        return SosCommandResult.Ok(FormatHistory(rows), cmdline, rows);
    }

    /// <summary>117 项目级历史。Output 与 108 同形（三行一块），但第一行是项目名而不是版本号</summary>
    private static SosCommandResult GetProjectHistory(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        using var c = SosWireClient.Open(cfg);
        var rows = c.GetProjectHistory(project);
        return SosCommandResult.Ok(FormatProjectHistory(rows), cmdline, rows);
    }

    private static SosCommandResult GetFileInfo(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = SosWireClient.CleanFileName(Arg(p, "-file"));
        using var c = SosWireClient.Open(cfg);
        var frame = c.GetFileInfo(project, file);

        var sb = new StringBuilder();
        sb.AppendLine($"Project: {project}");
        sb.AppendLine($"File: {file}");
        sb.AppendLine($"Version: {frame.Header("Version")}");
        sb.AppendLine($"Remote Date: {frame.Header("Date")}");
        sb.AppendLine($"Locked By: {frame.Header("Locked-By")}");
        var info = new SosFileInfoRow
        {
            Name = file,
            Version = frame.Header("Version"),
            Date = frame.Header("Date"),
            LockedBy = frame.Header("Locked-By")
        };
        return SosCommandResult.Ok(sb.ToString(), cmdline, info);
    }

    private static SosCommandResult GetFile(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = SosWireClient.CleanFileName(Arg(p, "-file"));
        var workdir = Arg(p, "-workdir");
        var revision = Arg(p, "-revision");

        using var c = SosWireClient.Open(cfg);
        var (data, frame) = c.GetFile(project, file, revision);
        var target = ResolveWorkFile(workdir, file);
        WriteFile(target, data);
        return SosCommandResult.Ok($"Retrieved {file} (version {frame.Header("Version")}) to {target}", cmdline);
    }

    private static SosCommandResult GetProject(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var workdir = Arg(p, "-workdir");
        var recursive = IsOn(p, "-recursive");

        using var c = SosWireClient.Open(cfg);
        var rows = c.GetProject(project, recursive);
        var lines = new List<string>();
        foreach (var (proj, file, data) in rows)
        {
            var rel = RelDir(project, proj);
            var dir = string.IsNullOrEmpty(rel) ? workdir : Path.Combine(workdir, rel);
            var target = ResolveWorkFile(dir, file);
            WriteFile(target, data);
            lines.Add(target);
        }
        lines.Add("Finished retrieving project files.");
        return SosCommandResult.Ok(string.Join("\r\n", lines), cmdline);
    }

    // ================= 签出 / 签入 =================

    private static SosCommandResult CheckOutFile(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = SosWireClient.CleanFileName(Arg(p, "-file"));
        var workdir = Arg(p, "-workdir");

        using var c = SosWireClient.Open(cfg);

        // 106 **不是幂等的**：文件已经被锁时服务器一律回 410「已被其他人锁定」，
        // 连「自己锁的」也这么回（实测，见 docs/sos-wire-protocol.md）。
        // 所以必须先看 112 的 Locked-By，否则「再点一次签出」会被当成失败。
        var lockedBy = (c.GetFileInfo(project, file).Header("Locked-By") ?? "").Trim();
        var target = ResolveWorkFile(workdir, file);

        if (lockedBy.Length > 0)
        {
            // 锁在自己名下时仍要保证工作副本存在（可能被用户手动删过）
            var (local, _) = c.GetFile(project, file);
            WriteFile(target, local);

            if (string.Equals(lockedBy, cfg.Name, StringComparison.OrdinalIgnoreCase))
                return SosCommandResult.Ok($"Already checked out by you: {target}", cmdline);

            // 410 与真实服务器的措辞对齐，界面提示才认得
            throw new SosWireException($"签出 {file} 失败：已被 {lockedBy} 签出（SOS 返回 410）", 410);
        }

        // 顺序：先把最新版取到本地，再发 106 上锁
        var (data, _) = c.GetFile(project, file);
        WriteFile(target, data);

        var frame = c.CheckOutFile(project, file);
        if (frame.Code != SosWireClient.RespCheckOutOk)
            throw Error(frame, $"签出 {file}");

        return SosCommandResult.Ok($"Checked out file: {target}", cmdline);
    }

    private static SosCommandResult UndoCheckOut(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = SosWireClient.CleanFileName(Arg(p, "-file"));
        var workdir = Arg(p, "-workdir");

        using var c = SosWireClient.Open(cfg);
        var frame = c.UndoCheckOut(project, file);
        if (frame.Code != SosWireClient.RespUndoCheckOutOk && frame.Code != 300)
            throw Error(frame, $"撤销签出 {file}");

        var output = $"Unlocked file {file}";
        if (!string.IsNullOrWhiteSpace(workdir))
        {
            // 解锁后把最新版重新写回本地，避免本地留着被改过的副本
            try
            {
                var (data, _) = c.GetFile(project, file);
                var target = ResolveWorkFile(workdir, file);
                WriteFile(target, data);
                output += $", now replacing local copy {target}";
            }
            catch (SosWireException e)
            {
                output += $"，但重新取最新版失败：{e.Message}";
            }
        }
        return SosCommandResult.Ok(output, cmdline);
    }

    private static SosCommandResult CheckInFile(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var fileArg = Arg(p, "-file");
        var workdir = Arg(p, "-workdir");
        var log = Arg(p, "-log");

        var localPath = File.Exists(fileArg) ? fileArg : ResolveWorkFile(workdir, Path.GetFileName(fileArg));
        if (!File.Exists(localPath))
            return SosCommandResult.Fail(2, $"签入失败：本地文件不存在 {localPath}", "", cmdline);

        var data = File.ReadAllBytes(localPath);
        var name = Path.GetFileName(localPath);

        using var c = SosWireClient.Open(cfg);
        var frame = c.CheckInFile(project, name, data, log);
        if (frame.Code != SosWireClient.RespCheckInOk)
            throw Error(frame, $"签入 {name}");

        return SosCommandResult.Ok($"File {localPath} successfully checked in.", cmdline);
    }

    private static SosCommandResult CheckOutProject(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var workdir = Arg(p, "-workdir");
        var recursive = IsOn(p, "-recursive");

        using var c = SosWireClient.Open(cfg);
        var lines = new List<string>();
        var failed = new List<string>();

        foreach (var proj in EnumerateProjects(c, project, recursive))
        {
            foreach (var row in c.GetFileList(proj))
            {
                if (row.LockedBy.Length > 0)
                {
                    lines.Add($"跳过 {row.Name}（已被 {row.LockedBy} 签出）");
                    continue;
                }
                try
                {
                    var (data, _) = c.GetFile(proj, row.Name);
                    var dir = string.IsNullOrEmpty(RelDir(project, proj)) ? workdir : Path.Combine(workdir, RelDir(project, proj));
                    var target = ResolveWorkFile(dir, row.Name);
                    WriteFile(target, data);
                    var frame = c.CheckOutFile(proj, row.Name);
                    if (frame.Code != SosWireClient.RespCheckOutOk) throw Error(frame, $"签出 {row.Name}");
                    lines.Add($"Checked out file: {target}");
                }
                catch (SosWireException e)
                {
                    failed.Add($"{row.Name}: {e.Message}");
                }
            }
        }
        if (failed.Count > 0)
            return SosCommandResult.Fail(2, $"项目签出有 {failed.Count} 个文件失败：{string.Join("；", failed.Take(5))}",
                string.Join("\r\n", lines), cmdline);
        return SosCommandResult.Ok(string.Join("\r\n", lines), cmdline);
    }

    private static SosCommandResult CheckInProject(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var workdir = Arg(p, "-workdir");
        var log = Arg(p, "-log");
        var recursive = IsOn(p, "-recursive");

        using var c = SosWireClient.Open(cfg);
        var lines = new List<string>();
        var failed = new List<string>();

        foreach (var proj in EnumerateProjects(c, project, recursive))
        {
            foreach (var row in c.GetFileList(proj))
            {
                if (!string.Equals(row.LockedBy, cfg.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var rel = RelDir(project, proj);
                var dir = string.IsNullOrEmpty(rel) ? workdir : Path.Combine(workdir, rel);
                var localPath = ResolveWorkFile(dir, row.Name);
                if (!File.Exists(localPath))
                {
                    failed.Add($"{row.Name}: 本地没有副本 {localPath}");
                    continue;
                }
                try
                {
                    var frame = c.CheckInFile(proj, row.Name, File.ReadAllBytes(localPath), log);
                    if (frame.Code != SosWireClient.RespCheckInOk) throw Error(frame, $"签入 {row.Name}");
                    lines.Add($"File {localPath} successfully checked in.");
                }
                catch (SosWireException e)
                {
                    failed.Add($"{row.Name}: {e.Message}");
                }
            }
        }
        if (failed.Count > 0)
            return SosCommandResult.Fail(2, $"项目签入有 {failed.Count} 个文件失败：{string.Join("；", failed.Take(5))}",
                string.Join("\r\n", lines), cmdline);
        return SosCommandResult.Ok(string.Join("\r\n", lines), cmdline);
    }

    private static SosCommandResult UndoProjectCheckout(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var recursive = IsOn(p, "-recursive");

        using var c = SosWireClient.Open(cfg);
        var lines = new List<string>();
        foreach (var proj in EnumerateProjects(c, project, recursive))
        {
            foreach (var row in c.GetFileList(proj))
            {
                if (!string.Equals(row.LockedBy, cfg.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var frame = c.UndoCheckOut(proj, row.Name);
                if (frame.Code is SosWireClient.RespUndoCheckOutOk or 300)
                    lines.Add($"Unlocked file {row.Name}");
                else
                    lines.Add($"解锁 {row.Name} 失败：{Error(frame, "撤销签出").Message}");
            }
        }
        return SosCommandResult.Ok(string.Join("\r\n", lines), cmdline);
    }

    // ================= 写操作 =================

    private static SosCommandResult AddFile(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var fileArg = Arg(p, "-file");
        var workdir = Arg(p, "-workdir");
        var log = Arg(p, "-log");

        var localPath = File.Exists(fileArg) ? fileArg : ResolveWorkFile(workdir, Path.GetFileName(fileArg));
        if (!File.Exists(localPath))
            return SosCommandResult.Fail(2, $"添加失败：本地文件不存在 {localPath}", "", cmdline);

        var data = File.ReadAllBytes(localPath);
        using var c = SosWireClient.Open(cfg);
        var frame = c.AddFile(project, Path.GetFileName(localPath), data, log);
        if (frame.Code != SosWireClient.RespAddOk)
            throw Error(frame, $"添加 {Path.GetFileName(localPath)}");
        return SosCommandResult.Ok($"File successfully added: {localPath}", cmdline);
    }

    private static SosCommandResult AddFolder(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var workdir = Arg(p, "-workdir");
        var recursive = IsOn(p, "-recursive");
        if (!Directory.Exists(workdir))
            return SosCommandResult.Fail(2, $"添加目录失败：本地目录不存在 {workdir}", "", cmdline);

        using var c = SosWireClient.Open(cfg);
        var lines = new List<string> { AddTree(c, project, workdir, recursive) };
        return SosCommandResult.Ok(string.Join("\r\n", lines.Where(x => x.Length > 0)), cmdline);
    }

    /// <summary>把一个本地目录按结构加进项目：目录 = 103 建子项目，文件 = 104 添加</summary>
    private static string AddTree(SosWireClient c, string project, string dir, bool recursive)
    {
        var lines = new List<string>();
        var created = c.CreateProject(project);
        if (created.Code == SosWireClient.RespSuccess) lines.Add($"Project successfully created: {project}");
        else if (created.Code != 409) throw Error(created, $"创建项目 {project}");

        foreach (var f in Directory.GetFiles(dir))
        {
            var frame = c.AddFile(project, Path.GetFileName(f), File.ReadAllBytes(f));
            if (frame.Code == SosWireClient.RespAddOk) lines.Add($"File successfully added: {f}");
            else lines.Add($"添加 {Path.GetFileName(f)} 失败：{Error(frame, "添加文件").Message}");
        }
        if (recursive)
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var child = project.TrimEnd('/') + "/" + Path.GetFileName(sub);
                lines.Add(AddTree(c, child, sub, true));
            }
        }
        return string.Join("\r\n", lines);
    }

    private static SosCommandResult CreateProject(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        using var c = SosWireClient.Open(cfg);
        var frame = c.CreateProject(project, Arg(p, "-log"));
        if (frame.Code != SosWireClient.RespSuccess)
            throw Error(frame, $"创建项目 {project}");
        return SosCommandResult.Ok($"Project successfully created: {project}", cmdline);
    }

    private static SosCommandResult AddLabel(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var label = Arg(p, "-label");
        if (string.IsNullOrWhiteSpace(label)) return SosCommandResult.Fail(2, "缺少标签名（-label）", "", cmdline);

        using var c = SosWireClient.Open(cfg);
        var frame = c.AddLabel(project, label, Arg(p, "-log"));
        if (frame.Code != SosWireClient.RespSuccess) throw Error(frame, $"给 {project} 打标签");
        return SosCommandResult.Ok($"Added label {label} to {project}", cmdline);
    }

    private static SosCommandResult Delete(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = Arg(p, "-file");
        var permanent = IsOn(p, "-permanent");

        using var c = SosWireClient.Open(cfg);
        var frame = c.Delete(project, file, permanent);
        if (frame.Code != SosWireClient.RespSuccess) throw Error(frame, permanent ? "永久删除" : "删除");

        var what = string.IsNullOrWhiteSpace(file) ? project : file;
        return SosCommandResult.Ok(permanent ? $"{what} permanently deleted." : $"File successfully deleted: {what}", cmdline);
    }

    /// <summary>
    /// 126 已删文件列表。Data 是 List&lt;string&gt;（服务器只回裸名字，没有删除人和删除时间，
    /// 这里不编造）；Output 是给日志看的可读文本。
    /// </summary>
    private static SosCommandResult GetDeletedList(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        if (string.IsNullOrWhiteSpace(project)) return SosCommandResult.Fail(2, "缺少项目（-project）", "", cmdline);

        using var c = SosWireClient.Open(cfg);
        var (names, frame) = c.GetDeletedFiles(project);

        var lines = new List<string> { $"Deleted files in {project}:" };
        if (names.Count == 0)
            lines.Add($"(none)");
        else
            lines.AddRange(names);
        return SosCommandResult.Ok(string.Join("\r\n", lines), cmdline, names);
    }

    /// <summary>127 恢复：把已删文件放回项目</summary>
    private static SosCommandResult Undelete(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = Arg(p, "-file");
        if (string.IsNullOrWhiteSpace(file)) return SosCommandResult.Fail(2, "缺少文件名（-file）", "", cmdline);

        using var c = SosWireClient.Open(cfg);
        var frame = c.Undelete(project, file);
        if (frame.Code != SosWireClient.RespSuccess) throw Error(frame, $"恢复 {file}");
        return SosCommandResult.Ok($"File successfully recovered: {file}", cmdline);
    }

    /// <summary>128 彻底销毁：软删过的文件从库里永久移除，不可恢复</summary>
    private static SosCommandResult Purge(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = Arg(p, "-file");
        if (string.IsNullOrWhiteSpace(file)) return SosCommandResult.Fail(2, "缺少文件名（-file）", "", cmdline);

        using var c = SosWireClient.Open(cfg);
        var frame = c.Purge(project, file);
        if (frame.Code != SosWireClient.RespSuccess) throw Error(frame, $"销毁 {file}");
        return SosCommandResult.Ok($"{file} permanently deleted.", cmdline);
    }

    private static SosCommandResult Rename(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var fullPath = SosWireClient.CleanProject(Arg(p, "-project"));
        var newName = Arg(p, "-newname");
        if (string.IsNullOrWhiteSpace(newName)) return SosCommandResult.Fail(2, "缺少新名字（-newname）", "", cmdline);

        using var c = SosWireClient.Open(cfg);
        var frame = c.Rename(fullPath, newName);
        if (frame.Code != SosWireClient.RespSuccess) throw Error(frame, "改名");
        return SosCommandResult.Ok("File successfully renamed.", cmdline);
    }

    private static SosCommandResult ShareFile(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var file = SosWireClient.CleanFileName(Arg(p, "-file"));
        var shareTo = SosWireClient.CleanProject(Arg(p, "-shareto"));

        using var c = SosWireClient.Open(cfg);
        var frame = c.ShareFile(project, file, shareTo);
        if (frame.Code != SosWireClient.RespFileData && frame.Code != SosWireClient.RespSuccess)
            throw Error(frame, "共享文件");
        return SosCommandResult.Ok($"Shared file {file} to {shareTo}", cmdline);
    }

    private static SosCommandResult ShareProject(SosConfig cfg, Dictionary<string, string?> p, string cmdline)
    {
        var project = SosWireClient.CleanProject(Arg(p, "-project"));
        var shareTo = SosWireClient.CleanProject(Arg(p, "-shareto"));

        using var c = SosWireClient.Open(cfg);
        var frame = c.ShareProject(project, shareTo);
        if (!frame.IsSuccess) throw Error(frame, "共享项目");
        return SosCommandResult.Ok($"Shared project {project} to {shareTo}", cmdline);
    }

    // ================= 目录展开 / 文本拼装 =================

    private static IEnumerable<string> EnumerateProjects(SosWireClient c, string root, bool recursive)
    {
        yield return root;
        if (!recursive) yield break;

        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            List<SosTreeNode> rows;
            try { rows = c.GetProjectTree(current); }
            catch (SosWireException) { continue; }

            foreach (var row in rows.Where(x => x.Depth == 1 && x.Parent == current))
            {
                // 被屏蔽（cloak）的项目：递归操作整体跳过，连它的子树都不展开。
                // 只有显式选中它本身做单次操作时才照常 —— 那时 root 就是它，这里不会走到。
                if (Core.Services.SosCloakStore.IsCloakedOrUnder(row.Path))
                    continue;

                yield return row.Path;
                queue.Enqueue(row.Path);
            }
        }
    }

    /// <summary>目录树的可读文本（只给日志/排错看，数据出口是 Data）</summary>
    private static string FormatTree(string project, List<SosTreeNode> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Printing Tree for: {project}");
        var rootName = project == "$/" ? "$/" : project.TrimEnd('/').Split('/')[^1];
        sb.AppendLine(rootName);
        foreach (var row in rows)
            sb.AppendLine(new string(' ', row.Depth * 4) + row.Name);
        return sb.ToString();
    }

    private static string FormatFiles(List<SosFileRow> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            sb.AppendLine(r.Name);
            sb.AppendLine(r.Version);
            sb.AppendLine(r.Date);
            if (r.LockedBy.Length > 0) sb.AppendLine(r.LockedBy);
        }
        return sb.ToString();
    }

    private static string FormatHistory(List<SosHistoryRow> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            sb.AppendLine(r.Version);
            sb.AppendLine(r.User);
            sb.AppendLine(r.Date);
            sb.AppendLine(r.Note);
        }
        return sb.ToString();
    }

    private static string FormatProjectHistory(List<SosProjectHistoryRow> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            sb.AppendLine(r.Project);
            sb.AppendLine(r.User);
            sb.AppendLine(r.Date);
        }
        return sb.ToString();
    }

    // ================= 小工具 =================

    private static string Arg(Dictionary<string, string?> p, string key)
        => p.TryGetValue(key, out var v) ? (v ?? "").Trim() : "";

    private static bool IsOn(Dictionary<string, string?> p, string key)
        => p.TryGetValue(key, out var v) && v is not null &&
           (v == "" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>"$/A/B" 相对 "$/A" 的子目录（可空）；不在根项目下时返回空</summary>
    private static string RelDir(string root, string project)
    {
        if (string.Equals(root, project, StringComparison.OrdinalIgnoreCase)) return "";
        var prefix = root.TrimEnd('/') + "/";
        return project.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? project[prefix.Length..].Replace('/', Path.DirectorySeparatorChar)
            : "";
    }

    private static string ResolveWorkFile(string dir, string file)
    {
        var name = Path.GetFileName(SosWireClient.CleanFileName(file));
        var root = string.IsNullOrWhiteSpace(dir) ? Directory.GetCurrentDirectory() : dir;
        var full = Path.GetFullPath(Path.Combine(root, name));
        var rootFull = Path.GetFullPath(root);
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new SosWireException($"落盘路径越界：{full}");
        return full;
    }

    private static void WriteFile(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path))
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        File.WriteAllBytes(path, data);
    }

    private static SosWireException Error(SosFrame frame, string action)
    {
        var hint = SosWireClient.Codes.TryGetValue(frame.Code, out var h) ? h : "";
        return new SosWireException($"{action}失败：SOS 返回 {frame.Code}" + (hint.Length > 0 ? $"（{hint}）" : ""), frame.Code);
    }
}
