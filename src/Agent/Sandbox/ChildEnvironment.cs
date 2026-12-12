namespace Agent.Sandbox;

/// <summary>
/// 子进程的环境变量**白名单**(2026-11-18,审计阶段三第 7 条).
///
/// <para><b>为什么是白名单而不是黑名单</b>:黑名单永远漏(今天是 <c>AWS_SECRET_ACCESS_KEY</c>,
/// 明天是 <c>GH_TOKEN</c>,<c>OPENAI_API_KEY</c>,某个 SDK 自己发明的前缀).而"跑模型生成的代码"
/// 这个场景里,**任何**凭据都不该出现在子进程环境里.白名单漏一条的代价是"某个变量没传进去",
/// 黑名单漏一条的代价是"密钥进了别人的进程"——两者不对称.</para>
///
/// <para><b>边界要说清</b>:这**不是**操作系统沙箱.它能保证"环境里没有凭据",
/// 不能保证"代码读不到磁盘上其它文件"或"连不上网".真正的隔离要么靠远程主机执行,
/// 要么靠容器;本仓不做.措辞必须与能力一致(见 <c>RunPythonSandbox</c> 的描述).</para>
/// </summary>
public static class ChildEnvironment
{
    /// <summary>允许透传的变量:只放"进程能跑起来"所需的那些,一个凭据都不给.</summary>
    public static readonly string[] AllowedKeys =
    [
        "PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER",
        "OS", "TEMP", "TMP", "LANG", "HOME", "USERPROFILE",
    ];

    /// <summary>
    /// 构造子进程环境:白名单透传 + 把临时目录指到沙箱内部.
    /// <para>TEMP/TMP 指进沙箱是有意的:Python 的 <c>tempfile</c>,pip 的构建缓存都会落到那里,
    /// 于是"这次运行产生的文件"都能在沙箱目录里被列出来(产物可见,才算跑得明白).</para>
    /// </summary>
    public static Dictionary<string, string?> Build(string tempDir)
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in AllowedKeys)
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(value)) env[key] = value;
        }

        if (!string.IsNullOrWhiteSpace(tempDir))
        {
            env["TEMP"] = tempDir;
            env["TMP"] = tempDir;
            // HOME/USERPROFILE 也指进沙箱:否则 ~/.aws,~/.netrc 这类默认凭据路径仍然可达
            env["HOME"] = tempDir;
            env["USERPROFILE"] = tempDir;
        }

        // Python 专用:不吃用户 site-packages,统一编码,不落 .pyc
        env["PYTHONNOUSERSITE"] = "1";
        env["PYTHONIOENCODING"] = "utf-8";
        env["PYTHONDONTWRITEBYTECODE"] = "1";

        return env;
    }

    /// <summary>该变量名是否是凭据类(用于测试与文档:白名单里出现它就算违规).</summary>
    public static bool LooksLikeSecretKey(string? key)
    {
        var k = (key ?? "").Trim().ToUpperInvariant();
        if (k.Length == 0) return false;

        return k.Contains("TOKEN") || k.Contains("SECRET") || k.Contains("PASSWORD")
            || k.Contains("PASSWD") || k.Contains("APIKEY") || k.Contains("API_KEY")
            || k.Contains("ACCESS_KEY") || k.StartsWith("AWS_", StringComparison.Ordinal)
            || k.StartsWith("OPENAI_", StringComparison.Ordinal)
            || k.StartsWith("ANTHROPIC_", StringComparison.Ordinal)
            || k.StartsWith("AZURE_", StringComparison.Ordinal)
            || k == "SSH_AUTH_SOCK";
    }
}
