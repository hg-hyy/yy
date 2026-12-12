using Core.Enums;
using Newtonsoft.Json;
using System.Collections.ObjectModel;

namespace Core.Models;

public class SosConfig : BindableBase
{
    private string _server = "192.168.5.19:7555";

    public string Server
    {
        get => _server;
        set => SetProperty(ref _server, value);
    }
    private string _database = "";

    public string Database
    {
        get => _database;
        set => SetProperty(ref _database, value);
    }
    private string _alias = "";

    public string Alias
    {
        get => _alias;
        set => SetProperty(ref _alias, value);
    }

    private string _name = "";

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }
    private string _password = "";

    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }


    /// <summary>
    /// SOS 官方客户端（sos.exe）的安装目录。只用于「打开官方客户端」菜单项定位可执行文件，
    /// 命令执行走自研线协议客户端，不依赖任何外部可执行文件。
    /// </summary>
    private string _sosHome = "";
    public string SosHome
    {
        get => _sosHome;
        set => SetProperty(ref _sosHome, value);
    }

    private string _sosWorkDir = "D:\\SosWorkDir";
    public string SosWorkDir
    {
        get => _sosWorkDir;
        set => SetProperty(ref _sosWorkDir, value);
    }


    private bool _alwaysShowOpenDialog = true;
    public bool AlwaysShowOpenDialog
    {
        get => _alwaysShowOpenDialog;
        set => SetProperty(ref _alwaysShowOpenDialog, value);
    }

    private bool _alwaysShowGetDialog = true;
    public bool AlwaysShowGetDialog
    {
        get => _alwaysShowGetDialog;
        set => SetProperty(ref _alwaysShowGetDialog, value);
    }


    private bool _noCompress;
    public bool NoCompress
    {
        get => _noCompress;
        set => SetProperty(ref _noCompress, value);
    }

    private int _semaphoreSlim = 6;
    public int SemaphoreSlim
    {
        get => _semaphoreSlim;
        set => SetProperty(ref _semaphoreSlim, value);
    }


    private bool _isPermanent;
    public bool IsPermanent
    {
        get => _isPermanent;
        set => SetProperty(ref _isPermanent, value);
    }

    private bool _usePath;
    public bool UsePath
    {
        get => _usePath;
        set => SetProperty(ref _usePath, value);
    }

    private bool _useAlias;
    public bool UseAlias
    {
        get => _useAlias;
        set => SetProperty(ref _useAlias, value);
    }

    private int _autoSyncIntervalDays = 1;
    public int AutoSyncIntervalDays
    {
        get => _autoSyncIntervalDays;
        set => SetProperty(ref _autoSyncIntervalDays, value);
    }

    public string AutoSyncTime { get; set; } = "08:00"; // 默认早上8点

    // 存储需要同时加载的多个数据库（每行一个）
    public string MultiActiveDatabasesStr { get; set; } = "";

    public List<string> GetMultiActiveDatabases()
    {
        if (string.IsNullOrWhiteSpace(MultiActiveDatabasesStr)) return new List<string>();
        return MultiActiveDatabasesStr.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                      .Select(x => x.Trim())
                                      .ToList();
    }


    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public ObservableCollection<int> IntervalDays { get; set; } = new()
    {
        1,2,3,7,15,30,90,
    };

    // 辅助属性：获取一个用于文件名的安全标识符（用于区分缓存文件）
    public string SafeIdentifier
    {
        get
        {
            // 1. 优先使用别名 Alias
            if (!string.IsNullOrEmpty(Alias)) return Alias;

            // 2. 如果数据库路径为空，返回默认值
            if (string.IsNullOrEmpty(Database)) return "default";

            try
            {
                // 例如 Database = "G:\DataBase\youqikuaisufenxi\srcsafe.ini"

                // 获取目录路径： "G:\DataBase\youqikuaisufenxi"
                string directoryPath = Path.GetDirectoryName(Database);

                // 获取该目录的最后一级名字： "youqikuaisufenxi"
                string folderName = Path.GetFileName(directoryPath);

                // 兜底逻辑：如果获取不到目录名（比如路径格式不对），再回退到文件名
                string id = !string.IsNullOrEmpty(folderName)
                            ? folderName
                            : Path.GetFileNameWithoutExtension(Database);

                if (string.IsNullOrEmpty(id)) return "default";

                // 3. 替换掉文件名中的非法字符
                foreach (char c in Path.GetInvalidFileNameChars())
                {
                    id = id.Replace(c, '_');
                }
                return id;
            }
            catch
            {
                return "default";
            }
        }
    }


    private string _ignorePaths = "$/02工作区\r\n$/03工作区\r\n$/09工作区\r\n";
    public string IgnorePaths
    {
        get => _ignorePaths;
        set => SetProperty(ref _ignorePaths, value);
    }

    // 辅助方法：将字符串转为列表方便程序处理
    public List<string> GetIgnoreList111()
    {
        if (string.IsNullOrWhiteSpace(IgnorePaths)) return new List<string>();
        return IgnorePaths.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(p => p.Trim().TrimEnd('/')) // 标准化路径格式
                          .ToList();
    }

    public List<string> GetIgnoreList()
    {
        if (string.IsNullOrWhiteSpace(IgnorePaths))
            return new List<string>();

        return IgnorePaths
            .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Replace('\\', '/').TrimEnd('/')) // 统一正斜杠，并去掉末尾的 / 和首尾空格
            .Where(line => !string.IsNullOrWhiteSpace(line))             // 过滤空行
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }




    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public ObservableCollection<string> Databases { get; set; } = new()
    {
        "G:\\DataBase\\zhinengjiashi\\srcsafe.ini",
        "G:\\DataBase\\shengchanriyouhua\\srcsafe.ini",
        "G:\\DataBase\\cpyxfs\\srcsafe.ini",
        "G:\\DataBase\\tanshangche\\srcsafe.ini",
        "G:\\DataBase\\neicaoxunjian\\srcsafe.ini",
        "G:\\DataBase\\zhihuihuochang\\srcsafe.ini",
        "G:\\DataBase\\jzyth\\srcsafe.ini",
        "G:\\DataBase\\jichuchanpin\\srcsafe.ini",
        "G:\\DataBase\\youhuamoni\\srcsafe.ini",
        "G:\\DataBase\\chongjianmoni\\srcsafe.ini",
        "G:\\DataBase\\kuaipingyingyong\\srcsafe.ini",
        "G:\\DataBase\\qiyoutiaohe\\srcsafe.ini",
        "G:\\DataBase\\sjgl\\srcsafe.ini",
        "G:\\DataBase\\kuaipinjic\\srcsafe.ini",
        "G:\\DataBase\\youqikuaisufenxi\\srcsafe.ini",
        "G:\\DataBase\\safedevice\\srcsafe.ini",
        "G:\\DataBase\\hwznxw\\srcsafe.ini",
        "G:\\DataBase\\64dtdzd\\srcsafe.ini",
        "G:\\DataBase\\hwtdzd\\srcsafe.ini",
        "G:\\DataBase\\zntx\\srcsafe.ini",
        "G:\\DataBase\\xinguanchanpin\\srcsafe.ini",
        "G:\\DataBase\\hgjg\\srcsafe.ini",
        "G:\\DataBase\\wuliukeshihuaxitong\\srcsafe.ini",
        "G:\\DataBase\\gongsichangpinweihu\\srcsafe.ini",
        "G:\\DataBase\\gongchengzhongxin\\srcsafe.ini",
        "G:\\DataBase\\shichangyuchanpin\\srcsafe.ini",
        "G:\\DataBase\\zljxjltx\\srcsafe.ini",
        "G:\\DataBase\\jishufenweihui\\srcsafe.ini",
        "G:\\DataBase\\kjxm\\srcsafe.ini",
        "G:\\DataBase\\shujuzhongxin\\srcsafe.ini",
        "G:\\DataBase\\chanpinyanfa\\srcsafe.ini"
    };


    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public ObservableCollection<string> Aliass { get; set; } = new()
    {
        "O.智能驾驶",
        "S.生产效益及时改善",
        "P.加油站监管",
        "N.探伤车",
        "M.内操巡检",
        "L.智慧散货",
        "K1.井站一体化",
        "J.基础产品",
        "H1.常减压优化",
        "H2.重整模拟",
        "G1.原油调合",
        "G2.汽油调合",
        "F1.性质检测",
        "F2.分析小屋",
        "F3.检验中心",
        "E1.数采网关",
        "D1.5T智慧运维",
        "D2.64D通道诊断",
        "D3.红外通道诊断",
        "C1.智能防溜",
        "B1.信关数据终端",
        "B2.油气监管",
        "B3.物流可视化系统",
        "2.实验中心",
        "2.研究院",
        "1.市场与产品委员会",
        "1.战略绩效激励体系",
        "1.技术分委会",
        "1.科技项目",
        "1.质量与信息化部",
        "1.产品研发",
    };
}

public class SosDeletedItem : BindableBase
{
    public string Name { get; set; }
    public string DeletedBy { get; set; }
    public string Date { get; set; }
}

public class SosFileItem : BindableBase
{
    private string _fileName = "";
    public string FileName
    {
        get => _fileName;
        set
        {
            if (SetProperty(ref _fileName, value))
            {
                RaisePropertyChanged(nameof(Extension));
                RaisePropertyChanged(nameof(ExtensionIcon));
            }
        }
    }

    private string _version = "";
    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    private string _localVersion = "";
    public string LocalVersion { get => _localVersion; set => SetProperty(ref _localVersion, value); }


    private string _localDate = "";
    public string LocalDate
    {
        get => _localDate;
        set
        {
            // 当 LocalDate 改变时
            if (SetProperty(ref _localDate, value))
            {
                // 自动通知 IsLocalNewer 属性也发生了变化
                RaisePropertyChanged(nameof(IsLocalNewer));
                RaisePropertyChanged(nameof(HasLocalCopy));
            }
        }
    }

    /// <summary>
    /// 工作区里有没有这一份，给「显示差异」决定能不能点。
    /// 列表加载时 LocalDate 会被填成磁盘时间，没下载到本地就是「未下载」；
    /// 搜索结果走数据库、可能没填 LocalDate，这种情况按「不知道」放行 ——
    /// 点下去真没本地文件时，命令里会说清楚要先「获取最新版本」。
    /// </summary>
    public bool HasLocalCopy => LocalDate != "未下载";

    private string _checkInDate = "";
    public string CheckInDate
    {
        get => _checkInDate;
        set
        {
            if (SetProperty(ref _checkInDate, value))
            {
                // 同理，签入日期变了也要重算对比
                RaisePropertyChanged(nameof(IsLocalNewer));
            }
        }
    }

    private string _lockedBy = "";
    public string LockedBy
    {
        get => _lockedBy;
        set => SetProperty(ref _lockedBy, value);
    }

    // 返回原始后缀名用于 Trigger 判定
    public string Extension => System.IO.Path.GetExtension(FileName).ToLower();
    // 返回图标编码
    public string ExtensionIcon => Extension switch
    {
        ".md" => "\uebed",
        ".zip" or ".rar" or ".7z" => "\ueaef",
        ".json" => "\ueb0f",
        ".py" or ".js" => "\ueae9",
        ".pdf" => "\ueaeb",
        ".txt" => "\uea7b",
        ".docx" or ".doc" => "\ueae8",
        ".xlsx" or ".xls" => "\uebb7",
        ".ppt" or ".pptx" => "\ueae8",
        ".jpg" or ".png" => "\ueaea",
        _ => "\uea7b"
    };


    private SosFileStatus _status = SosFileStatus.Normal;
    public SosFileStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private string _parentPath = "";
    // 新增：记录文件所属的项目路径
    public string ParentPath
    {
        get => _parentPath;
        set => SetProperty(ref _parentPath, value);
    }

    // 状态列应该绑定到这个逻辑
    public string StatusText => (string.IsNullOrEmpty(LocalVersion)) ? "" :
                               (LocalVersion == Version ? "最新" : "过期(Old)");

    public bool IsEdited => Status == SosFileStatus.Normal && IsLocalNewer;

    public string LocalSyncTime { get; set; } // 从数据库读取的基准时间

    // 真正的“已编辑”判定：当前磁盘时间 > 数据库记录的同步时间
    public bool IsActuallyEdited =>
        !string.IsNullOrEmpty(LocalDate) &&
        !string.IsNullOrEmpty(LocalSyncTime) &&
        DateTime.TryParse(LocalDate, out var current) &&
        DateTime.TryParse(LocalSyncTime, out var baseTime) &&
        current > baseTime.AddSeconds(1); // 加1秒容差



    // 逻辑属性：本地日期是否晚于服务器签入日期
    public bool IsLocalNewer
    {
        get
        {
            if (DateTime.TryParse(LocalDate, out DateTime local) &&
                DateTime.TryParse(CheckInDate, out DateTime remote))
            {
                return local > remote.AddSeconds(1);
            }
            return false;
        }
    }
}

public class SosProjectNode : BindableBase
{
    private bool _childrenLoaded; // 防止重复加载

    // 1. 图标：如果是根节点自动返回数据库图标，否则返回文件夹
    private string _icon = "\uea83";
    public string Icon
    {
        get => IsDbRoot ? "\ueace" : _icon;
        set => SetProperty(ref _icon, value);
    }

    // 2. 图标颜色：如果是根节点返回 NodeColor，否则返回原本的层级颜色
    public string IconColor =>
        IsCloaked
            ? "#5A6370"                       // 屏蔽后整枝变灰（官方客户端也是这个视觉）
            : IsDbRoot
                ? NodeColor
                : GetFolderColor(Name) ?? (Level switch
                {
                    0 => "#fbd26a",
                    1 => "#01847f",
                    2 => "#d44848",
                    3 => "#002fa7",
                    4 => "#455A64",
                    5 => "#1f3f3e",
                    _ => "#dcdcdc"
                });

    public string TextColor =>
        IsCloaked
            ? "#6B7280"
            : IsDbRoot
                ? NodeColor
                : GetFolderColor(Name) ?? "#D4D4D4";

    // 4. 字体粗细：如果是根节点加粗
    public string FontWeight => IsDbRoot ? "Bold" : "Normal";

    // 5. 当 NodeColor 或 IsDbRoot 赋值时，触发通知刷新
    private string _nodeColor = "#DCDCDC";
    public string NodeColor
    {
        get => _nodeColor;
        set
        {
            if (SetProperty(ref _nodeColor, value))
            {
                RaisePropertyChanged(nameof(IconColor));
                RaisePropertyChanged(nameof(TextColor));
            }
        }
    }

    private bool _isDbRoot;
    public bool IsDbRoot
    {
        get => _isDbRoot;
        set
        {
            if (SetProperty(ref _isDbRoot, value))
            {
                RaisePropertyChanged(nameof(Icon));
                RaisePropertyChanged(nameof(IconColor));
                RaisePropertyChanged(nameof(TextColor));
                RaisePropertyChanged(nameof(FontWeight));
            }
        }
    }


    private int _level;
    public int Level
    {
        get => _level;
        set => SetProperty(ref _level, value);
    }


    private string _name = "";

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                RaisePropertyChanged(nameof(IconColor));
                RaisePropertyChanged(nameof(TextColor));
            }
        }
    }


    private string _fullPath = "";
    public string FullPath
    {
        get => _fullPath;
        set
        {
            if (SetProperty(ref _fullPath, value))
            {
                // 节点一有完整路径就同步本地屏蔽状态：树是重新加载出来的，
                // 而屏蔽状态存在 %APPDATA%，两者必须在节点落地的那一刻对齐。
                IsCloaked = Services.SosCloakStore.IsCloaked(value);
            }
        }
    }

    /// <summary>
    /// 本项目是否被「屏蔽」（SourceOffSite 的 Cloak）。只看本机清单，不来自服务器 ——
    /// 协议里没有 cloak 指令（见 <see cref="Services.SosCloakStore"/> 的说明）。
    /// 命中后递归操作会整体跳过它及其子树。
    /// </summary>
    private bool _isCloaked;
    public bool IsCloaked
    {
        get => _isCloaked;
        set
        {
            if (SetProperty(ref _isCloaked, value))
            {
                RaisePropertyChanged(nameof(IconColor));
                RaisePropertyChanged(nameof(TextColor));
                RaisePropertyChanged(nameof(CloakMenuText));
            }
        }
    }

    /// <summary>右键菜单按当前状态切换文案（官方客户端也是同一个菜单项换标题）</summary>
    public string CloakMenuText => _isCloaked ? "取消屏蔽 (Uncloak)" : "屏蔽项目 (Cloak)";

    // 新增：标识该节点属于哪个数据库/配置
    public string DbIdentifier { get; set; }



    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value) && value && !_childrenLoaded)
            {
                // 只在第一次展开且还没加载过时触发
                OnExpanded?.Invoke(this);
            }
        }
    }

    public ExplorerItemType ItemType { get; set; }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private bool _isMultiSelected;
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set => SetProperty(ref _isMultiSelected, value);
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    // 如果后续增加了 Parent 属性，请务必加上 [JsonIgnore]
    [JsonIgnore]
    public string ParentPath { get; set; }


    // 存储需要同时加载的多个数据库（每行一个）
    public string MultiActiveDatabasesStr { get; set; } = "";

    public List<string> GetMultiActiveDatabases()
    {
        if (string.IsNullOrWhiteSpace(MultiActiveDatabasesStr)) return new List<string>();
        return MultiActiveDatabasesStr.Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                      .Select(x => x.Trim())
                                      .ToList();
    }
    public ObservableCollection<SosProjectNode> Children { get; } = new();


    public Func<SosProjectNode, Task>? OnExpanded { get; set; }


    // 辅助方法：加载完成后移除占位符并标记
    public void MarkChildrenLoaded()
    {
        _childrenLoaded = true; // 设为 true，防止以后再次触发 ExpandNodeAsync
        IsLoading = false;      // 关闭 UI 上的转圈/进度条

        // 彻底清理“加载中...”占位符
        var placeholders = Children.Where(x => x.Name == "加载中...").ToList();
        foreach (var p in placeholders)
        {
            Children.Remove(p);
        }
    }


    private static string? GetFolderColor(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        name = name.Trim();

        if (name.Contains("方案"))
            return "#4FC3F7";

        if (name.Contains("评审"))
            return "#FFB74D";

        if (name.Contains("决策"))
            return "#81C784";

        if (name.Contains("需求"))
            return "#BA68C8";

        if (name.Contains("纪要"))
            return "#4DB6AC";

        return null;
    }

}

public class SosCommandResult
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";
    public string Error { get; init; } = "";
    public string CommandLine { get; init; } = "";
    public DateTime ExecutedAt { get; init; } = DateTime.Now;

    /// <summary>
    /// 协议层解析出来的结构化结果，直接交给 ViewModel 用，不再拼文本再解析。
    /// 形状按命令固定：目录树 List&lt;SosTreeNode&gt;、文件清单 List&lt;SosFileRow&gt;、
    /// 版本历史 List&lt;SosHistoryRow&gt;、项目历史 List&lt;SosProjectHistoryRow&gt;、
    /// 已删列表 List&lt;string&gt;、文件信息 SosFileInfoRow、数据库别名 List&lt;string&gt;。
    /// 写命令与不需要回读数据的命令为 null。
    /// </summary>
    public object? Data { get; init; }

    /// <summary>Output 只是给人看的日志；要拿数据用 Data</summary>
    public T? DataAs<T>() where T : class => Data as T;

    public static SosCommandResult Ok(string output, string commandLine, object? data = null) => new()
    {
        Success = true,
        ExitCode = 0,
        Output = output,
        CommandLine = commandLine,
        Data = data,
        ExecutedAt = DateTime.Now
    };

    public static SosCommandResult Fail(int exitCode, string error, string output, string commandLine) => new()
    {
        Success = false,
        ExitCode = exitCode,
        Error = error,
        Output = output,
        CommandLine = commandLine,
        ExecutedAt = DateTime.Now
    };
}

/// <summary>205 文件信息（版本/日期/锁定人都在响应头里，无体）</summary>
public sealed class SosFileInfoRow
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Date { get; init; } = "";
    public string LockedBy { get; init; } = "";
}

public class SosHistoryItem
{
    public string Version { get; set; }
    public string User { get; set; }
    public string Date { get; set; }
    public string Action { get; set; }
    public string Comment { get; set; }

    // 新增标识
    public bool IsLabel { get; set; }

    // 自动判断图标
    public string VersionIcon => IsLabel ? "\uea66" : ""; // 标签图标 vs 文件图标
    public string VersionColor => IsLabel ? "#fbd26a" : "#4ea6ea"; // 黄色 vs 蓝色
}

// 文件详情信息
public class SosFileInfo : BindableBase
{
    private string _name; public string Name { get => _name; set => SetProperty(ref _name, value); }
    private string _project; public string Project { get => _project; set => SetProperty(ref _project, value); }
    private string _type; public string Type { get => _type; set => SetProperty(ref _type, value); }

    // 远程信息
    private string _version; public string Version { get => _version; set => SetProperty(ref _version, value); }
    private string _date; public string Date { get => _date; set => SetProperty(ref _date, value); }
    private string _size; public string Size { get => _size; set => SetProperty(ref _size, value); }

    // 本地信息 (Local Copy)
    private string _localVersion; public string LocalVersion { get => _localVersion; set => SetProperty(ref _localVersion, value); }
    private string _localDate; public string LocalDate { get => _localDate; set => SetProperty(ref _localDate, value); }
    private string _localSize; public string LocalSize { get => _localSize; set => SetProperty(ref _localSize, value); }

    // 签出状态 (Check Out Status)
    private string _checkedOutBy;
    public string CheckedOutBy
    {
        get => _checkedOutBy;
        set
        {
            if (SetProperty(ref _checkedOutBy, value))
            {
                // 当签出人改变时，通知 IsCheckedOut 属性也发生了改变
                RaisePropertyChanged(nameof(IsCheckedOut));
            }
        }
    }

    // 逻辑判断：是否有签出人
    public bool IsCheckedOut => !string.IsNullOrEmpty(CheckedOutBy);
    private string _comment; public string Comment { get => _comment; set => SetProperty(ref _comment, value); }

    // 链接信息 (Links)
    private string _sharedFrom; public string SharedFrom { get => _sharedFrom; set => SetProperty(ref _sharedFrom, value); }

    // 辅助属性：显示完整路径
    public string FullPath => $"{Project.TrimEnd('/')}/{Name}";

    public ObservableCollection<string> SharedPaths { get; } = new();

}


public class CachedFile
{
    public string FileName { get; set; }
    public string ParentPath { get; set; }
    public string Version { get; set; }
    public string Date { get; set; }
    public string LockedBy { get; set; }
    public SosFileStatus Status { get; set; }
}


// 1. 树结构缓存模型
public class SosTreeCache
{
    public DateTime? LastUpdateTime { get; set; }
    public List<SosProjectNode> TreeRoot { get; set; } = new();
}

public class SosFileIndexCache
{
    public DateTime? LastUpdateTime { get; set; } // 存储同步时间
    public List<CachedFile> AllFiles { get; set; } = new();

    // 新增：缓存树节点结构
    public List<SosProjectNode> TreeRoot { get; set; } = new();
}

public class LocalFolderNode : BindableBase
{
    public string Name { get; set; }
    public string FullPath { get; set; }
    public ObservableCollection<LocalFolderNode> Children { get; } = new();

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (SetProperty(ref _isExpanded, value) && value) OnExpanded?.Invoke(this); }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public Action<LocalFolderNode> OnExpanded { get; set; }

    public void AddPlaceholder() => Children.Add(new LocalFolderNode { Name = "加载中..." });

    public string Icon { get; set; } = "\uea83";     // 存储 Codicon 编码，如 "\uea60"


    public string IconColor => "#fbd26a";


    // 返回原始后缀名用于 Trigger 判定
    public string Extension => Path.GetExtension(Name).ToLower();

    // 返回图标编码
    public string ExtensionIcon => Extension switch
    {
        ".md" => "\uebed",
        ".zip" or ".rar" or ".7z" => "\ueaef",
        ".json" => "\ueb0f",
        ".py" or ".js" => "\ueae9",
        ".pdf" => "\ueaeb",
        ".txt" => "\uea7b",
        ".docx" or ".doc" => "\ueae8",
        ".xlsx" or ".xls" => "\uebb7",
        ".ppt" or ".pptx" => "\ueae8",
        ".jpg" or ".png" => "\ueaea",
        _ => "\uea7b"
    };

}

