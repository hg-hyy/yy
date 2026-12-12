
namespace Core.Models;

/// <summary>
/// ClamAV 单个文件扫描结果
/// </summary>
public class ClamAvScanResult : BindableBase
{
    private string _filePath;
    private string _fileName;
    private string _status;
    private string _virusName;
    private DateTime _scanTime;
    private long _fileSize;

    public string FilePath
    {
        get => _filePath;
        set => SetProperty(ref _filePath, value);
    }

    public string FileName
    {
        get => _fileName;
        set => SetProperty(ref _fileName, value);
    }

    /// <summary>
    /// OK / FOUND / ERROR
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public string VirusName
    {
        get => _virusName;
        set => SetProperty(ref _virusName, value);
    }

    public DateTime ScanTime
    {
        get => _scanTime;
        set => SetProperty(ref _scanTime, value);
    }

    public long FileSize
    {
        get => _fileSize;
        set => SetProperty(ref _fileSize, value);
    }

    public bool IsInfected => Status == "FOUND";
    public bool IsError => Status == "ERROR";
    public bool IsClean => Status == "OK";
}

/// <summary>
/// ClamAV 扫描任务
/// </summary>
public class ClamAvScanJob : BindableBase
{
    private string _id;
    private string _name;
    private string _targetPath;
    private string _status;
    private int _progress;
    private DateTime _startTime;
    private DateTime? _endTime;
    private int _totalFiles;
    private int _scannedFiles;
    private int _infectedFiles;
    private int _errorFiles;
    private string _scanMode;

    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string TargetPath
    {
        get => _targetPath;
        set => SetProperty(ref _targetPath, value);
    }

    /// <summary>
    /// 就绪 / 进行中 / 已完成 / 已取消 / 错误
    /// </summary>
    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public int Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    public DateTime StartTime
    {
        get => _startTime;
        set => SetProperty(ref _startTime, value);
    }

    public DateTime? EndTime
    {
        get => _endTime;
        set => SetProperty(ref _endTime, value);
    }

    public int TotalFiles
    {
        get => _totalFiles;
        set => SetProperty(ref _totalFiles, value);
    }

    public int ScannedFiles
    {
        get => _scannedFiles;
        set => SetProperty(ref _scannedFiles, value);
    }

    public int InfectedFiles
    {
        get => _infectedFiles;
        set => SetProperty(ref _infectedFiles, value);
    }

    public int ErrorFiles
    {
        get => _errorFiles;
        set => SetProperty(ref _errorFiles, value);
    }

    /// <summary>
    /// 快速扫描 / 完整扫描 / 自定义
    /// </summary>
    public string ScanMode
    {
        get => _scanMode;
        set => SetProperty(ref _scanMode, value);
    }

    public string Duration
    {
        get
        {
            if (EndTime.HasValue)
                return (EndTime.Value - StartTime).ToString(@"hh\:mm\:ss");
            if (Status == "进行中")
                return (DateTime.Now - StartTime).ToString(@"hh\:mm\:ss");
            return "--:--:--";
        }
    }
}

/// <summary>
/// ClamAV 数据库信息
/// </summary>
public class ClamAvDatabaseInfo : BindableBase
{
    private string _databaseName;
    private string _version;
    private DateTime _lastUpdate;
    private int _signatureCount;

    public string DatabaseName
    {
        get => _databaseName;
        set => SetProperty(ref _databaseName, value);
    }

    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    public DateTime LastUpdate
    {
        get => _lastUpdate;
        set => SetProperty(ref _lastUpdate, value);
    }

    public int SignatureCount
    {
        get => _signatureCount;
        set => SetProperty(ref _signatureCount, value);
    }
}

/// <summary>
/// ClamAV 连接配置
/// </summary>
public class ClamAvConnectionConfig : BindableBase
{
    private string _host = "127.0.0.1";
    private int _port = 3310;
    private int _timeoutSeconds = 30;
    private int _maxFileSize = 25; // MB
    private bool _scanArchives = true;
    private int _maxScanSize = 100; // MB
    private int _maxRecursion = 16;

    public string Host
    {
        get => _host;
        set => SetProperty(ref _host, value);
    }

    public int Port
    {
        get => _port;
        set => SetProperty(ref _port, value);
    }

    public int TimeoutSeconds
    {
        get => _timeoutSeconds;
        set => SetProperty(ref _timeoutSeconds, value);
    }

    public int MaxFileSize
    {
        get => _maxFileSize;
        set => SetProperty(ref _maxFileSize, value);
    }

    public bool ScanArchives
    {
        get => _scanArchives;
        set => SetProperty(ref _scanArchives, value);
    }

    public int MaxScanSize
    {
        get => _maxScanSize;
        set => SetProperty(ref _maxScanSize, value);
    }

    public int MaxRecursion
    {
        get => _maxRecursion;
        set => SetProperty(ref _maxRecursion, value);
    }
}



/// <summary>
/// ClamAV 扫描进度事件参数
/// </summary>
public class ClamAvProgressEventArgs : EventArgs
{
    public string CurrentFile { get; set; }
    public int ScannedFiles { get; set; }
    public int TotalFiles { get; set; }
    public int InfectedFiles { get; set; }
    public int Progress { get; set; }
}
