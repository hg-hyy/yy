using Core.Models;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ElectricalModule.Services.Plc;

public enum IoDirection { Input, Output }

/// <summary>符号名来源：Auto=程序按设备自动起的名字（可被外部表覆盖）；User=用户手工改过；External=采用了外部 IO 表的名称。</summary>
public enum IoNameSource { Auto, User, External }

public readonly record struct IoBitAddress(char Area, int Byte, int Bit)
{
    public string Text => $"%{Area}{Byte}.{Bit}";
}

public static class IoAddress
{
    // 接受 %I0.0 / I0.0 / %IX0.0 / E0.0（德文助记符，I）/ A0.0（Q）
    private static readonly Regex BitPattern =
        new(@"^%?\s*([IQEA])X?\s*(\d+)\s*\.\s*([0-7])$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WordPattern =
        new(@"^%?\s*[IQEAM][BWD]\s*\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParseBit(string? text, out IoBitAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var m = BitPattern.Match(text.Trim());
        if (!m.Success) return false;

        var c = char.ToUpperInvariant(m.Groups[1].Value[0]);
        var area = c == 'E' ? 'I' : c == 'A' ? 'Q' : c;
        address = new IoBitAddress(area, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
        return true;
    }

    /// <summary>字/双字等非位地址（%IW64、%QD0…）：本工具只处理位地址，遇到时跳过而不是报错。</summary>
    public static bool IsWordAddress(string? text) => !string.IsNullOrWhiteSpace(text) && WordPattern.IsMatch(text.Trim());

    public static string NormalizeOrKeep(string? text)
        => TryParseBit(text, out var a) ? a.Text : (text ?? "").Trim();

    /// <summary>由通道号推算地址：DI n → %I(n/8).(n%8)。仅对 CPU 本体成立，扩展模块必须由用户对照硬件组态修正。</summary>
    public static string FromChannel(bool isInput, int channelIndex)
        => $"%{(isInput ? "I" : "Q")}{channelIndex / 8}.{channelIndex % 8}";
}

public sealed class IoPoint : BindableBase
{
    private bool _internalSet;

    private bool _enabled = true;
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }

    private bool _confirmed;
    /// <summary>用户已核对该点位（尤其是推算出来的地址）。未确认的点位不允许进入程序生成。</summary>
    public bool Confirmed { get => _confirmed; set => SetProperty(ref _confirmed, value); }

    public IoDirection Direction { get; set; }

    private string _symbol = "";
    public string Symbol
    {
        get => _symbol;
        set
        {
            if (SetProperty(ref _symbol, (value ?? "").Trim()) && !_internalSet)
                NameSource = IoNameSource.User;
        }
    }

    /// <summary>程序内部设置符号名，不会把来源标成 User。</summary>
    public void Assign(string symbol, IoNameSource source)
    {
        _internalSet = true;
        try { Symbol = symbol; }
        finally { _internalSet = false; }
        NameSource = source;
    }

    private IoNameSource _nameSource = IoNameSource.Auto;
    public IoNameSource NameSource { get => _nameSource; set => SetProperty(ref _nameSource, value); }

    private string _address = "";
    public string Address { get => _address; set => SetProperty(ref _address, IoAddress.NormalizeOrKeep(value)); }

    private string _module = "";
    public string Module { get => _module; set => SetProperty(ref _module, value ?? ""); }          // 如 PLC1 / CPU 本体 / EM1

    public string Channel { get; set; } = "";                                                       // 图纸上的端子，如 DI0
    public string Device { get; set; } = "";                                                        // 连接的设备位号，如 SB0
    public string DeviceType { get; set; } = "";

    private string _role = "";
    public string Role { get => _role; set => SetProperty(ref _role, value ?? ""); }                // EStop/Stop/Start/Overload/Feedback/Coil/…

    private string _contact = "";
    public string Contact { get => _contact; set => SetProperty(ref _contact, value ?? ""); }       // NC / NO / 空

    private string _comment = "";
    public string Comment { get => _comment; set => SetProperty(ref _comment, value ?? ""); }

    public string DataType { get; set; } = "Bool";
    public string Note { get; set; } = "";
}

public sealed class IoList
{
    public string ProjectName { get; set; } = "";
    public string ControllerType { get; set; } = "Siemens S7-1200 / S7-1500";
    public string TargetPlatform { get; set; } = "TIA Portal (SCL)";

    /// <summary>控制要求：工艺流程、运行模式、延时参数、报警处理等。程序生成的另一半输入。</summary>
    public string ControlRequirements { get; set; } = "";

    // 只读集合属性默认不会被 System.Text.Json 填充（Replace 模式只认 setter）；
    // 标注 Populate 后反序列化会往已有实例里追加，IO 清单才能往返（保存/加载、离线校验工具）。
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public ObservableCollection<IoPoint> Points { get; } = new();

    /// <summary>
    /// 图纸修改后从清单中消失的点位。保留下来：AI 重新生成图纸后又改回去时可以恢复，不丢用户已确认的信息。
    /// </summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public List<IoPoint> Retired { get; } = new();

    public IEnumerable<IoPoint> Active => Points.Where(p => p.Enabled);
}

public sealed record IoIssue(IssueSeverity Severity, string Code, string Message, string? Address = null, string? Symbol = null)
{
    public string Tag => Severity switch
    {
        IssueSeverity.Error => "错误",
        IssueSeverity.Warning => "警告",
        _ => "提示"
    };
}