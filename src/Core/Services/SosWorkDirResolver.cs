namespace Core.Services;

/// <summary>
/// 校验 / 自愈 SOS 工作区目录。
///
/// <para><b>为什么需要它：</b>工作区路径是持久化在 <c>config.json</c> 里的一个绝对路径，
/// 默认值是 <c>D:\SosWorkDir</c>。换一台机器（或那块盘被拔掉、盘符被改）之后，这个路径
/// 指向一个**根本不存在的盘**，于是「查看 / 编辑 / 签出 / 获取最新版」全部在
/// <c>Directory.CreateDirectory</c> 或 <c>File.WriteAllBytes</c> 上抛
/// <c>DirectoryNotFoundException</c>。异常被各处的 try/catch 吞进日志，
/// 界面上的表现就是「点了没反应」——非常难查。</para>
///
/// <para><b>判据：</b>盘符存在、目录能建、能写一个探针文件。三者都过才算可用。
/// 不可用就回退到「我的文档\SoS工作区」，并把新路径回写给调用方去持久化。</para>
/// </summary>
public static class SosWorkDirResolver
{
    /// <summary>回退落点：用户文档目录下的固定名字（中文名对用户可见，方便手动去翻）</summary>
    public static string FallbackPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SoS工作区");

    /// <summary>第二级回退：文档目录也不可写时（重定向到不可用网络盘这类），落到本机 AppData</summary>
    public static string LocalFallbackPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "TestStudio", "SosWorkDir");

    /// <summary>
    /// 这个路径现在能不能当工作区用。
    /// <para>注意 <c>Directory.Exists("D:\\")</c> 在 D 盘不存在时就返回 false ——
    /// 这是判「盘没了」最省事的办法，不需要 <see cref="DriveInfo"/> 枚举。</para>
    /// </summary>
    public static bool IsUsable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            var full = Path.GetFullPath(path.Trim());

            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return false;

            if (Directory.Exists(full))
            {
                // 目录在也可能只读（比如映射了一个只读共享）：真写一个探针才算数
                var probe = Path.Combine(full, $".sos-probe-{Environment.ProcessId}");
                File.WriteAllText(probe, "probe");
                File.Delete(probe);
                return true;
            }

            // 目录还不存在：只要盘在、且父目录能建出来就算可用（建目录交给 Resolve）
            return Directory.Exists(Path.GetDirectoryName(full)) && CanCreate(full);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 拿到一个**确定可用**的工作区目录。
    /// <paramref name="note"/> 非空表示发生了回退，调用方应当提示用户并持久化新路径。
    /// </summary>
    public static string Resolve(string? configured, out string? note)
    {
        note = null;

        var wanted = (configured ?? "").Trim();
        if (IsUsable(wanted))
        {
            EnsureDirectory(wanted);
            return wanted;
        }

        var reason = DescribeProblem(wanted);

        var fallback = FallbackPath;
        if (!IsUsable(fallback))
        {
            var second = LocalFallbackPath;
            if (!IsUsable(second))
            {
                // 三个都不行：至少把目录建出来，让后续操作能给出准确的错误
                TryCreate(second);
                note = $"{reason}，回退目录 {fallback} 也不可用，暂用 {second}";
                return second;
            }
            fallback = second;
        }

        EnsureDirectory(fallback);
        note = $"{reason}，已自动改用 {fallback}";
        return fallback;
    }

    /// <summary>把「这个路径怎么了」说清楚，别只甩一句「不可用」</summary>
    public static string DescribeProblem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "工作区未设置";

        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return $"工作区路径无效：{path}";
            if (!Directory.Exists(root)) return $"工作区所在磁盘不存在：{root.TrimEnd('\\')}（原工作区 {path}）";
            return $"工作区目录无法写入：{path}";
        }
        catch (Exception ex)
        {
            return $"工作区路径无法解析：{path}（{ex.Message}）";
        }
    }

    private static bool CanCreate(string full)
    {
        try
        {
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent)) return false;

            var probe = Path.Combine(parent, $".sos-probe-{Environment.ProcessId}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
        }
        catch
        {
            // 建不出来不该在这里炸：上层写文件时会拿到更具体的异常
        }
    }

    private static void TryCreate(string path)
    {
        try { Directory.CreateDirectory(path); } catch { }
    }
}
