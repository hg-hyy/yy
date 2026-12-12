using Core.Events;
using Core.Interfaces;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;

namespace Shared.Services;



public class TrayService : ITrayService, IDisposable
{
    // ── 常量 ─
    private const int MenuMinWidth = 180;
    private const float MenuFontSize = 10.5f;
    private const string MenuFontName = "Microsoft YaHei UI";

    // ── 字段 ─
    private NotifyIcon? _notifyIcon;
    private bool _isInitialized;
    private bool _disposed;
    private readonly IEventAggregator _ea;

    public TrayService(IEventAggregator ea)
    {
        _ea = ea;
        _ea.GetEvent<NotificationEvent>().Subscribe(msg => ShowBalloon("提示", msg));
    }

    // ── 初始化 
    public void Initialize()
    {
        if (_isInitialized) return;

        try
        {
            var icon = LoadTrayIcon();
            if (icon == null) return; // 理论上不会发生（有系统图标兜底）

            _notifyIcon = new NotifyIcon
            {
                Icon = icon,
                Visible = true,
                Text = "TestStudio"
            };

            _notifyIcon.ContextMenuStrip = BuildMenu();
            _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();

            _isInitialized = true;
        }
        catch (Exception ex)
        {
            // 托盘初始化失败不影响主程序运行
            System.Diagnostics.Debug.WriteLine($"[TrayService] Init failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 加载托盘图标，优先级：pack:// 编译资源 → 当前 exe 提取 → 系统默认图标。
    /// <para>
    /// 托盘是主窗口被隐藏后唯一的恢复路径，绝不允许因图标问题静默失败
    /// （csproj 资源条目异常、pack:// 路径变更都会让 GetResourceStream 返回 null，
    /// 旧实现直接 NullReferenceException 被 catch 吞掉 → 用户最小化后无法恢复窗口）。
    /// </para>
    /// </summary>
    private static Icon? LoadTrayIcon()
    {
        // 1) pack://application 资源（正常路径）
        try
        {
            var iconUri = new Uri("pack://application:,,,/TestStudio;component/Resources/app_icon.ico");
            var streamInfo = System.Windows.Application.GetResourceStream(iconUri);
            if (streamInfo != null)
            {
                return new Icon(streamInfo.Stream);
            }
        }
        catch
        {
            // 资源不可用时走回退
        }

        // 2) 从当前进程 exe 提取（ApplicationIcon 一定嵌入了 app_icon.ico）
        try
        {
            var exe = System.Windows.Forms.Application.ExecutablePath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return extracted;
            }
        }
        catch
        {
            // exe 提取失败 → 系统图标
        }

        // 3) 系统默认图标兜底
        return SystemIcons.Application;
    }

    // ── 构建菜单 
    private ContextMenuStrip BuildMenu()
    {
        // 显式设置字体，解决菜单过小问题（系统默认字体往往只有 8pt）
        var font = new Font(MenuFontName, MenuFontSize, System.Drawing.FontStyle.Regular, GraphicsUnit.Point);
        var menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            Font = font,
            BackColor = DarkMenuRenderer.ColorBack,
            ForeColor = DarkMenuRenderer.ColorFore,
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Padding = new Padding(0, 4, 0, 4),
            MinimumSize = new System.Drawing.Size(MenuMinWidth, 0)
        };

        var openItem = MakeItem("打开程序");
        var exitItem = MakeItem("退出程序");

        openItem.Click += (_, _) => ShowMainWindow();
        exitItem.Click += (_, _) =>
            System.Windows.Application.Current.Dispatcher.Invoke(
                System.Windows.Application.Current.Shutdown);

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        return menu;
    }

    /// <summary>Padding(水平16, 垂直8) 使行高约 36–40 px</summary>
    private static ToolStripMenuItem MakeItem(string text) =>
        new(text)
        {
            Padding = new Padding(16, 8, 16, 8),
            Margin = new Padding(0),
            AutoSize = true
        };

    // ── 显示主窗口 
    private static void ShowMainWindow()
    {
        System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            var win = System.Windows.Application.Current.MainWindow;
            if (win is null) return;

            win.Show();
            if (win.WindowState == WindowState.Minimized)
                win.WindowState = WindowState.Normal;
            win.Activate();
        });
    }

    // ── 气泡通知 
    public void ShowBalloon(string title, string message)
    {
        if (_notifyIcon is null || !_isInitialized) return;
        _notifyIcon.ShowBalloonTip(3000, title, message, ToolTipIcon.Info);
    }

    // ── 释放（防止幽灵图标）
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_notifyIcon is null) return;

        _notifyIcon.Visible = false;               // 立即从任务栏移除
        _notifyIcon.ContextMenuStrip?.Font?.Dispose();
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Icon?.Dispose();
        _notifyIcon.Dispose();
        _notifyIcon = null;
    }
}

public sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    // 统一色板（供外部读取背景色）
    public static readonly Color ColorBack = ColorTranslator.FromHtml("#161B22");
    public static readonly Color ColorFore = ColorTranslator.FromHtml("#C9D1D9");
    private static readonly Color ColorHover = ColorTranslator.FromHtml("#21262D");
    private static readonly Color ColorBorder = ColorTranslator.FromHtml("#30363D");
    private static readonly Color ColorAccent = ColorTranslator.FromHtml("#388BFD");
    private static readonly Color ColorDisable = Color.FromArgb(90, 180, 180, 180);

    public DarkMenuRenderer() : base(new DarkColorTable()) { }

    // 整体背景
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var b = new SolidBrush(ColorBack);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    // 外边框
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        using var p = new Pen(ColorBorder);
        e.Graphics.DrawRectangle(p, rect);
    }

    // 菜单项背景（含 hover 高亮 + 左侧蓝色指示条）
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Available) return;

        var g = e.Graphics;
        var item = e.Item;
        // 内缩 4px，避免贴边
        var rect = new Rectangle(4, 1, item.Width - 8, item.Height - 2);

        if (item.Selected && item.Enabled)
        {
            using var b = new SolidBrush(ColorHover);
            g.FillRectangle(b, rect);

            // 左侧 2px 蓝色指示条
            using var accent = new SolidBrush(ColorAccent);
            g.FillRectangle(accent, new Rectangle(4, 6, 2, item.Height - 12));
        }
        else
        {
            using var b = new SolidBrush(ColorBack);
            g.FillRectangle(b, rect);
        }
    }

    // 文字颜色
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        // ❌ 不要调用 base —— base 使用 e.TextRectangle（Padding 裁剪后的小矩形）
        //    其高度 ≠ 行高，StringAlignment.Center 参照错误，文字贴顶
        // base.OnRenderItemText(e);

        var item = e.Item;
        var g = e.Graphics;
        var color = item.Enabled ? ColorFore : ColorDisable;

        // 以整行高度为参照，垂直居中对齐
        // X / Width 仍取 e.TextRectangle，保留左右 Padding 的缩进
        var rect = new RectangleF(
            e.TextRectangle.X,          // 保留左侧 Padding 缩进
            0,                          // 从行顶开始，覆盖完整行高
            e.TextRectangle.Width,      // 保留右侧 Padding 缩进
            item.Height                 // ✅ 完整行高 = 正确垂直居中参照
        );

        using var brush = new SolidBrush(color);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Near,    // 水平：左对齐
            LineAlignment = StringAlignment.Center,  // 垂直：居中 ✅
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };

        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.DrawString(item.Text, e.TextFont, brush, rect, sf);
    }

    // 分隔线
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var p = new Pen(ColorBorder);
        e.Graphics.DrawLine(p, 12, y, e.Item.Width - 12, y);
    }
}

public sealed class DarkColorTable : ProfessionalColorTable
{
    public override Color MenuItemSelected => ColorTranslator.FromHtml("#21262D");
    public override Color MenuItemBorder => ColorTranslator.FromHtml("#388BFD");
    public override Color MenuBorder => ColorTranslator.FromHtml("#30363D");
    public override Color ToolStripDropDownBackground => ColorTranslator.FromHtml("#161B22");
    public override Color ImageMarginGradientBegin => ColorTranslator.FromHtml("#161B22");
    public override Color ImageMarginGradientMiddle => ColorTranslator.FromHtml("#161B22");
    public override Color ImageMarginGradientEnd => ColorTranslator.FromHtml("#161B22");
    public override Color MenuStripGradientBegin => ColorTranslator.FromHtml("#161B22");
    public override Color MenuStripGradientEnd => ColorTranslator.FromHtml("#161B22");
}