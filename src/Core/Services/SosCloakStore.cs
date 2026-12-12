namespace Core.Services;

/// <summary>
/// 「屏蔽项目」（SourceOffSite 里叫 Cloak Project）的本地登记表。
///
/// <para><b>为什么是本地：</b>cloak 在 SOS 里**没有协议指令**。2026-10-31 在测试服
/// 192.168.126.134:7555 上把 1~198 全部指令码扫了一遍：服务端对不认识的码统一回 407，
/// 认得的码先要求 <c>Project</c> 头（缺了回 404）；<c>123/124</c> 虽然回 300，但对
/// 任何输入都不校验、也不改变 101/102 的任何字节，是空实现。/ 官方客户端的协议头
/// 全集里也只有 Pin 一族（<c>Support-Pin-Status</c> / <c>Pin-Status</c> / <c>Send-Pin-Status</c>），
/// 没有任何 Cloak 头 —— 说明 cloak 是客户端自己的状态，服务端不参与。
/// 所以这里照官方客户端的行为实现：**只影响本机的递归操作**，别人看不见，也不上传。</para>
///
/// <para><b>语义：</b>与官方帮助（classichelp.chm → Cloak Project）一致 ——
/// 被屏蔽的项目在「取最新版 / 签出 / 签入 / 撤销签出 / 显示差异」这类**递归**操作里整体跳过；
/// 直接选中它做单次操作仍照常执行。</para>
/// </summary>
public static class SosCloakStore
{
    private static readonly object _lock = new();

    /// <summary>路径一律按 "$/a/b" 规范化后存，忽略大小写（Windows 侧习惯）</summary>
    private static readonly HashSet<string> _cloaked = new(StringComparer.OrdinalIgnoreCase);

    private static bool _loaded;

    /// <summary>清单落在用户配置里，不跟着工程走 —— 它本来就是「这台机器上这个人的视图偏好」</summary>
    public static string StorePath { get; private set; } = DefaultPath();

    private static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TestStudio", "sos-cloak.json");

    /// <summary>
    /// 换一份清单文件并重新加载（测试隔离用；也可用于将来按服务器分文件）。
    /// 传 null 回到默认位置。
    /// </summary>
    public static void UseStore(string? path)
    {
        lock (_lock)
        {
            _cloaked.Clear();
            _loaded = false;
            StorePath = string.IsNullOrWhiteSpace(path) ? DefaultPath() : path;
        }
    }

    /// <summary>屏蔽状态变化时通知界面刷新（树节点颜色/菜单文字）</summary>
    public static event Action? Changed;

    public static bool IsCloaked(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return false;
        EnsureLoaded();
        var key = Normalize(projectPath);
        lock (_lock) return _cloaked.Contains(key);
    }

    /// <summary>
    /// 该路径是否处在「被屏蔽的子树」里（自己或任一上级被屏蔽）。
    /// 递归遍历时用它剪枝：父项目屏蔽了，子项目不该再被逐个判断。
    /// </summary>
    public static bool IsCloakedOrUnder(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return false;
        EnsureLoaded();
        var key = Normalize(projectPath);

        lock (_lock)
        {
            if (_cloaked.Count == 0) return false;
            if (_cloaked.Contains(key)) return true;

            foreach (var cloaked in _cloaked)
            {
                if (key.Length > cloaked.Length &&
                    key.StartsWith(cloaked, StringComparison.OrdinalIgnoreCase) &&
                    key[cloaked.Length] == '/')
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>切换某个项目的屏蔽状态，返回切换后的值（true = 现在被屏蔽）</summary>
    public static bool Toggle(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return false;

        var key = Normalize(projectPath);
        if (key == "$/") return false;   // 根项目屏蔽等于什么都不做，直接拒绝

        EnsureLoaded();
        bool now;
        lock (_lock)
        {
            if (_cloaked.Contains(key)) { _cloaked.Remove(key); now = false; }
            else { _cloaked.Add(key); now = true; }
        }
        Save();
        Changed?.Invoke();
        return now;
    }

    /// <summary>取消屏蔽（供「取消屏蔽」菜单用；已不在清单里时静默返回）</summary>
    public static void Uncloak(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return;

        var key = Normalize(projectPath);
        EnsureLoaded();
        lock (_lock)
        {
            if (!_cloaked.Remove(key)) return;
        }
        Save();
        Changed?.Invoke();
    }

    public static IReadOnlyList<string> All()
    {
        EnsureLoaded();
        lock (_lock) return _cloaked.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>把 "$/a/b/" 这类输入统一成 "$/a/b"</summary>
    public static string Normalize(string projectPath)
    {
        var s = (projectPath ?? "").Trim().Replace('\\', '/');
        if (s.Length == 0) return "";
        while (s.Length > 2 && s.EndsWith('/')) s = s[..^1];
        return s;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_lock)
        {
            if (_loaded) return;
            _loaded = true;

            try
            {
                if (!File.Exists(StorePath)) return;
                var json = File.ReadAllText(StorePath);
                var list = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json);
                if (list is null) return;
                foreach (var item in list)
                {
                    var key = Normalize(item);
                    if (key.Length > 0 && key != "$/") _cloaked.Add(key);
                }
            }
            catch
            {
                // 清单坏了不该让整个模块起不来：当作没屏蔽，下次 Toggle 时重建文件
            }
        }
    }

    private static void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            List<string> snapshot;
            lock (_lock) snapshot = _cloaked.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            File.WriteAllText(StorePath,
                System.Text.Json.JsonSerializer.Serialize(snapshot,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 落盘失败只在本次会话内生效，不打断用户操作
        }
    }
}
