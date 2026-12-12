using Microsoft.Agents.AI;
using System.Diagnostics;
using System.Text.Json;

namespace Agent.Tools;

public static class SubprocessScriptRunner
{
    public static async Task<object?> RunAsync(
        AgentFileSkill skill,
        AgentFileSkillScript script,
        JsonElement? arguments,
        IServiceProvider? serviceProvider,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(script.FullPath))
            return $"Error: Script file not found: {script.FullPath}";

        string? interpreter = Path.GetExtension(script.FullPath) switch
        {
            ".py" => "python",
            ".js" => "node",
            ".mjs" => "node",   // 技能脚本一律 ESM(draw.mjs / verify.mjs)
            ".cjs" => "node",
            ".sh" => "bash",
            ".ps1" => "pwsh",
            ".bat" => "cmd",
            _ => null
        };

        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(script.FullPath) ?? "."
        };

        if (interpreter is not null)
        {
            startInfo.FileName = interpreter;
            startInfo.ArgumentList.Add(script.FullPath);
        }
        else
        {
            startInfo.FileName = script.FullPath;
        }

        if (arguments.HasValue && arguments.Value.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in arguments.Value.EnumerateObject())
            {
                startInfo.ArgumentList.Add($"--{prop.Name}");
                startInfo.ArgumentList.Add(prop.Value.ToString());
            }
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
                return $"Error: Failed to start process '{script.Name}'";

            // ★★★ 2026-11-17:两路必须**先都开始读**再等.
            //   旧写法是 `await stdout.ReadToEndAsync()` 然后才读 stderr —— 脚本往 stderr
            //   写超过管道缓冲(Windows 约 4KB)时,子进程阻塞在写 stderr,
            //   而我们正阻塞在等 stdout 关闭 ⇒ 双方互等,直到取消/用户强停.
            //   典型触发场景:脚本跑了 dotnet build 或 npm install,warning 一大片.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            string output = await stdoutTask;
            string error = await stderrTask;
            await process.WaitForExitAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(error))
                output += $"\n{error}";

            return string.IsNullOrWhiteSpace(output) ? "(no output)" : output.Trim();
        }
        catch (Exception ex)
        {
            return $"Error executing script '{script.Name}': {ex.Message}";
        }
        finally
        {
            process?.Dispose();
        }
    }
}

