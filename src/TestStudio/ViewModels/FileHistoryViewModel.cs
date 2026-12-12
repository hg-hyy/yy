using Core.Enums;
using Core.Helpers;
using Core.Interfaces;
using Core.Services;
using Prism.Commands;
using Prism.Mvvm;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace TestStudio.ViewModels;

/// <summary>
/// 文件历史中心（2026-12-08，G9 的最后一块：UI 入口）。
///
/// <para><b>为什么要有页面</b>：留底机制（<see cref="FileHistory"/>）在每次覆盖写时自动工作，
/// 但此前用户只能通过聊天里的 <c>ListFileHistory</c> / TUI 命令看见它 —— 那些通道都在
/// "Agent 会话"里，会话结束/没有 Agent 时就无从下手。页面把同一份数据直接摆出来，
/// 让"撤销刚才那次改动"变成一次点击，而不是一次对话。</para>
///
/// <para><b>两个入口，一份数据</b>：① 按文件看全部版本（最近被改过的文件 → 点开 → 选版本回退）；
/// ② 按会话看改动集合（选定会话 → 一键退回会话动手之前）。两者都调 <see cref="FileHistory"/>，
/// 与 Agent 工具走的是同一套判据（版本-路径匹配、回退前留底、&gt;20MB 不备份），不另起逻辑。</para>
///
/// <para><b>审批不是可选项</b>：回退是写操作，和 Agent 侧的 <c>RestoreFileVersion</c> 一样要确认。
/// 注入的 <see cref="IDialogServiceEx"/> 提供确认弹窗；测试可换成返回 false 的桩来验证
/// "拒绝 = 一个字节都不写"。默认构造函数拿真实弹窗服务。</para>
/// </summary>
public class FileHistoryViewModel : BindableBase
{
    /// <summary>预览最多读多少字节（content.bak 可能很大，页面不能一次吞下去）。</summary>
    private const int PreviewMaxBytes = 64 * 1024;

    private readonly Func<string, string, bool> _confirm;

    /// <summary>
    /// 测试注入点：返回 true/false 模拟用户点"允许/取消"。生产环境为 null，走真实弹窗。
    /// <para>★ 不做成第二个构造函数：DryIoc 见到两个都会挑"参数最胖"的那个，
    /// 而 <c>Func&lt;string,string,bool&gt;</c> 它自己也能造 ⇒ 静默拿到恒 false 的委托，
    /// 回退永远被拒。属性注入没有这个歧义。</para>
    /// </summary>
    public Func<string, string, bool>? ConfirmOverride { get; set; }

    private bool Confirm(string title, string message)
        => ConfirmOverride?.Invoke(title, message) ?? _confirm(title, message);

    /// <summary>Prism DI 注入真实确认弹窗（容器中注册为单例）。</summary>
    public FileHistoryViewModel(IDialogServiceEx dialogs)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        _confirm = (title, message) => dialogs.ShowConfirmAsync(title, message, MessageBoxType.Warning, true);

        RefreshCommand = new DelegateCommand(Refresh);
        RevealFolderCommand = new DelegateCommand(OnRevealFolder);
        OpenFileCommand = new DelegateCommand<HistoryFileRow>(OnOpenFile);
        RestoreVersionCommand = new DelegateCommand<HistoryVersionRow>(OnRestoreVersion);
        RestoreSessionCommand = new DelegateCommand(OnRestoreSession, () => CanRestoreSession)
            .ObservesProperty(() => SelectedSession);

        Refresh();
    }

    // ── 列表 ──────────────────────────────────────────────────────────────

    /// <summary>会话下拉项。第一项固定为空串＝"全部文件"（按最近改动列出）。</summary>
    public ObservableCollection<string> Sessions { get; } = new();

    public ObservableCollection<HistoryFileRow> Files { get; } = new();

    /// <summary>当前选中文件的全部版本（新的在前）。</summary>
    public ObservableCollection<HistoryVersionRow> Versions { get; } = new();

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand RevealFolderCommand { get; }
    public DelegateCommand<HistoryFileRow> OpenFileCommand { get; }
    public DelegateCommand<HistoryVersionRow> RestoreVersionCommand { get; }
    public DelegateCommand RestoreSessionCommand { get; }

    private string? _selectedSession;
    /// <summary>null / 空串 = 看全部文件；否则只看这个会话改过的文件。</summary>
    public string? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (!SetProperty(ref _selectedSession, value)) return;
            Refresh();
        }
    }

    private HistoryFileRow? _selectedFile;
    public HistoryFileRow? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (!SetProperty(ref _selectedFile, value)) return;
            LoadVersions();
            RaisePropertyChanged(nameof(CanRestoreSession));
        }
    }

    private HistoryVersionRow? _selectedVersion;
    public HistoryVersionRow? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (SetProperty(ref _selectedVersion, value)) LoadPreview();
        }
    }

    private string _status = "";
    /// <summary>一句话状态（空列表原因 / 回退结果 / 失败原因都在这里，不弹 MessageBox）。</summary>
    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    private string _preview = "";
    /// <summary>选中版本的旧内容预览（只读，截断到 <see cref="PreviewMaxBytes"/>）。</summary>
    public string Preview
    {
        get => _preview;
        private set => SetProperty(ref _preview, value);
    }

    private bool _isEmpty = true;
    public bool IsEmpty
    {
        get => _isEmpty;
        private set
        {
            if (!SetProperty(ref _isEmpty, value)) return;
            RaisePropertyChanged(nameof(HasItems));
        }
    }

    public bool HasItems => !_isEmpty;

    /// <summary>选中某个会话后才能批量回退（"全部文件"模式没有"一次性退回"的语义）。</summary>
    public bool CanRestoreSession => !string.IsNullOrWhiteSpace(SelectedSession);

    // ── 刷新 ──────────────────────────────────────────────────────────────

    /// <summary>重建三个列表：会话下拉 → 文件列表 → 当前文件的版本与预览。</summary>
    private void Refresh()
    {
        try
        {
            var sessions = ReadSessions();
            var selected = SelectedSession;

            Sessions.Clear();
            Sessions.Add(""); // "全部文件"
            foreach (var s in sessions) Sessions.Add(s);

            // 之前选的会话已不存在（历史被 Prune 清掉）→ 退回"全部"，别让页面卡在空态
            if (!string.IsNullOrWhiteSpace(selected) && !sessions.Contains(selected, StringComparer.Ordinal))
            {
                selected = null;
                SetProperty(ref _selectedSession, null);
            }

            Files.Clear();
            var rows = string.IsNullOrWhiteSpace(selected)
                ? ReadRecentFiles()
                : ReadSessionFiles(selected);

            foreach (var row in rows) Files.Add(row);

            IsEmpty = Files.Count == 0;
            Status = IsEmpty
                ? (string.IsNullOrWhiteSpace(selected)
                    ? "还没有文件历史。每次覆盖写之前系统会自动留底，改坏了就能从这里退回去。"
                    : $"会话 {selected} 没有可回退的文件改动。")
                : $"共 {Files.Count} 个文件" + (string.IsNullOrWhiteSpace(selected)
                    ? "（最近改动，按时间倒序）。点一个文件看它的全部版本。"
                    : "（回退 = 退到这次会话动手之前）。");

            // 保留选择：刷新后仍指向同一路径（列表对象重建了，只能按值找）
            var priorPath = SelectedFile?.Path;
            SelectedFile = string.IsNullOrWhiteSpace(priorPath)
                ? Files.FirstOrDefault()
                : Files.FirstOrDefault(f => string.Equals(f.Path, priorPath, StringComparison.OrdinalIgnoreCase))
                  ?? Files.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Status = $"读取文件历史失败：{ex.Message}";
            IsEmpty = true;
        }
    }

    /// <summary>扫 meta.json 拿所有会话 id（新的在前），失败的文件跳过。</summary>
    private static IReadOnlyList<string> ReadSessions()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var meta in EnumerateMetas())
        {
            var s = ReadSnapshot(meta);
            if (s is null || string.IsNullOrWhiteSpace(s.SessionId)) continue;
            ids.Add(s.SessionId!);
        }
        return ids.OrderByDescending(x => x, StringComparer.Ordinal).ToList();
    }

    /// <summary>全部文件：每个文件只取最新一条留底（避免几十个版本刷屏）。</summary>
    private static IReadOnlyList<HistoryFileRow> ReadRecentFiles()
    {
        var latest = new Dictionary<string, SnapshotLite>(StringComparer.OrdinalIgnoreCase);
        var versions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var meta in EnumerateMetas())
        {
            var s = ReadSnapshot(meta);
            if (s is null || string.IsNullOrWhiteSpace(s.Path)) continue;

            versions.TryGetValue(s.Path, out var n);
            versions[s.Path] = n + 1;

            if (!latest.TryGetValue(s.Path, out var old) ||
                string.CompareOrdinal(s.Id, old.Id) > 0)
                latest[s.Path] = s;
        }

        return latest.Values
            .OrderByDescending(s => s.Id, StringComparer.Ordinal)
            .Select(s => new HistoryFileRow
            {
                Path = s.Path,
                Display = DisplayPath(s.Path),
                TimeText = s.At.ToString("MM-dd HH:mm:ss"),
                SnapshotId = s.Id,
                VersionsCount = versions.TryGetValue(s.Path, out var n) ? n : 1,
                SessionId = s.SessionId ?? "",
                Created = !s.Existed,
            })
            .ToList();
    }

    /// <summary>按会话看：每个文件只保留最早快照（＝会话动手之前的状态）。</summary>
    private static IReadOnlyList<HistoryFileRow> ReadSessionFiles(string sessionId)
        => FileHistory.ListSession(sessionId)
            .Select(c => new HistoryFileRow
            {
                Path = c.Path,
                Display = DisplayPath(c.Path),
                TimeText = c.FirstAt.ToString("MM-dd HH:mm:ss"),
                SnapshotId = c.FirstSnapshotId,
                VersionsCount = c.Versions,
                SessionId = sessionId,
                Created = c.Created,
            })
            .ToList();

    private void LoadVersions()
    {
        Versions.Clear();
        SelectedVersion = null;
        Preview = "";

        if (SelectedFile is null) return;

        foreach (var v in FileHistory.List(SelectedFile.Path))
        {
            Versions.Add(new HistoryVersionRow
            {
                Id = v.Id,
                TimeText = v.At.ToString("MM-dd HH:mm:ss"),
                SizeText = v.Existed ? $"{v.Size} 字节" : "新建前（回退=删除）",
                Note = v.Note ?? "",
                Created = !v.Existed,
            });
        }

        SelectedVersion = Versions.FirstOrDefault();
    }

    private void LoadPreview()
    {
        var version = SelectedVersion;
        var path = SelectedFile?.Path;
        if (version is null || string.IsNullOrWhiteSpace(path))
        {
            Preview = "";
            return;
        }

        if (version.Created)
        {
            Preview = "（这条留底记录的是「文件当时不存在」——回退会删除该文件，没有内容可预览。）";
            return;
        }

        try
        {
            // ★ 版本与路径必须匹配（与 FileHistory.Restore 同一判据）
            var dir = Path.Combine(FileHistory.Root, version.Id);
            var backup = Path.Combine(dir, "content.bak");
            if (!File.Exists(backup))
            {
                Preview = "（版本内容缺失 content.bak，无法预览。）";
                return;
            }

            using var stream = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[Math.Min(PreviewMaxBytes, stream.Length)];
            var read = stream.Read(buffer, 0, buffer.Length);
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            Preview = stream.Length > buffer.Length
                ? text + $"\n\n…（已截断，完整文件 {stream.Length} 字节）"
                : text;
        }
        catch (Exception ex)
        {
            Preview = $"（预览失败：{ex.Message}）";
        }
    }

    // ── 命令 ──────────────────────────────────────────────────────────────

    private void OnOpenFile(HistoryFileRow? row)
    {
        if (row is null) return;
        SelectedFile = Files.FirstOrDefault(f => ReferenceEquals(f, row)) ?? row;
    }

    private void OnRestoreVersion(HistoryVersionRow? row)
    {
        if (row is null || SelectedFile is null) return;

        var file = SelectedFile;
        var title = "确认回退文件";
        var message = row.Created
            ? $"回退「{file.Display}」到 {row.TimeText} 之前的状态。\n" +
              "这条留底记录的是「文件当时不存在」——回退会删除该文件。\n\n" +
              "当前内容会先留一份底，回退本身可以再撤销。确定继续？"
            : $"回退「{file.Display}」到 {row.TimeText} 的版本。\n\n" +
              "当前内容会先留一份底，回退本身可以再撤销。确定继续？";

        // ★ 先确认再写。用户点"取消"＝一个字节都不动。
        if (!Confirm(title, message))
        {
            Status = "已取消回退，文件没有改动。";
            return;
        }

        var ok = FileHistory.Restore(file.Path, row.Id, force: false, out var result, out var conflict);

        // ★ 2026-12-09（G9）：冲突要第二次确认。第一次点的是"退回我这个版本"，
        //   不是"把别的会话的改动一起抹掉" —— 两件事必须分开问。
        if (!ok && conflict is not null)
        {
            var detail = $"{conflict.Detail}。\n\n" +
                         "继续会覆盖那次改动（覆盖前会留底，可从文件历史找回）。确定覆盖？";
            if (!Confirm("检测到跨会话冲突", detail))
            {
                Status = "已取消：保留了别的会话的改动，文件没有动。";
                return;
            }

            ok = FileHistory.Restore(file.Path, row.Id, force: true, out result, out _);
        }

        var outcome = (ok ? "✓ " : "✗ ") + result;
        Refresh();
        // ★ Refresh 会重写 Status（它负责空态提示），所以结果必须在刷新之后落，否则用户看不到回退结果
        Status = outcome;
    }

    private void OnRestoreSession()
    {
        var sid = SelectedSession;
        if (string.IsNullOrWhiteSpace(sid)) return;

        var files = FileHistory.ListSession(sid);
        if (files.Count == 0)
        {
            Status = "这个会话没有可回退的文件改动。";
            return;
        }

        var title = "确认批量回退会话改动";
        var message = $"把会话「{sid}」改过的 {files.Count} 个文件一次性退回它动手之前。\n\n" +
                      "★ 之后被**别的会话**改过的文件会先被跳过并列出来，不静默覆盖。\n" +
                      "每个回退都会先留底，整批也能再撤销。确定继续？";

        if (!Confirm(title, message))
        {
            Status = "已取消批量回退，文件没有改动。";
            return;
        }

        var result = FileHistory.RestoreSession(sid);
        var restored = result.Restored;
        var errors = result.Errors;
        var skipped = result.Conflicts.Count;
        var covered = false;

        // ★ 2026-12-09（G9）：有冲突就再问一次，绝不把"跳过"说成"已全部退回"
        if (result.Conflicts.Count > 0)
        {
            var detail = new StringBuilder(
                $"其中 {result.Conflicts.Count} 个文件在你要退到的版本之后被别的会话改过，已跳过：\n");
            foreach (var conflict in result.Conflicts.Take(10))
                detail.AppendLine($"  · {Path.GetFileName(conflict.Path)} — {conflict.Conflict.Detail}");
            if (result.Conflicts.Count > 10) detail.AppendLine($"  … 还有 {result.Conflicts.Count - 10} 个");
            detail.AppendLine();
            detail.Append("要连这些改动一起覆盖吗？（覆盖前会留底）");

            if (Confirm("检测到跨会话冲突", detail.ToString()))
            {
                var forced = FileHistory.RestoreSession(sid, force: true);
                restored = forced.Restored;
                errors = forced.Errors;
                covered = true;
            }
        }

        var sb = new StringBuilder(restored == 0
            ? "✗ 没有文件被回退。"
            : $"✓ 已回退 {restored} 个文件。");
        foreach (var error in errors) sb.AppendLine("  ✗ " + error);
        if (skipped > 0 && !covered)
            sb.AppendLine($"  ⚠ 跳过了 {skipped} 个被别的会话改过的文件（未覆盖）。");
        var outcome = sb.ToString();
        Refresh();
        // ★ 同上：回退结果必须在 Refresh 之后落，别被列表概览盖掉
        Status = outcome;
    }

    private static void OnRevealFolder()
    {
        try
        {
            Directory.CreateDirectory(FileHistory.Root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{FileHistory.Root}\"")
            {
                UseShellExecute = true,
            });
        }
        catch { /* 打不开资源管理器不影响页面 */ }
    }

    // ── 读盘小工具 ────────────────────────────────────────────────────────

    /// <summary>枚举历史目录下的 meta.json（一个坏文件只跳过自己）。</summary>
    private static IEnumerable<string> EnumerateMetas()
    {
        string[] dirs;
        try
        {
            if (!Directory.Exists(FileHistory.Root)) yield break;
            dirs = Directory.GetDirectories(FileHistory.Root);
        }
        catch { yield break; }

        foreach (var dir in dirs)
        {
            var meta = Path.Combine(dir, "meta.json");
            if (File.Exists(meta)) yield return meta;
        }
    }

    private sealed class SnapshotLite
    {
        // ★ meta.json 里的字段叫 "session" 而不是 "SessionId" —— 只靠 PropertyNameCaseInsensitive
        //   匹配不上，会话下拉会是空的，批量回退也无从下手。必须照 FileHistory.Snapshot 钉名字。
        [System.Text.Json.Serialization.JsonPropertyName("path")]
        public string Path { get; set; } = "";

        [System.Text.Json.Serialization.JsonPropertyName("session")]
        public string? SessionId { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("at")]
        public DateTimeOffset At { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("existed")]
        public bool Existed { get; set; }

        /// <summary>meta.json 里没有 id（取目录名），这是读出来后补的。</summary>
        public string Id { get; set; } = "";
    }

    private static SnapshotLite? ReadSnapshot(string meta)
    {
        try
        {
            var s = System.Text.Json.JsonSerializer.Deserialize<SnapshotLite>(File.ReadAllText(meta), JsonOptions);
            if (s is null) return null;
            s.Id = Path.GetFileName(Path.GetDirectoryName(meta)!) ?? s.Id;
            return s;
        }
        catch { return null; }
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static string DisplayPath(string absolute)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(DataRoot.Resolve()), absolute);
            return rel.StartsWith("..", StringComparison.Ordinal) ? absolute : rel.Replace('\\', '/');
        }
        catch { return absolute; }
    }
}

/// <summary>文件历史列表的一行（"全部文件"与"按会话"两种模式共用同一形状）。</summary>
public sealed class HistoryFileRow
{
    public string Path { get; init; } = "";
    public string Display { get; init; } = "";
    public string TimeText { get; init; } = "";
    public string SnapshotId { get; init; } = "";
    public int VersionsCount { get; init; }
    public string SessionId { get; init; } = "";
    /// <summary>留底时文件不存在 ⇒ 回退=删除（行内要有醒目提示）。</summary>
    public bool Created { get; init; }
    public string Badge => Created ? "新建·回退=删除" : $"{VersionsCount} 个版本";
}

/// <summary>某个文件的历史版本一行。</summary>
public sealed class HistoryVersionRow
{
    public string Id { get; init; } = "";
    public string TimeText { get; init; } = "";
    public string SizeText { get; init; } = "";
    public string Note { get; init; } = "";
    public bool Created { get; init; }
}
