using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace TestStudio.ViewModels;

/// <summary>
/// 状态栏主机资源监控（CPU / 内存 / 磁盘 / 网络）。
/// 从 HelloView 迁出：资源占用是全局状态，不应该随 Dashboard 页面重建而启停。
/// 固定 2 秒刷新，避免 WMI 等重查询长期占用 UI/后台线程。
/// </summary>
public class SystemMonitorViewModel : BindableBase
{
    private const int RefreshIntervalMs = 2000;

    private readonly System.Timers.Timer _timer;

    private PerformanceCounter _cpuCounter;
    private PerformanceCounter _netSendCounter;
    private PerformanceCounter _netRecvCounter;

    private double _uploadBytes;
    private double _downloadBytes;

    public SystemMonitorViewModel()
    {
        _timer = new System.Timers.Timer(RefreshIntervalMs) { AutoReset = true };
        _timer.Elapsed += (_, _) => SafeUpdate();
        _timer.Start();

        // 退出时先停表再释放计数器，避免 Dispatcher 关闭后仍往绑定属性上推更新。
        if (Application.Current != null)
            Application.Current.Exit += (_, _) => DisposeCounters();

        Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            await InitCountersAsync();
            SafeUpdate();
        }, DispatcherPriority.Background);
    }

    #region CPU

    private float _cpuUsage;
    public float CpuUsage
    {
        get => _cpuUsage;
        private set
        {
            if (!SetProperty(ref _cpuUsage, value)) return;
            RaisePropertyChanged(nameof(CpuText));
            RaisePropertyChanged(nameof(CpuCompact));
            RaisePropertyChanged(nameof(CpuColor));
            RaisePropertyChanged(nameof(CpuToolTip));
        }
    }

    public string CpuText => $"{CpuUsage:0}%";
    public string CpuCompact => $"CPU {CpuUsage:0}%";
    public string CpuColor => LoadColor(CpuUsage);
    public string CpuToolTip => $"CPU 使用率 {CpuText}";

    #endregion

    #region 内存

    private float _memoryUsage;
    public float MemoryUsage
    {
        get => _memoryUsage;
        private set
        {
            if (!SetProperty(ref _memoryUsage, value)) return;
            RaisePropertyChanged(nameof(MemoryText));
            RaisePropertyChanged(nameof(MemoryCompact));
            RaisePropertyChanged(nameof(MemoryColor));
            RaisePropertyChanged(nameof(MemoryToolTip));
        }
    }

    private string _memoryDetail = "";
    public string MemoryDetail
    {
        get => _memoryDetail;
        private set
        {
            if (SetProperty(ref _memoryDetail, value))
                RaisePropertyChanged(nameof(MemoryToolTip));
        }
    }

    public string MemoryText => $"{MemoryUsage:0}%";
    public string MemoryCompact => $"MEM {MemoryUsage:0}%";
    public string MemoryColor => LoadColor(MemoryUsage);
    public string MemoryToolTip => $"内存使用率 {MemoryText}  {MemoryDetail}";

    #endregion

    #region 磁盘

    private float _diskUsage;
    public float DiskUsage
    {
        get => _diskUsage;
        private set
        {
            if (!SetProperty(ref _diskUsage, value)) return;
            RaisePropertyChanged(nameof(DiskText));
            RaisePropertyChanged(nameof(DiskCompact));
            RaisePropertyChanged(nameof(DiskColor));
            RaisePropertyChanged(nameof(DiskToolTip));
        }
    }

    private string _diskDetail = "";
    public string DiskDetail
    {
        get => _diskDetail;
        private set
        {
            if (SetProperty(ref _diskDetail, value))
                RaisePropertyChanged(nameof(DiskToolTip));
        }
    }

    public string DiskText => $"{DiskUsage:0}%";
    public string DiskCompact => $"DSK {DiskUsage:0}%";
    public string DiskColor => LoadColor(DiskUsage);
    public string DiskToolTip => $"磁盘使用率 {DiskText}  {DiskDetail}";

    #endregion

    #region 网络

    public string NetworkUpload => $"↑ {FormatSpeed(_uploadBytes)}";
    public string NetworkDownload => $"↓ {FormatSpeed(_downloadBytes)}";
    public string NetworkCompact => $"↑{FormatSpeedShort(_uploadBytes)} ↓{FormatSpeedShort(_downloadBytes)}";
    public string NetworkToolTip => $"网络上传 {NetworkUpload}\n网络下载 {NetworkDownload}";

    #endregion

    private void SafeUpdate()
    {        // System.Timers.Timer 的回调抛异常会直接终结进程，所有采集都必须兜住。
        try
        {
            UpdateCpu();
        }
        catch (Exception ex) { Debug.WriteLine($"CPU 采集失败: {ex.Message}"); }

        try
        {
            UpdateMemory();
        }
        catch (Exception ex) { Debug.WriteLine($"内存采集失败: {ex.Message}"); }

        try
        {
            UpdateDisk();
        }
        catch (Exception ex) { Debug.WriteLine($"磁盘采集失败: {ex.Message}"); }

        try
        {
            UpdateNetwork();
        }
        catch (Exception ex) { Debug.WriteLine($"网络采集失败: {ex.Message}"); }
    }

    private Task InitCountersAsync() => Task.Run(() =>
    {
        try
        {
            _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
            InitNetworkCounter();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"性能计数器初始化失败（可能被系统禁用）: {ex.Message}");
        }
    });

    private void InitNetworkCounter()
    {
        var category = new PerformanceCounterCategory("Network Interface");
        var instances = category.GetInstanceNames();
        var instance = instances.FirstOrDefault(i => i.Contains("Ethernet") || i.Contains("Wi-Fi") || i.Contains("以太网"))
                       ?? instances.FirstOrDefault(i => !i.Contains("Loopback") && !i.Contains("Tunnel"));

        if (instance == null) return;

        _netSendCounter = new PerformanceCounter("Network Interface", "Bytes Sent/sec", instance);
        _netRecvCounter = new PerformanceCounter("Network Interface", "Bytes Received/sec", instance);
    }

    private void UpdateCpu()
    {
        if (_cpuCounter != null) CpuUsage = _cpuCounter.NextValue();
    }

    private void UpdateMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status)) return;

        double totalGb = status.ullTotalPhys / 1024d / 1024d / 1024d;
        double usedGb = (status.ullTotalPhys - status.ullAvailPhys) / 1024d / 1024d / 1024d;

        MemoryUsage = status.dwMemoryLoad;
        MemoryDetail = $"{usedGb:0.0} GB / {totalGb:0.0} GB";
    }

    private void UpdateDisk()
    {
        var drives = DriveInfo.GetDrives()
            .Where(d =>
            {
                try { return d.IsReady && d.DriveType == DriveType.Fixed; }
                catch { return false; }
            })
            .ToList();

        long total = drives.Sum(d => d.TotalSize);
        if (total <= 0) return;

        long free = drives.Sum(d => d.TotalFreeSpace);
        DiskUsage = (float)((double)(total - free) / total * 100);
        DiskDetail = $"{(total - free) / 1024d / 1024d / 1024d:0} GB / {total / 1024d / 1024d / 1024d:0} GB";
    }

    private void UpdateNetwork()
    {
        if (_netSendCounter == null || _netRecvCounter == null) return;

        _uploadBytes = _netSendCounter.NextValue();
        _downloadBytes = _netRecvCounter.NextValue();

        RaisePropertyChanged(nameof(NetworkUpload));
        RaisePropertyChanged(nameof(NetworkDownload));
        RaisePropertyChanged(nameof(NetworkCompact));
        RaisePropertyChanged(nameof(NetworkToolTip));
    }

    private static string LoadColor(double percent) => percent switch
    {
        >= 90 => "#F87171",
        >= 70 => "#FBBF24",
        _ => "#6EE7B7"
    };

    private static string FormatSpeed(double bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / 1024 / 1024:0.0} MB/s";
        if (bytes >= 1024) return $"{bytes / 1024:0.0} KB/s";
        return $"{bytes:0} B/s";
    }

    private static string FormatSpeedShort(double bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / 1024 / 1024:0.0}M/s";
        if (bytes >= 1024) return $"{bytes / 1024:0.0}K/s";
        return $"{bytes:0}B/s";
    }

    private void DisposeCounters()
    {
        _timer.Stop();
        _cpuCounter?.Dispose();
        _netSendCounter?.Dispose();
        _netRecvCounter?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
