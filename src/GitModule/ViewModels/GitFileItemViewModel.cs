using GitModule.Models;
using Prism.Commands;
using Prism.Mvvm;
using System.Windows.Input;
using System.Windows.Media;
namespace GitModule.ViewModels;

/// <summary>
/// 文件列表中的一行。同一个文件如果既有暂存修改又有未暂存修改，会在两个列表中各有一个条目，
/// 每个条目只展示它所在区域对应的状态。
/// </summary>
public sealed class GitFileItemViewModel : BindableBase
{
    private readonly AsyncDelegateCommand _stage;
    private readonly AsyncDelegateCommand _unstage;
    private readonly AsyncDelegateCommand _discard;
    private readonly DelegateCommand _openDiff;
    private readonly GitViewModel _owner;

    public GitFileItemViewModel(GitFileChange change, GitFileSide side, GitViewModel owner)
    {
        _owner = owner;
        Path = change.Path;
        Side = side;
        Kind = side switch
        {
            GitFileSide.Staged => change.StagedKind,
            GitFileSide.Unstaged => change.UnstagedKind,
            _ => GitChangeKind.None
        };
        OldPath = side switch
        {
            GitFileSide.Staged => change.StagedOldPath,
            GitFileSide.Unstaged => change.UnstagedOldPath,
            _ => null
        };

        FileName = change.FileName;
        DirectoryPath = change.DirectoryPath;

        (StatusLetter, StatusDescription, StatusColor) = Describe(side, Kind);

        _stage = new AsyncDelegateCommand(() => owner.StageAsync(this), () => owner.CanOperate);
        _unstage = new AsyncDelegateCommand(() => owner.UnstageAsync(this), () => owner.CanOperate);
        _discard = new AsyncDelegateCommand(() => owner.DiscardAsync(this), () => owner.CanOperate);
        _openDiff = new DelegateCommand(() => owner.OpenDiff(this));
    }

    public string Path { get; }
    public string? OldPath { get; }
    public string FileName { get; }
    public string DirectoryPath { get; }
    public GitFileSide Side { get; }
    public GitChangeKind Kind { get; }

    public string StatusLetter { get; }
    public string StatusDescription { get; }
    public string StatusColor { get; }

    /// <summary>
    /// 悬浮提示：完整绝对路径（重命名给出 旧 → 新）+ 状态说明。
    /// 行内名称窄时会被省略号截断，提示给全文。惰性计算，切仓库后自动跟随新根路径。
    /// </summary>
    public string ToolTip
    {
        get
        {
            var root = _owner.RepositoryPath;
            // 类内有同名 Path 属性，必须全限定（成员查找优先于类型名）
            string Abs(string p) => string.IsNullOrEmpty(root)
                ? p
                : System.IO.Path.Combine(root, p.Replace('/', System.IO.Path.DirectorySeparatorChar));
            var head = OldPath is null ? Abs(Path) : $"{Abs(OldPath)} → {Abs(Path)}";
            return $"{head}\n{StatusDescription}";
        }
    }

    public bool IsDeleted => Kind == GitChangeKind.Deleted;

    /// <summary>冲突文件的"暂存"含义是"标记为已解决"。</summary>
    public bool CanStage => Side != GitFileSide.Staged;
    public bool CanUnstage => Side == GitFileSide.Staged;
    public bool CanDiscard => Side == GitFileSide.Unstaged;

    public ICommand StageCommand => _stage;
    public ICommand UnstageCommand => _unstage;
    public ICommand DiscardCommand => _discard;
    public ICommand OpenDiffCommand => _openDiff;

    internal void RaiseCanExecuteChanged()
    {
        _stage.RaiseCanExecuteChanged();
        _unstage.RaiseCanExecuteChanged();
        _discard.RaiseCanExecuteChanged();
    }

    private static (string Letter, string Description, string Color) Describe(GitFileSide side, GitChangeKind kind)
    {
        if (side == GitFileSide.Conflict)
            return ("!", "存在冲突（暂存即标记为已解决）", "#E51400");

        return kind switch
        {
            GitChangeKind.Added => ("A", "已添加", "#73C991"),
            GitChangeKind.Modified => ("M", "已修改", "#E2C08D"),
            GitChangeKind.Deleted => ("D", "已删除", "#C74E39"),
            GitChangeKind.Renamed => ("R", "已重命名", "#73C991"),
            GitChangeKind.TypeChanged => ("T", "类型已变化", "#E2C08D"),
            GitChangeKind.Untracked => ("U", "未跟踪", "#73C991"),
            GitChangeKind.Unreadable => ("?", "无法读取", "#E51400"),
            _ => ("", "", "#CCCCCC")
        };
    }


    // 缓存常用画刷，避免频繁创建引发 GC
    private static readonly SolidColorBrush BrushMd = Freeze(new SolidColorBrush(Color.FromRgb(0x4E, 0xA1, 0xFF)));    // 蓝
    private static readonly SolidColorBrush BrushJs = Freeze(new SolidColorBrush(Color.FromRgb(0xF7, 0xDF, 0x1E)));    // 黄
    private static readonly SolidColorBrush BrushPy = Freeze(new SolidColorBrush(Color.FromRgb(0x35, 0x72, 0xA5)));    // 蓝绿
    private static readonly SolidColorBrush BrushTxt = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x8B, 0x8B)));   // 灰
    private static readonly SolidColorBrush BrushExcel = Freeze(new SolidColorBrush(Color.FromRgb(0x21, 0x73, 0x46))); // 翠绿
    private static readonly SolidColorBrush BrushWord = Freeze(new SolidColorBrush(Color.FromRgb(0x2B, 0x57, 0x9A)));  // 商务蓝
    private static readonly SolidColorBrush BrushPdf = Freeze(new SolidColorBrush(Color.FromRgb(0xE0, 0x3E, 0x3E)));   // 艳红
    private static readonly SolidColorBrush BrushCs = Freeze(new SolidColorBrush(Color.FromRgb(0x17, 0x86, 0x00)));    // C# 绿
    private static readonly SolidColorBrush BrushJson = Freeze(new SolidColorBrush(Color.FromRgb(0xCB, 0xCB, 0x41)));  // 浅黄
    private static readonly SolidColorBrush BrushDefault = Freeze(new SolidColorBrush(Color.FromRgb(0x9D, 0x9D, 0x9D)));// 默认灰

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    /// <summary>
    /// 文件类型对应的 Codicon 图标编码
    /// </summary>
    public string FileIconGlyph => GetFileIconInfo().Glyph;

    /// <summary>
    /// 文件类型对应的专属颜色
    /// </summary>
    public Brush FileIconColor => GetFileIconInfo().ColorBrush;

    private (string Glyph, Brush ColorBrush) GetFileIconInfo()
    {
        var ext = System.IO.Path.GetExtension(FileName)?.ToLowerInvariant() ?? string.Empty;

        return ext switch
        {
            // 1. Markdown
            ".md" or ".markdown" => ("\uEB1D", BrushMd), // codicon: markdown

            // 2. JavaScript / TypeScript
            ".js" or ".jsx" or ".mjs" or ".cjs" => ("\uEAE9", BrushJs), // codicon: file-code
            ".ts" or ".tsx" => ("\uEAE9", BrushMd),

            // 3. Python
            ".py" or ".pyw" or ".ipynb" => ("\uEAE9", BrushPy),

            // 4. 纯文本 / 日志 / 配置
            ".txt" or ".log" or ".ini" or ".cfg" => ("\uEA7B", BrushTxt), // codicon: file-text

            // 5. Excel 表格
            ".xlsx" or ".xls" or ".csv" => ("\uEBB7", BrushExcel),

            // 6. Word 文档
            ".docx" or ".doc" => ("\uEB7E", BrushWord),

            // 7. PDF
            ".pdf" => ("\uEAEB", BrushPdf),

            // 8. C# / .NET 相关
            ".cs" => ("\uEAE9", BrushCs),
            ".xaml" => ("\uEAE9", BrushJson),

            // 9. Web / 数据格式
            ".json" or ".xml" or ".yaml" or ".yml" => ("\uEB0F", BrushJson),
            ".html" or ".css" => ("\uEA7B", BrushJs),

            //10. 图片
            ".PNG" or ".JPG" => ("\uEAEA", BrushJs),

            // 默认文件
            _ => ("\uEA7B", BrushDefault)
        };
    }
}
