using Core.Enums;
using Newtonsoft.Json;

namespace Core.Models;

public enum HostOs { Kylin, Euler, Win }
public enum HostType { Publish, Collect, Platform }
public enum HostTag { Develop, Test, Stability }

public class HostTarget : BindableBase // Prism 基类
{
    private string _groupId = "SCWG_1";
    public string GroupId { get => _groupId; set => SetProperty(ref _groupId, value); }

    private string _deviceName;
    public string DeviceName { get => _deviceName; set => SetProperty(ref _deviceName, value); }

    private string _ip;
    public string Ip { get => _ip; set => SetProperty(ref _ip, value); }

    private HostOs _os = HostOs.Kylin;
    public HostOs Os { get => _os; set => SetProperty(ref _os, value); }

    private HostType _type = HostType.Publish;
    public HostType Type { get => _type; set => SetProperty(ref _type, value); }

    private string _user = "root";
    public string User { get => _user; set => SetProperty(ref _user, value); }


    // ★ 2026-11-18(凭据卫生 P0):默认口令置空.旧版本这里写着真实口令 ⇒ "新增主机"会带出别人的密码,
    //   而且它已经在 git 历史里.现在空 = 未填写;老配置里的旧默认值由 LegacyCredentialDefaults 在加载时清掉.
    private string _password = string.Empty;
    public string Password { get => _password; set => SetProperty(ref _password, value); }

    /// <summary>
    /// ★ 2026-11-17:免密登录用的私钥.
    /// 可写绝对路径,也可只写文件名(如 <c>id_ed25519</c>,会去 <c>%USERPROFILE%\.ssh</c> 找).
    /// 留空时自动按 id_ed25519 / id_ecdsa / id_rsa / id_dsa 发现;再没有才用密码.
    /// </summary>
    private string _privateKeyPath = string.Empty;
    public string PrivateKeyPath
    {
        get => _privateKeyPath;
        set => SetProperty(ref _privateKeyPath, value);
    }

    /// <summary>
    /// 私钥口令(私钥本身带 passphrase 时才填).留空 = 免口令私钥.
    /// <para>注意:与 <see cref="Password"/> 一样是明文存在配置里;能用免口令私钥就别填这个.</para>
    /// </summary>
    private string _privateKeyPassphrase = string.Empty;
    public string PrivateKeyPassphrase
    {
        get => _privateKeyPassphrase;
        set => SetProperty(ref _privateKeyPassphrase, value);
    }

    private int _port = 22;
    public int Port { get => _port; set => SetProperty(ref _port, value); }

    /// <summary>远端快照列表（回滚用；不落盘，仅运行期）。</summary>
    [Newtonsoft.Json.JsonIgnore]
    public System.Collections.ObjectModel.ObservableCollection<RemoteBackupInfo> Backups { get; set; } = new();

    /// <summary>
    /// ★ 2026-11-17:这台机器要不要同时纳入监控(node_exporter / Prometheus).
    /// 勾上后保存主机会派生出一条 <c>HostConfig</c>(见 HostLinkService),指标端口默认 9100.
    /// </summary>
    private bool _monitorEnabled;
    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set => SetProperty(ref _monitorEnabled, value);
    }

    /// <summary>监控指标端口(node_exporter 默认 9100).</summary>
    private int _monitorPort = 9100;
    public int MonitorPort
    {
        get => _monitorPort;
        set => SetProperty(ref _monitorPort, value);
    }

    /// <summary>
    /// 可选的 SSH 主机密钥指纹(`SHA256:...` 或 `MD5:...`).
    /// 留空时首次连接记录,之后严格比对;填写后只认该指纹.
    /// </summary>
    private string _hostKeyFingerprint = string.Empty;
    public string HostKeyFingerprint
    {
        get => _hostKeyFingerprint;
        set => SetProperty(ref _hostKeyFingerprint, value);
    }


    private HostTag _tag = HostTag.Test;
    public HostTag Tag { get => _tag; set => SetProperty(ref _tag, value); }


    private double _progress;
    [JsonIgnore]
    public double Progress { get => _progress; set => SetProperty(ref _progress, value); }

    private string _status = "等待中";
    [JsonIgnore]
    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private bool _isProcessing;
    [JsonIgnore]
    public bool IsProcessing { get => _isProcessing; set => SetProperty(ref _isProcessing, value); }

    private bool _isSelected;
    [JsonIgnore]
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    private string _detailedLog;
    [JsonIgnore]
    public string DetailedLog
    {
        get => _detailedLog;
        set => SetProperty(ref _detailedLog, value);
    }
}


public class PackageModel : BindableBase
{
    public string FileName { get; set; }

    public string FullPath { get; set; }

    /// <summary>相对于配置目录的子目录(根目录为空).用于在列表里区分同名包.</summary>
    public string RelativeDirectory { get; set; } = string.Empty;

    public string DisplayName => string.IsNullOrEmpty(RelativeDirectory)
        ? FileName
        : $"{RelativeDirectory}/{FileName}";

    public string LocationToolTip => FullPath;

    public long Size { get; set; }

    /// <summary>文件修改时间(UTC).版本号相同时用它挑出最新的一份.</summary>
    public DateTime Modified { get; set; }

    public string SizeDisplay
    {
        get
        {
            if (Size < 1024) return $"{Size} B";
            if (Size < 1024L * 1024) return $"{Size / 1024d:F1} KB";
            if (Size < 1024L * 1024 * 1024) return $"{Size / 1024d / 1024:F1} MB";
            return $"{Size / 1024d / 1024 / 1024:F2} GB";
        }
    }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    private bool _isLocal;
    public bool IsLocal { get => _isLocal; set => SetProperty(ref _isLocal, value); }
}

public class DeployConfig : BindableBase
{
    private string _host = "192.168.5.20";
    public string Host { get => _host; set => SetProperty(ref _host, value); }

    private int _port = 22;
    public int Port { get => _port; set => SetProperty(ref _port, value); }


    private string _user = "hyy";
    public string User { get => _user; set => SetProperty(ref _user, value); }


    private string _password = string.Empty;   // ★ 2026-11-18:旧默认值已清(见 LegacyCredentialDefaults)
    public string Password { get => _password; set => SetProperty(ref _password, value); }


    private string _remotePath = "/05产品/自主产品/基础产品/物联网开发平台"; // 仓库文件所在的目录
    public string RemotePath { get => _remotePath; set => SetProperty(ref _remotePath, value); }

    /// <summary>
    /// 仓库 SFTP 服务器的期望主机密钥指纹(可选).
    /// 留空时首次记录,之后严格比对;填写 `SHA256:...` 后只认该指纹.
    /// </summary>
    private string _sshHostKeyFingerprint = string.Empty;
    public string SshHostKeyFingerprint
    {
        get => _sshHostKeyFingerprint;
        set => SetProperty(ref _sshHostKeyFingerprint, value);
    }


    private string _localPath = "C:\\Users\\Administrator\\Desktop\\scwg"; // 仓库文件所在的目录
    public string LocalPath { get => _localPath; set => SetProperty(ref _localPath, value); }


    private string _installPath = "/home/install"; // 安装目录
    public string InstallPath { get => _installPath; set => SetProperty(ref _installPath, value); }


    private DeployMode _executeMode;
    public DeployMode ExecuteMode { get => _executeMode; set => SetProperty(ref _executeMode, value); }

    private UpdateMode _updateMode;
    public UpdateMode UpdateMode { get => _updateMode; set => SetProperty(ref _updateMode, value); }

    // 数据库密码(用于交互输入)
    public string DbPassword { get; set; } = string.Empty;   // ★ 2026-11-18:旧默认值已清

    // 是否备份开关（★ 2026-11-20：现在真的会传给安装脚本的数字选择；以前写死答"不备份"）
    public bool AutoBackup { get; set; } = false;

    public bool OldConfig { get; set; } = false;

    /// <summary>
    /// 安装前快照（2026-11-20）：把当前安装目录打包成 <c>&lt;安装目录&gt;/../ts-backup-时间.tar.gz</c>。
    /// <para>默认关：可能几百 MB~几 GB，且要有磁盘空间。开启后密码/备份仍由安装脚本决定，
    /// 这一层是"工具自身留一份可回滚的旧版本"。失败只告警，不阻断安装。</para>
    /// </summary>
    public bool PreInstallBackup { get; set; } = false;

    /// <summary>
    /// 脚本多久无输出判超时（分钟，1~60，默认 5）。
    /// <para>数据库初始化可能长时间静默，3 分钟会误判"卡死"。</para>
    /// </summary>
    public int ScriptIdleTimeoutMinutes { get; set; } = 5;

    // ── 安装前后检查（2026-11-20）─────────────────────────────

    /// <summary>安装前预检（磁盘/可写/依赖/端口占用）。默认开。</summary>
    public bool PreflightEnabled { get; set; } = true;

    /// <summary>安装后健康检查（目录/服务/端口/HTTP）。默认开。</summary>
    public bool PostcheckEnabled { get; set; } = true;

    /// <summary>预检要求的最小剩余磁盘（GB，0=只按包体估算）。</summary>
    public int MinFreeDiskGb { get; set; } = 5;

    /// <summary>
    /// 要检查的 systemd 服务名（逗号分隔，如 <c>gaussdb,fudao-platform</c>）。
    /// <para>留空 = 不检查服务 —— 工具不猜服务名，猜错的告警比不报更糟。</para>
    /// </summary>
    public string HealthCheckServices { get; set; } = string.Empty;

    /// <summary>要检查的监听端口（逗号分隔，如 <c>8080,5432</c>）。留空 = 不检查。</summary>
    public string HealthCheckPorts { get; set; } = string.Empty;

    /// <summary>装后要访问的健康检查地址（如 <c>http://127.0.0.1:8080/health</c>）。留空 = 不检查。</summary>
    public string HealthCheckUrl { get; set; } = string.Empty;

    /// <summary>
    /// 健康检查最多跑几次（1~20，默认 6）。服务刚起时 <c>activating</c> 是常态，
    /// 立刻判失败会误报；1 = 不重试。
    /// </summary>
    public int HealthRetryCount { get; set; } = 6;

    /// <summary>健康检查重试间隔（秒，5~300，默认 30）。</summary>
    public int HealthRetryIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// 回滚前是否先停掉 <see cref="HealthCheckServices"/> 里的服务（默认 true）。
    /// <para>不停就解压覆盖，正在运行的程序可能一边被覆盖一边写文件。</para>
    /// </summary>
    public bool RollbackStopServices { get; set; } = true;




}


/// <summary>远端安装目录快照（2026-11-20，回滚用）。</summary>
public sealed class RemoteBackupInfo
{
    public string Path { get; set; } = "";
    public string FileName { get; set; } = "";
    public long SizeKb { get; set; }
    public DateTime ModifiedLocal { get; set; }

    public string SizeDisplay => SizeKb >= 1024 * 1024
        ? $"{SizeKb / 1024.0 / 1024:F1} GB"
        : SizeKb >= 1024 ? $"{SizeKb / 1024.0:F0} MB" : $"{SizeKb} KB";

    public string Display => $"{FileName}（{SizeDisplay}，{ModifiedLocal:MM-dd HH:mm}）";
}
