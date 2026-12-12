using Core.Interfaces;
using Core.Models;
using System.Net.Sockets;
using System.Text;

namespace Tools.Services;


/// <summary>
/// ClamAV 服务实现 - 通过 TCP 与 clamd 通信
/// </summary>
public class ClamAvService : IClamAvService, IDisposable
{
    private ClamAvConnectionConfig _config;
    private bool _isConnected;
    private readonly object _lock = new object();

    public bool IsConnected => _isConnected;

    public event EventHandler<ClamAvProgressEventArgs> ScanProgressChanged;
    public event EventHandler<ClamAvScanResult> FileScanCompleted;

    #region 连接管理

    public async Task<bool> ConnectAsync(ClamAvConnectionConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));

        try
        {
            var result = await PingAsync();
            _isConnected = result;
            return result;
        }
        catch
        {
            _isConnected = false;
            return false;
        }
    }

    public void Disconnect()
    {
        _isConnected = false;
    }

    public async Task<bool> PingAsync()
    {
        try
        {
            var response = await SendCommandAsync("PING");
            return response?.Trim() == "PONG";
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> GetVersionAsync()
    {
        try
        {
            var response = await SendCommandAsync("VERSION");
            return response?.Trim();
        }
        catch (Exception ex)
        {
            return $"获取版本失败: {ex.Message}";
        }
    }

    public async Task<List<ClamAvDatabaseInfo>> GetDatabaseInfoAsync()
    {
        var databases = new List<ClamAvDatabaseInfo>();

        try
        {
            var response = await SendCommandAsync("VERSION");
            if (string.IsNullOrEmpty(response)) return databases;

            // 解析版本信息中的数据库信息
            // 格式: ClamAV 0.103.8/26XXX/日期
            var parts = response.Trim().Split('/');
            if (parts.Length >= 3)
            {
                databases.Add(new ClamAvDatabaseInfo
                {
                    DatabaseName = "main",
                    Version = parts[1].Trim(),
                    LastUpdate = DateTime.TryParse(parts[2].Trim(), out var date) ? date : DateTime.Now,
                    SignatureCount = 0
                });
            }

            // 尝试获取详细统计
            var stats = await SendCommandAsync("STATS");
            if (!string.IsNullOrEmpty(stats))
            {
                // 解析 STATS 输出获取签名数量等
                ParseStatsForDatabases(stats, databases);
            }
        }
        catch
        {
            // 返回空列表
        }

        return databases;
    }

    public async Task<bool> ReloadDatabaseAsync()
    {
        try
        {
            var response = await SendCommandAsync("RELOAD");
            return response?.Trim() == "RELOADING";
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> GetStatsAsync()
    {
        try
        {
            return await SendCommandAsync("STATS");
        }
        catch (Exception ex)
        {
            return $"获取统计失败: {ex.Message}";
        }
    }

    #endregion

    #region 扫描操作

    public async Task<ClamAvScanResult> ScanFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var result = new ClamAvScanResult
        {
            FilePath = filePath,
            FileName = Path.GetFileName(filePath),
            ScanTime = DateTime.Now
        };

        try
        {
            if (!File.Exists(filePath))
            {
                result.Status = "ERROR";
                result.VirusName = "文件不存在";
                return result;
            }

            var fileInfo = new FileInfo(filePath);
            result.FileSize = fileInfo.Length;

            // 检查文件大小限制
            if (_config != null && fileInfo.Length > _config.MaxFileSize * 1024L * 1024L)
            {
                result.Status = "ERROR";
                result.VirusName = $"文件超过大小限制 ({_config.MaxFileSize}MB)";
                return result;
            }

            // 使用 INSTREAM 命令发送文件数据
            var response = await ScanFileViaStreamAsync(filePath, cancellationToken);
            ParseScanResponse(response, result);
        }
        catch (OperationCanceledException)
        {
            result.Status = "ERROR";
            result.VirusName = "扫描已取消";
        }
        catch (Exception ex)
        {
            result.Status = "ERROR";
            result.VirusName = ex.Message;
        }

        FileScanCompleted?.Invoke(this, result);
        return result;
    }

    public async Task<List<ClamAvScanResult>> ScanDirectoryAsync(string directoryPath, bool recursive, CancellationToken cancellationToken = default)
    {
        var results = new List<ClamAvScanResult>();

        if (!Directory.Exists(directoryPath))
            return results;

        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.GetFiles(directoryPath, "*.*", searchOption);
        var totalFiles = files.Length;
        var scannedCount = 0;
        var infectedCount = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await ScanFileAsync(file, cancellationToken);
            results.Add(result);

            scannedCount++;
            if (result.IsInfected) infectedCount++;

            var progress = totalFiles > 0 ? (int)((double)scannedCount / totalFiles * 100) : 0;

            ScanProgressChanged?.Invoke(this, new ClamAvProgressEventArgs
            {
                CurrentFile = file,
                ScannedFiles = scannedCount,
                TotalFiles = totalFiles,
                InfectedFiles = infectedCount,
                Progress = progress
            });
        }

        return results;
    }

    public async Task<ClamAvScanResult> ScanStreamAsync(byte[] data, string fileName, CancellationToken cancellationToken = default)
    {
        var result = new ClamAvScanResult
        {
            FilePath = "stream",
            FileName = fileName,
            FileSize = data.Length,
            ScanTime = DateTime.Now
        };

        try
        {
            var response = await SendStreamDataAsync(data, cancellationToken);
            ParseScanResponse(response, result);
        }
        catch (OperationCanceledException)
        {
            result.Status = "ERROR";
            result.VirusName = "扫描已取消";
        }
        catch (Exception ex)
        {
            result.Status = "ERROR";
            result.VirusName = ex.Message;
        }

        FileScanCompleted?.Invoke(this, result);
        return result;
    }

    #endregion

    #region 私有方法 - TCP 通信

    private async Task<string> SendCommandAsync(string command)
    {
        using (var client = new TcpClient())
        {
            var timeout = _config?.TimeoutSeconds ?? 30;
            client.SendTimeout = timeout * 1000;
            client.ReceiveTimeout = timeout * 1000;

            await client.ConnectAsync(_config?.Host ?? "127.0.0.1", _config?.Port ?? 3310);

            using (var stream = client.GetStream())
            {
                // 发送 zCommand（以 null 结尾）
                var commandBytes = Encoding.UTF8.GetBytes($"z{command}\0");
                await stream.WriteAsync(commandBytes, 0, commandBytes.Length);
                await stream.FlushAsync();

                // 读取响应
                var buffer = new byte[4096];
                var responseBuilder = new StringBuilder();

                using (var ms = new MemoryStream())
                {
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        ms.Write(buffer, 0, bytesRead);
                        if (bytesRead < buffer.Length) break;
                    }

                    return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\0');
                }
            }
        }
    }

    private async Task<string> ScanFileViaStreamAsync(string filePath, CancellationToken cancellationToken)
    {
        var fileData = await ReadFileAsync(filePath, cancellationToken);
        return await SendStreamDataAsync(fileData, cancellationToken);
    }

    private async Task<string> SendStreamDataAsync(byte[] data, CancellationToken cancellationToken)
    {
        using (var client = new TcpClient())
        {
            var timeout = _config?.TimeoutSeconds ?? 30;
            client.SendTimeout = timeout * 1000;
            client.ReceiveTimeout = timeout * 1000;

            await client.ConnectAsync(_config?.Host ?? "127.0.0.1", _config?.Port ?? 3310);

            using (var stream = client.GetStream())
            {
                // 发送 zINSTREAM 命令
                var commandBytes = Encoding.UTF8.GetBytes("zINSTREAM\0");
                await stream.WriteAsync(commandBytes, 0, commandBytes.Length, cancellationToken);

                // 分块发送数据
                const int chunkSize = 2048;
                var offset = 0;

                while (offset < data.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var remaining = data.Length - offset;
                    var currentChunkSize = Math.Min(chunkSize, remaining);

                    // 发送块大小（4字节大端序）
                    var sizeBytes = BitConverter.GetBytes(currentChunkSize);
                    if (BitConverter.IsLittleEndian)
                        Array.Reverse(sizeBytes);
                    await stream.WriteAsync(sizeBytes, 0, 4, cancellationToken);

                    // 发送块数据
                    await stream.WriteAsync(data, offset, currentChunkSize, cancellationToken);
                    offset += currentChunkSize;
                }

                // 发送结束标记（大小为0）
                var endBytes = new byte[] { 0, 0, 0, 0 };
                await stream.WriteAsync(endBytes, 0, 4, cancellationToken);
                await stream.FlushAsync(cancellationToken);

                // 读取响应
                var buffer = new byte[4096];
                using (var ms = new MemoryStream())
                {
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                    {
                        ms.Write(buffer, 0, bytesRead);
                        if (bytesRead < buffer.Length) break;
                    }

                    return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\0');
                }
            }
        }
    }

    private async Task<byte[]> ReadFileAsync(string filePath, CancellationToken cancellationToken)
    {
        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true))
        {
            var data = new byte[fs.Length];
            await fs.ReadExactlyAsync(data, 0, data.Length, cancellationToken);
            return data;
        }
    }

    private void ParseScanResponse(string response, ClamAvScanResult result)
    {
        if (string.IsNullOrEmpty(response))
        {
            result.Status = "ERROR";
            result.VirusName = "无响应";
            return;
        }

        response = response.Trim();

        if (response.EndsWith("OK"))
        {
            result.Status = "OK";
            result.VirusName = null;
        }
        else if (response.Contains("FOUND"))
        {
            result.Status = "FOUND";
            // 格式: stream: VirusName FOUND
            var parts = response.Split(':');
            if (parts.Length >= 2)
            {
                var virusPart = parts[1].Trim();
                result.VirusName = virusPart.Replace(" FOUND", "").Trim();
            }
            else
            {
                result.VirusName = response.Replace("FOUND", "").Trim();
            }
        }
        else if (response.Contains("ERROR"))
        {
            result.Status = "ERROR";
            result.VirusName = response;
        }
        else
        {
            result.Status = "ERROR";
            result.VirusName = $"未知响应: {response}";
        }
    }

    private void ParseStatsForDatabases(string stats, List<ClamAvDatabaseInfo> databases)
    {
        // 解析 STATS 输出中的签名数量等信息
        if (string.IsNullOrEmpty(stats)) return;

        var lines = stats.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            if (line.Contains("signatures"))
            {
                // 尝试提取签名数量
                var parts = line.Split(':');
                if (parts.Length >= 2 && int.TryParse(parts[1].Trim().Split(' ')[0], out var count))
                {
                    if (databases.Count > 0)
                        databases[0].SignatureCount = count;
                }
            }
        }
    }

    #endregion

    #region IDisposable

    public void Dispose()
    {
        Disconnect();
    }

    #endregion
}
