using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ElectricalModule.Services.Plc;

// 持久化用的 DTO：全部用字符串/布尔，枚举也存成字符串，读取时容错，不会因为某个字段异常整个文件读不出来。
public sealed class IoPointDto
{
    public bool Enabled { get; set; } = true;
    public bool Confirmed { get; set; }
    public string Direction { get; set; } = "Input";
    public string Symbol { get; set; } = "";
    public string NameSource { get; set; } = "Auto";
    public string Address { get; set; } = "";
    public string Module { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Device { get; set; } = "";
    public string DeviceType { get; set; } = "";
    public string Role { get; set; } = "";
    public string Contact { get; set; } = "";
    public string Comment { get; set; } = "";
    public string DataType { get; set; } = "Bool";
    public string Note { get; set; } = "";
}

public sealed class IoListDto
{
    public int Version { get; set; } = IoListStore.CurrentVersion;
    public string SavedAt { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string ControllerType { get; set; } = "";
    public string TargetPlatform { get; set; } = "";
    public string ControlRequirements { get; set; } = "";
    public List<IoPointDto> Points { get; set; } = new();
    public List<IoPointDto> Retired { get; set; } = new();
}

/// <summary>
/// 确认后的 IO 清单存成 JSON：
/// 图纸有文件路径时放在图纸旁边（xxx.iolist.json，可以一起进版本库）；
/// 图纸还没保存（例如 AI 刚生成）时放在 %LOCALAPPDATA%\ElectricalModule\IoLists。
/// </summary>
public static class IoListStore
{
    public const int CurrentVersion = 1;
    private const int MaxRetired = 200;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,      // 中文不转义，文件可读、可 diff
        PropertyNameCaseInsensitive = true
    };

    public static string PathFor(string? diagramFilePath, string fallbackKey)
    {
        if (!string.IsNullOrWhiteSpace(diagramFilePath))
            return Path.ChangeExtension(diagramFilePath, null) + ".iolist.json";

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ElectricalModule", "IoLists");
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((fallbackKey ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return Path.Combine(dir, (safe.Length > 0 ? safe : "default") + ".iolist.json");
    }

    /// <summary>读取失败不抛异常：返回 null 并给出原因。JSON 损坏时先备份原文件，避免之后被覆盖丢失。</summary>
    public static IoList? TryLoad(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path)) return null;

        try
        {
            var dto = JsonSerializer.Deserialize<IoListDto>(File.ReadAllText(path, Encoding.UTF8), Options);
            if (dto == null) { error = "IO 清单文件内容为空，已忽略"; return null; }
            if (dto.Version > CurrentVersion)
            {
                error = $"IO 清单文件版本 {dto.Version} 高于当前程序支持的版本 {CurrentVersion}，已忽略（未改动原文件）";
                return null;
            }
            return FromDto(dto);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = $"读取 IO 清单失败：{ex.Message}";
            if (ex is JsonException) TryBackupCorrupt(path);
            return null;
        }
    }

    /// <summary>先写临时文件再替换，并保留上一版 .bak：写到一半断电或崩溃不会毁掉原文件。</summary>
    public static void Save(string path, IoList list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var json = JsonSerializer.Serialize(ToDto(list), Options);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));

        if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
        File.Move(tmp, path, overwrite: true);
    }

    // ───── 映射 ─────

    private static IoListDto ToDto(IoList list) => new()
    {
        SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        ProjectName = list.ProjectName,
        ControllerType = list.ControllerType,
        TargetPlatform = list.TargetPlatform,
        ControlRequirements = list.ControlRequirements,
        Points = list.Points.Select(ToDto).ToList(),
        Retired = list.Retired.Skip(Math.Max(0, list.Retired.Count - MaxRetired)).Select(ToDto).ToList()
    };

    private static IoPointDto ToDto(IoPoint p) => new()
    {
        Enabled = p.Enabled,
        Confirmed = p.Confirmed,
        Direction = p.Direction.ToString(),
        Symbol = p.Symbol,
        NameSource = p.NameSource.ToString(),
        Address = p.Address,
        Module = p.Module,
        Channel = p.Channel,
        Device = p.Device,
        DeviceType = p.DeviceType,
        Role = p.Role,
        Contact = p.Contact,
        Comment = p.Comment,
        DataType = p.DataType,
        Note = p.Note
    };

    private static IoList FromDto(IoListDto dto)
    {
        var list = new IoList
        {
            ProjectName = dto.ProjectName ?? "",
            ControllerType = string.IsNullOrWhiteSpace(dto.ControllerType) ? "Siemens S7-1200 / S7-1500" : dto.ControllerType,
            TargetPlatform = string.IsNullOrWhiteSpace(dto.TargetPlatform) ? "TIA Portal (SCL)" : dto.TargetPlatform,
            ControlRequirements = dto.ControlRequirements ?? ""
        };
        foreach (var p in dto.Points ?? new List<IoPointDto>()) list.Points.Add(FromDto(p));
        foreach (var p in dto.Retired ?? new List<IoPointDto>()) list.Retired.Add(FromDto(p));
        return list;
    }

    private static IoPoint FromDto(IoPointDto d)
    {
        Enum.TryParse<IoDirection>(d.Direction, true, out var dir);
        Enum.TryParse<IoNameSource>(d.NameSource, true, out var src);

        var p = new IoPoint
        {
            Enabled = d.Enabled,
            Confirmed = d.Confirmed,
            Direction = dir,
            Address = d.Address ?? "",
            Module = d.Module ?? "",
            Channel = d.Channel ?? "",
            Device = d.Device ?? "",
            DeviceType = d.DeviceType ?? "",
            Role = d.Role ?? "",
            Contact = d.Contact ?? "",
            Comment = d.Comment ?? "",
            DataType = string.IsNullOrWhiteSpace(d.DataType) ? "Bool" : d.DataType,
            Note = d.Note ?? ""
        };
        p.Assign(d.Symbol ?? "", src);
        return p;
    }

    private static void TryBackupCorrupt(string path)
    {
        try { File.Copy(path, $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}", overwrite: false); }
        catch (IOException) { /* 备份失败不影响主流程 */ }
    }
}
