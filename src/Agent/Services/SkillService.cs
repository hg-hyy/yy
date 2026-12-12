using Agent.Providers;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using SQLitePCL;
using System.Diagnostics;
using System.Text;


namespace Agent.Services;

public class SkillService : ISkillService
{
    private readonly IStorageService _storage;
    private readonly IStudioInterface _studioInterface;
    private readonly ILogService _logService;

    public SkillService(IStorageService storage, IStudioInterface studioInterface, ILogService logService)
    {
        _storage = storage;
        _studioInterface = studioInterface;
        _logService = logService;
        EnsureDefaultSkills();
    }

    /// <summary>
    /// 脚本执行上限.skill 脚本是"跑完就返回"的短任务,卡住的通常是等输入 / 等网络 / 等锁.
    /// <para>★★ 2026-11-17:没有这个上限时,三处 <c>WaitForExitAsync()</c> 都不带令牌——
    /// 一个卡死的脚本会让整轮对话永远停在"正在执行",用户点停止也无效(没有可取消的令牌),
    /// 只能强杀进程.这是"工具挂住"类报障里最容易被忽略的一条.</para>
    /// </summary>
    private const int ScriptTimeoutMinutes = 10;

    /// <summary>等子进程退出;超时杀掉整棵进程树并返回 false.</summary>
    private static async Task<bool> WaitWithTimeoutAsync(Process proc)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(ScriptTimeoutMinutes));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }

    /// <summary>进程被杀后把两路读取任务观察掉(未观察的异常会变成 UnobservedTaskException).</summary>
    private static async Task ObserveQuietlyAsync(params Task<string>[] reads)
    {
        try { await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
    }

    /// <summary>
    /// 统一执行入口.
    /// - ImplementationScript 是文件名(.py/.ps1 等)→ 去 Scripts/ 找物理文件
    /// - ImplementationScript 是内联脚本代码            → 写临时文件后执行
    /// </summary>
    public async Task<string> ExecuteDynamicSkillAsync(
        SkillModel skill,
        string toolArgsJson,
        IStudioInterface studioInterface,
        IStorageService storage)
    {
        if (skill == null) return "错误: 技能定义为空。";

        try
        {
            // ── 解析 AI 传来的参数 ──────────────────────────────
            var options = new System.Text.Json.JsonSerializerOptions
            { PropertyNameCaseInsensitive = true };
            var args = System.Text.Json.JsonSerializer
                .Deserialize<Dictionary<string, object>>(toolArgsJson, options)
                ?? new Dictionary<string, object>();

            // ── 构建环境变量(C# 上下文注入 Python)────────────
            var env = new Dictionary<string, string>
            {
                ["WORKSPACE_ROOT"] = storage.WorkspaceRoot,
                ["PRODUCT_NAME"] = studioInterface.CurrentProductModel?.ProductName ?? "Default",
                ["PRODUCT_VERSION"] = studioInterface.CurrentVersionModel?.VersionNumber ?? "v1.0",
                ["PYTHONIOENCODING"] = "utf-8",   // ✅ 解决中文乱码,不改 sys.stdout
                ["PYTHONUTF8"] = "1"
            };

            // 把 AI 参数注入环境变量(key 转大写)
            foreach (var kv in args)
            {
                string val = kv.Value is System.Text.Json.JsonElement e
                    ? e.GetRawText().Trim('"')
                    : kv.Value?.ToString() ?? "";
                env[kv.Key.ToUpper()] = val;
            }

            // ── 判断:文件引用 还是 内联脚本 ───────────────────
            string script = skill.ImplementationScript?.Trim() ?? "";
            bool isFile = IsScriptFileName(script);

            string scriptPathOrContent;

            if (isFile)
            {
                // 情况 A:去 Scripts/ 目录找物理文件
                string scriptsDir = Path.Combine(
                    storage.GetFolder("", "", FolderCategory.SkillTemplates),
                    "Scripts");

                scriptPathOrContent = Path.Combine(scriptsDir, script);

                if (!File.Exists(scriptPathOrContent))
                    return $"错误: 找不到脚本文件 [{script}]，" +
                           $"请确认文件存在于 SkillTemplates/Scripts/ 目录下。";
            }
            else
            {
                // 情况 B:内联脚本,直接用脚本内容
                if (string.IsNullOrWhiteSpace(script))
                    return "错误: ImplementationScript 为空，无法执行。";

                scriptPathOrContent = script;
            }

            // ── 按类型分发引擎 ──────────────────────────────────
            return skill.ImplementationType?.ToUpper() switch
            {
                "PYTHON" => await RunEngineAsync("python", scriptPathOrContent, env, isFile, Encoding.UTF8, ".py"),
                "POWERSHELL" => await RunPowerShellAsync(scriptPathOrContent, env, isFile),
                "JAVASCRIPT" or
                "NODE" => await RunEngineAsync("node", scriptPathOrContent, env, isFile, Encoding.UTF8, ".js"),
                "BAT" or "CMD" => await RunBatAsync(scriptPathOrContent, env, isFile),
                _ => $"错误: 不支持的执行类型 [{skill.ImplementationType}]"
            };
        }
        catch (Exception ex)
        {
            return $"技能执行异常: {ex.Message}";
        }
    }

    // ── 判断是文件名还是内联代码 ─────────────────────────────
    /// <summary>
    /// 如果字符串以已知脚本扩展名结尾,视为文件名引用;否则视为内联脚本.
    /// </summary>
    private static bool IsScriptFileName(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;

        // 文件名不含换行,内联脚本通常含换行或超过 100 字符且含关键字
        if (input.Contains('\n') || input.Contains('\r')) return false;

        string lower = input.ToLower();
        return lower.EndsWith(".py") || lower.EndsWith(".ps1") ||
               lower.EndsWith(".js") || lower.EndsWith(".bat") ||
               lower.EndsWith(".cmd");
    }

    // ── 通用进程引擎 ─────────────────────────────────────────
    /// <param name="exe">可执行文件名,如 "python"</param>
    /// <param name="scriptOrPath">文件路径 或 内联脚本内容</param>
    /// <param name="env">环境变量</param>
    /// <param name="isFile">true=物理文件,false=内联脚本(需写临时文件)</param>
    /// <param name="encoding">脚本/输出编码</param>
    /// <param name="tempExt">临时文件扩展名</param>
    private async Task<string> RunEngineAsync(
        string exe,
        string scriptOrPath,
        Dictionary<string, string> env,
        bool isFile,
        Encoding encoding,
        string tempExt = ".py")
    {
        string workFile = isFile
            ? scriptOrPath   // 直接用物理路径
            : Path.Combine(Path.GetTempPath(), $"ai_skill_{Guid.NewGuid():N}{tempExt}");
        bool needDelete = !isFile;

        try
        {
            // 内联脚本:写入临时文件
            if (!isFile)
                await File.WriteAllTextAsync(workFile, scriptOrPath, encoding);

            var si = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"\"{workFile}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding
            };

            foreach (var kv in env)
                si.EnvironmentVariables[kv.Key] = kv.Value ?? "";

            using var proc = Process.Start(si);
            if (proc == null) return $"错误: 无法启动 [{exe}]。";

            // 并发读取 stdout / stderr,防止缓冲区死锁
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!await WaitWithTimeoutAsync(proc))
            {
                await ObserveQuietlyAsync(outTask, errTask);
                return $"[脚本超时] 超过 {ScriptTimeoutMinutes} 分钟未结束，已终止进程树。请缩小脚本范围，或改用后台任务执行。";
            }

            string stdout = await outTask;
            string stderr = await errTask;

            _logService.AddLog("SkillService",
                $"[{exe}] exit={proc.ExitCode} stdout={stdout.Length}chars stderr={stderr.Length}chars", "debug");

            if (!string.IsNullOrWhiteSpace(stderr) && string.IsNullOrWhiteSpace(stdout))
                return $"[脚本报错]:\n{stderr.Trim()}";

            if (!string.IsNullOrWhiteSpace(stderr))
                return $"[输出]:\n{stdout.Trim()}\n[警告]:\n{stderr.Trim()}";

            return string.IsNullOrWhiteSpace(stdout)
                ? "脚本执行完成，但无任何输出。请检查脚本逻辑或环境变量是否正确。"
                : stdout.Trim();
        }
        catch (Exception ex)
        {
            return $"[引擎调用异常]: {ex.Message}";
        }
        finally
        {
            if (needDelete && File.Exists(workFile))
                File.Delete(workFile);
        }
    }

    // PowerShell 特殊:需要额外参数前缀
    private async Task<string> RunPowerShellAsync(
        string scriptOrPath, Dictionary<string, string> env, bool isFile)
    {
        if (isFile)
        {
            // 物理文件:用 -File 参数
            string workFile = scriptOrPath;
            var si = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{workFile}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var kv in env) si.EnvironmentVariables[kv.Key] = kv.Value ?? "";

            using var proc = Process.Start(si)!;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!await WaitWithTimeoutAsync(proc))
            {
                await ObserveQuietlyAsync(outTask, errTask);
                return $"[脚本超时] 超过 {ScriptTimeoutMinutes} 分钟未结束，已终止进程树。请缩小脚本范围，或改用后台任务执行。";
            }

            string stdout = await outTask;
            string stderr = await errTask;

            if (!string.IsNullOrWhiteSpace(stderr) && string.IsNullOrWhiteSpace(stdout))
                return $"[PS报错]:\n{stderr.Trim()}";

            return string.IsNullOrWhiteSpace(stdout) ? "执行完成，无输出。" : stdout.Trim();
        }
        else
        {
            // 内联脚本:写临时 .ps1 文件
            return await RunEngineAsync(
                "powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File",  // 占位,实际由 RunEngineAsync 拼路径
                env, false, Encoding.Unicode, ".ps1");
            // ↑ 注意:PowerShell 内联走的是 Unicode 编码的临时文件
        }
    }

    // BAT/CMD:需要 GB2312 处理中文
    private async Task<string> RunBatAsync(
        string scriptOrPath, Dictionary<string, string> env, bool isFile)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding gb2312;
        try { gb2312 = Encoding.GetEncoding("GB2312"); }
        catch { gb2312 = Encoding.UTF8; }

        string workFile = isFile
            ? scriptOrPath
            : Path.Combine(Path.GetTempPath(), $"ai_skill_{Guid.NewGuid():N}.bat");
        bool needDelete = !isFile;

        try
        {
            if (!isFile)
            {
                // ✅ 修复1:确保换行符是真正的 CRLF
                //    JSON 反序列化后 \n 已经是 0x0A,但 BAT 文件需要 CRLF
                string normalized = scriptOrPath
                    .Replace("\\n", "\n")   // 处理意外的字面量 \n
                    .Replace("\r\n", "\n")  // 统一换行
                    .Replace("\n", "\r\n"); // 转为 CRLF

                // ✅ 修复2:BAT 文件用 GB2312 写入,避免中文乱码
                await File.WriteAllTextAsync(workFile, normalized, gb2312);

                _logService.AddLog("SkillService",
                    $"BAT 临时文件: {workFile}\n内容:\n{normalized}", "debug");
            }

            // ✅ 修复3:cmd /c 加引号,处理路径含空格的情况
            var si = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{workFile}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = gb2312,
                StandardErrorEncoding = gb2312,
            };

            foreach (var kv in env)
                si.EnvironmentVariables[kv.Key] = kv.Value ?? "";

            using var proc = Process.Start(si);
            if (proc == null) return "错误: 无法启动 cmd.exe";

            // ✅ 修复4:并发读 stdout/stderr,防止缓冲区死锁
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!await WaitWithTimeoutAsync(proc))
            {
                await ObserveQuietlyAsync(outTask, errTask);
                return $"[脚本超时] 超过 {ScriptTimeoutMinutes} 分钟未结束，已终止进程树。请缩小脚本范围，或改用后台任务执行。";
            }

            string stdout = await outTask;
            string stderr = await errTask;

            _logService.AddLog("SkillService",
                $"BAT exit={proc.ExitCode} " +
                $"stdout={stdout.Length}chars stderr={stderr.Length}chars", "debug");

            if (!string.IsNullOrWhiteSpace(stderr) && string.IsNullOrWhiteSpace(stdout))
                return $"[BAT报错]:\n{stderr.Trim()}";

            if (!string.IsNullOrWhiteSpace(stderr))
                return $"[输出]:\n{stdout.Trim()}\n[警告]:\n{stderr.Trim()}";

            return string.IsNullOrWhiteSpace(stdout)
                ? $"脚本执行完成（exit={proc.ExitCode}），无输出。"
                : stdout.Trim();
        }
        catch (Exception ex)
        {
            return $"[BAT执行异常]: {ex.Message}";
        }
        finally
        {
            if (needDelete && File.Exists(workFile))
                File.Delete(workFile);
        }
    }

    // ── BuildSkillContext(给 System Prompt 注入)───────────
    public string BuildSkillContext(IEnumerable<string> skillIds)
    {
        var sb = new StringBuilder();

        foreach (var id in skillIds)
        {
            var skill = _storage.GetSkill(id);
            if (skill?.IsEnabled != true) continue;

            if (skill.IsKnowledgeSkill)
            {
                // Markdown 技能:整段注入为"专家知识"
                sb.AppendLine($"\n### 专家知识: {skill.Name}");
                if (!string.IsNullOrEmpty(skill.Description))
                    sb.AppendLine($"> {skill.Description}");
                sb.AppendLine();
                sb.AppendLine(skill.Content);
                sb.AppendLine("---");
            }
            else if (!string.IsNullOrEmpty(skill.Content))
            {
                // JSON 技能的补充说明
                sb.AppendLine($"\n### 技能参考: {skill.Name}");
                sb.AppendLine(skill.Content);
                sb.AppendLine("---");
            }
        }

        return sb.ToString();
    }

    // ── 默认技能:overlay 迁移 ────────────────────────────────
    /// <summary>
    /// ★ 2026-11-03 改为 overlay 分发:<b>不再把工作区整包复制成默认技能的副本</b>.
    /// 发行库 <c>{BaseDirectory}/TestStudio/DefaultSkills</c> 现在作为第二棵技能根直接参与扫描
    /// (见 SkillLibrary.ResolveRoots),产品升级 = 技能升级,零拷贝,零漂移.
    ///
    /// 本方法只负责把**历史遗留**的工作区整包副本收敛掉:
    /// 1) 本地内容与发行库当前内容逐文件一致 → 挪进 <c>_legacy/&lt;name&gt;-&lt;时间戳&gt;</c>
    ///    让位发行库(可回滚,不删文件,且不会丢任何用户写的东西);
    /// 2) 其余一律保留本地生效:"用户改过"与"内置升级后本地停留在旧版"在没有历史记录时
    ///    无法区分,判错就要静默还原用户的东西 —— 宁可留着旧版并提示"卸载本地副本即可回落内置".
    ///    首次遇到当场写基线戳(Origin=builtin)冻结现状;此后内置再出新版本只提醒,不覆盖.
    ///    基线 Origin == "installed"(用户用 InstallSkill/CreateSkill 主动装的同名技能)永不参与让位.
    /// 3) JSON 动态技能仍按老规则播种(那是工作区级可编辑状态,不是技能包).
    /// </summary>
    private void EnsureDefaultSkills()
    {
        if (_storage.CurrentWorkspace==null)
        {
            return;
        }
        string skillsPath = _storage.GetFolder("", "", FolderCategory.SkillTemplates);
        // ★ 2026-10-28 路径铁律:默认 skill 放 {BaseDirectory}/TestStudio/DefaultSkills
        //   (与 StorageService.AppDataRoot = BaseDirectory/TestStudio 同根).
        string templatePath = SkillPaths.ReleaseRoot;

        if (Directory.Exists(templatePath))
        {
            foreach (var dir in Directory.GetDirectories(templatePath))
            {
                if (!File.Exists(Path.Combine(dir, "SKILL.md"))) continue;
                string name = Path.GetFileName(dir);
                string dest = Path.Combine(skillsPath, name);
                if (!Directory.Exists(dest)) continue; // 没有遗留副本:发行库直接生效

                try
                {
                    var baseline = SkillLibrary.ReadBaseline(dest);
                    var builtinVersion = ReadSkillVersion(Path.Combine(dir, "SKILL.md"));

                    switch (SkillLibrary.ClassifyOverlay(dest, dir))
                    {
                        case SkillLibrary.OverlayState.PristineMirror:
                            var legacy = Path.Combine(skillsPath, SkillPaths.LegacyFolderName,
                                $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
                            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
                            Directory.Move(dest, legacy);
                            _logService.AddLog("SkillService",
                                $"技能[{name}]旧镜像让位发行库（原副本移至 {legacy}）", "info");
                            break;

                        case SkillLibrary.OverlayState.Modified:
                            if (baseline == null)
                            {
                                SkillLibrary.WriteBaseline(dest, new SkillLibrary.SkillBaseline
                                {
                                    Name = name,
                                    Version = builtinVersion,
                                    Origin = "builtin",
                                    WrittenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                    Files = SkillLibrary.FingerprintDir(dest),
                                });
                                _logService.AddLog("SkillService",
                                    $"技能[{name}]本地副本与内置 v{builtinVersion} 不同（你改过，或停留在旧版），" +
                                    "已按本地生效并冻结基线；要用内置版本请卸载本地副本", "info");
                            }
                            else if (baseline.Origin == "builtin"
                                && !string.Equals(baseline.Version, builtinVersion, StringComparison.Ordinal))
                            {
                                // 内置又出了新版本:只提醒,不覆盖本地(覆盖 = 赌用户没改过,赌不起)
                                SkillLibrary.WriteBaseline(dest, baseline with
                                {
                                    Version = builtinVersion,
                                    WrittenAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                });
                                _logService.AddLog("SkillService",
                                    $"技能[{name}]内置已发布新版本（本地副本继续生效；卸载本地副本即升级到该版本）",
                                    "info");
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logService.AddLog("SkillService", $"技能[{name}]overlay 迁移失败: {ex.Message}", "error");
                }
            }

            // JSON 动态技能:只在目录为空时播种
            if (!Directory.GetFiles(skillsPath, "*.json").Any())
            {
                foreach (var file in Directory.GetFiles(templatePath, "*.json"))
                    File.Copy(file, Path.Combine(skillsPath, Path.GetFileName(file)), overwrite: true);
            }
        }
    }

    /// <summary>读 SKILL.md frontmatter 的 version(缺省空串).</summary>
    private static string ReadSkillVersion(string skillMdPath)
    {
        try
        {
            return SkillLibrary.TryParseFrontmatter(File.ReadAllText(skillMdPath), out _, out _, out var ver)
                ? ver : "";
        }
        catch { return ""; }
    }
}
