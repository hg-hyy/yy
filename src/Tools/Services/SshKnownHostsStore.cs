using Renci.SshNet;
using System.Text;
using System.Text.Json;

namespace Tools.Services;

/// <summary>主机密钥校验结果。</summary>
public enum SshHostKeyDecision
{
    /// <summary>与已记录/显式配置的指纹一致。</summary>
    Matched,
    /// <summary>首次连接，已记录指纹（TOFU，首次使用信任）。</summary>
    FirstSeen,
    /// <summary>指纹不一致，连接必须被拒绝。</summary>
    Mismatch
}

public sealed record SshHostKeyVerification(
    SshHostKeyDecision Decision,
    string ActualFingerprint,
    string? KnownFingerprint,
    string StorePath);

/// <summary>
/// 主机密钥指纹库（known_hosts 的最小实现）。
///
/// 原实现直接 `new SshClient(ip, user, pwd)`，SSH.NET 默认接受任何主机密钥 ——
/// 同一网段内只要能抢先应答 ARP/DNS，就能冒充升级目标并拿到密码。这里做两件事：
/// 1. 显式指纹优先：配置了 `SHA256:...` 就必须完全一致；
/// 2. 未配置时首次记录、之后严格比对（TOFU），篡改会直接拒绝连接。
///
/// 存储位置：{BaseDirectory}\TestStudio\ssh-known-hosts.json，与 config.json、PackageCache 等
/// 运行数据同目录，拷走程序目录即可带走已信任的主机；目录不可写（如装在 Program Files）时
/// 自动退回 %APPDATA%\TestStudio\ssh-known-hosts.json，旧位置的记录会一次性迁移过来。
/// 指纹变化时日志会同时打印“期望/实际”，便于和服务器管理员核对。
/// </summary>
public static class SshKnownHostsStore
{
    private static readonly object SyncRoot = new();

    /// <summary>应用运行数据根目录（<see cref="Core.Services.DataRoot.Resolve"/>：默认 %USERPROFILE%\TestStudio）。</summary>
    public static string DataDirectory =>
        Core.Services.DataRoot.Resolve();

    /// <summary>主机密钥库：&lt;数据根&gt;\ssh-known-hosts.json。</summary>
    public static string DefaultFilePath =>
        Path.Combine(DataDirectory, "ssh-known-hosts.json");

    /// <summary>旧版位置，仅用于迁移已有记录 / 运行目录不可写时兜底。</summary>
    public static string LegacyFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TestStudio", "ssh-known-hosts.json");

    /// <summary>把 ssh 风格的指纹归一化：去掉前缀、空格、Padding；MD5 统一为小写十六进制。</summary>
    public static string NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return string.Empty;

        string value = fingerprint.Trim();

        if (value.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
            value = value["SHA256:".Length..].Trim();
        else if (value.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase))
            value = value["MD5:".Length..].Trim();

        value = value.Replace(" ", string.Empty);
        return value.TrimEnd('=');
    }

    /// <summary>把实际 SHA256/MD5 指纹与用户填写的指纹比较。自动识别 SHA256(base64) 与 MD5(hex/冒号)。</summary>
    public static bool FingerprintEquals(string expected, string actualSha256, string actualMd5)
    {
        string normalizedExpected = NormalizeFingerprint(expected);
        if (normalizedExpected.Length == 0) return false;

        bool looksLikeMd5 =
            normalizedExpected.Contains(':') ||
            (normalizedExpected.Length == 32 && normalizedExpected.All(Uri.IsHexDigit));

        if (looksLikeMd5)
        {
            string expectedHex = normalizedExpected.Replace(":", string.Empty).ToLowerInvariant();
            string actualHex = NormalizeFingerprint(actualMd5).Replace(":", string.Empty).ToLowerInvariant();
            return CryptographicEquals(expectedHex, actualHex);
        }

        string expectedSha = NormalizeFingerprint(normalizedExpected);
        string actualSha = NormalizeFingerprint(actualSha256);
        return CryptographicEquals(expectedSha, actualSha);
    }

    /// <summary>
    /// 校验主机密钥。`pinnedFingerprint` 非空时只认它；否则查指纹库，首次连接写入。
    /// `actualMd5` 用于兼容管理员填写 MD5 指纹（SSH.NET 同时提供 SHA256 与 MD5）。
    /// </summary>
    public static SshHostKeyVerification Verify(
        string hostKey,
        string actualSha256,
        string? pinnedFingerprint = null,
        string? storePath = null,
        Action<string>? log = null,
        string? actualMd5 = null)
    {
        string path = ResolveStorePath(storePath);
        string? pinned = string.IsNullOrWhiteSpace(pinnedFingerprint)
            ? null
            : pinnedFingerprint.Trim();

        if (pinned != null)
        {
            // 显式配置时不再写库：管理员就是唯一真源
            bool match = FingerprintEquals(pinned, actualSha256, actualMd5 ?? string.Empty);
            return new SshHostKeyVerification(
                match ? SshHostKeyDecision.Matched : SshHostKeyDecision.Mismatch,
                NormalizeFingerprint(actualSha256),
                NormalizeFingerprint(pinned),
                path);
        }

        lock (SyncRoot)
        {
            Dictionary<string, string> known = ReadStore(path);
            string? recorded = known.TryGetValue(hostKey, out string? value) ? value : null;

            if (recorded != null)
            {
                bool match = CryptographicEquals(
                    NormalizeFingerprint(recorded),
                    NormalizeFingerprint(actualSha256));

                return new SshHostKeyVerification(
                    match ? SshHostKeyDecision.Matched : SshHostKeyDecision.Mismatch,
                    NormalizeFingerprint(actualSha256),
                    NormalizeFingerprint(recorded),
                    path);
            }

            known[hostKey] = NormalizeFingerprint(actualSha256);
            WriteStore(path, known, log);

            return new SshHostKeyVerification(
                SshHostKeyDecision.FirstSeen,
                NormalizeFingerprint(actualSha256),
                null,
                path);
        }
    }

    /// <summary>给 SshClient / SftpClient 挂上校验策略。</summary>
    public static void Attach(
        BaseClient client,
        string hostKey,
        string? pinnedFingerprint,
        Action<string>? log,
        string? storePath = null)
    {
        client.HostKeyReceived += (_, e) =>
        {
            try
            {
                SshHostKeyVerification result = Verify(
                    hostKey,
                    e.FingerPrintSHA256,
                    pinnedFingerprint,
                    storePath,
                    log,
                    e.FingerPrintMD5);

                switch (result.Decision)
                {
                    case SshHostKeyDecision.Matched:
                        e.CanTrust = true;
                        break;

                    case SshHostKeyDecision.FirstSeen:
                        e.CanTrust = true;
                        log?.Invoke(
                            $"[SSH安全] 首次连接 {hostKey}，已记录主机密钥 SHA256:{result.ActualFingerprint}。"
                            + $"若与服务器管理员提供的不一致，请删除 {result.StorePath} 后重新连接。");
                        break;

                    case SshHostKeyDecision.Mismatch:
                        e.CanTrust = false;
                        log?.Invoke(
                            $"[SSH安全] 主机密钥校验失败：{hostKey} 期望 {result.KnownFingerprint}，"
                            + $"实际 SHA256:{result.ActualFingerprint}。连接已拒绝，可能存在中间人攻击。"
                            + $"确认服务器已重装/换密钥后，请删除 {result.StorePath} 中对应条目。");
                        break;
                }
            }
            catch (Exception ex)
            {
                // 校验器自身异常时宁可拒绝，也不能放行
                e.CanTrust = false;
                log?.Invoke($"[SSH安全] 主机密钥校验异常，已拒绝连接：{ex.Message}");
            }
        };
    }

    /// <summary>读取测试 / 诊断用：返回已记录的指纹（不存在返回 null）。</summary>
    public static string? GetRecorded(string hostKey, string? storePath = null)
    {
        lock (SyncRoot)
        {
            return ReadStore(ResolveStorePath(storePath)).TryGetValue(hostKey, out string? value)
                ? value
                : null;
        }
    }

    /// <summary>
    /// 解析实际使用的库路径：
    /// 显式指定（测试/诊断）优先；否则用程序目录，并把旧版 %APPDATA% 记录迁移过来；
    /// 程序目录不可写时退回旧位置，避免每次连接都当“首次”而失去比对能力。
    /// </summary>
    private static string ResolveStorePath(string? storePath)
    {
        if (!string.IsNullOrWhiteSpace(storePath)) return storePath;

        string primary = DefaultFilePath;

        try
        {
            if (!File.Exists(primary) && File.Exists(LegacyFilePath))
            {
                string? dir = Path.GetDirectoryName(primary);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(LegacyFilePath, primary, overwrite: false);
            }

            return primary;
        }
        catch
        {
            // 并发迁移时另一个线程已建好主库 → 用主库；运行目录只读（例如装在 Program Files）→ 退回归档位置
            return File.Exists(primary)
                ? primary
                : File.Exists(LegacyFilePath) ? LegacyFilePath : primary;
        }
    }

    private static Dictionary<string, string> ReadStore(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.Ordinal);

            string json = File.ReadAllText(path, Encoding.UTF8);
            Dictionary<string, string>? data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return data ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            // 文件损坏时按空库处理；新一轮连接会重新记录
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static bool WriteStore(string path, Dictionary<string, string> data, Action<string>? log)
    {
        if (TryWriteStore(path, data, out string error)) return true;

        // 程序目录不可写（只读介质 / Program Files）时退回 %APPDATA%，保证下次仍能比对指纹
        if (string.Equals(path, DefaultFilePath, StringComparison.OrdinalIgnoreCase))
        {
            string fallback = LegacyFilePath;
            if (TryWriteStore(fallback, data, out _))
            {
                log?.Invoke($"[SSH安全] 运行目录不可写，主机密钥库已改存 {fallback}。");
                return true;
            }

            log?.Invoke(
                $"[SSH安全] 无法写入主机密钥库 {path} 与备用位置 {fallback}：{error}。"
                + "本次仍信任，但下次无法比对。");
            return false;
        }

        log?.Invoke($"[SSH安全] 无法写入主机密钥库 {path}：{error}。本次仍信任，但下次无法比对。");
        return false;
    }

    /// <summary>原子写入：先写 .tmp 再替换，避免断电/并发产生半截 JSON。</summary>
    private static bool TryWriteStore(string path, Dictionary<string, string> data, out string error)
    {
        error = string.Empty;

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string temp = path + ".tmp";
            string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temp, json, Encoding.UTF8);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool CryptographicEquals(string a, string b)
    {
        if (a.Length != b.Length) return false;

        int diff = 0;
        for (int i = 0; i < a.Length; i++)
            diff |= a[i] ^ b[i];
        return diff == 0;
    }
}
