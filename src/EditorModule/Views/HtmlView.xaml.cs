using Core.Events;
using Microsoft.Web.WebView2.Core;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Tools.Services;


namespace EditorModule.Views;


public partial class HtmlView : UserControl, INavigationAware, IDisposable
{
    private bool _webView2Initialized = false;

    private IEventAggregator _ea;

    // Markdown 预览：外壳文档只导航一次，后续内容通过 JS 更新，避免滚动条被重置
    private readonly SemaphoreSlim _mdGate = new(1, 1);
    private bool _mdDocReady;
    private bool _markdownVisible;
    private DateTime _lastPreviewScroll = DateTime.MinValue;

    #region ctor

    public HtmlView(IEventAggregator eventAggregator)
    {
        InitializeComponent();

        this.Loaded += HtmlWebView2_Loaded;

        _ea = eventAggregator;

        _ea.GetEvent<WebViewHtmlPdfEvent>().Subscribe(async html => await DisplayHtml(html));

        _ea.GetEvent<WebViewMarkdownEvent>().Subscribe(async html =>
    await Dispatcher.InvokeAsync(async () => await DisplayMarkdown(html)));

        _ea.GetEvent<SyncPreviewScrollEvent>().Subscribe(OnEditorScrolled, ThreadOption.UIThread);

    }

    #endregion
    private async void HtmlWebView2_Loaded(object sender, RoutedEventArgs e)
    {
        if (_webView2Initialized) return;

        try
        {
            await WebView2Service.InitializeControlAsync(HtmlWebView2);
            await HtmlWebView2.EnsureCoreWebView2Async(await WebView2Service.GetEditorEnvironmentAsync());
            if (HtmlWebView2.CoreWebView2 == null) return;

            _webView2Initialized = true;

            HtmlWebView2.CoreWebView2.ContextMenuRequested += CoreWebView2_ContextMenuRequested;
            HtmlWebView2.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;

            HtmlWebView2.CoreWebView2.Settings.AreDevToolsEnabled = true;

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("HtmlView", $"WebView2 初始化失败: {ex.Message}", "error");
        }
    }

    private void CoreWebView2_ContextMenuRequested(object? sender,
        CoreWebView2ContextMenuRequestedEventArgs e)
    {
        // ★ 2026-10-20：统一走 WebView2Service.TryInsertAskAiMenuItem ——
        //   ContextMenuTarget.SelectionText 在右键目标为图片（HtmlView 现在直接显示
        //   截图）时抛 COMException 0x8000000E(E_UNEXPECTED)，裸访问一右键就崩；
        //   共享助手内做 fail-safe，三个视图不再各写一份裸访问。
        WebView2Service.TryInsertAskAiMenuItem(
            e, HtmlWebView2.CoreWebView2, AskAiAboutSelection);
    }

    private void AskAiAboutSelection(string selectedText)
    {
        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
        _ea.GetEvent<AskAiEvent>().Publish($"解释这些内容，并给出建议：\n\n{selectedText}");
    }


    private async Task DisplayMarkdown(string html)
    {
        _markdownVisible = true;

        try
        {
            // 确保 CoreWebView2 已经创建,如果 Loaded 还在初始化，这里会等待它完成
            await HtmlWebView2.EnsureCoreWebView2Async(await WebView2Service.GetEditorEnvironmentAsync());

            if (HtmlWebView2.CoreWebView2 == null)
            {
                LogService.Instance.AddLog("HtmlView", "WebView2 初始化未完成", "notice");
                return;
            }

            await _mdGate.WaitAsync();
            try
            {
                if (!_mdDocReady)
                {
                    await NavigateMarkdownShellAsync();
                    _mdDocReady = true;
                }

                // 只替换正文：文档外壳（样式 + 滚动监听）保持不变
                string json = JsonSerializer.Serialize(html ?? string.Empty);
                await HtmlWebView2.CoreWebView2.ExecuteScriptAsync(
                    $"window.__setMarkdown && window.__setMarkdown({json});");
            }
            finally
            {
                _mdGate.Release();
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("HtmlView", $"初始化异常: {ex.Message}", "error");
        }
    }

    private async Task NavigateMarkdownShellAsync()
    {
        var tcs = new TaskCompletionSource<bool>();
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            HtmlWebView2.CoreWebView2.NavigationCompleted -= Handler;
            tcs.TrySetResult(e.IsSuccess);
        }

        HtmlWebView2.CoreWebView2.NavigationCompleted += Handler;
        HtmlWebView2.NavigateToString(BuildMarkdownShell());
        await tcs.Task;
    }

    /// <summary>接收预览区滚动消息（MD_SCROLL），转发给编辑区做反向同步。</summary>
    private void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_markdownVisible) return;

        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;

            if (!root.TryGetProperty("type", out var type) || type.GetString() != "MD_SCROLL")
                return;

            double ratio = root.TryGetProperty("ratio", out var r) && r.TryGetDouble(out var rv) ? rv : 0;
            int topLine = root.TryGetProperty("topLine", out var l) && l.TryGetInt32(out var lv) ? lv : 0;

            _ea.GetEvent<SyncPreviewScrollEvent>().Publish(new PreviewScrollPayload
            {
                Source = "preview",
                Ratio = Math.Clamp(ratio, 0, 1),
                TargetLine = topLine
            });
        }
        catch
        {
            // 非本视图的 Web 消息，忽略
        }
    }

    /// <summary>编辑区滚动 → 预览区。</summary>
    private void OnEditorScrolled(PreviewScrollPayload payload)
    {
        if (payload == null || payload.Source != "editor") return;
        if (!_markdownVisible || !_mdDocReady || HtmlWebView2.CoreWebView2 == null) return;

        var now = DateTime.UtcNow;
        if ((now - _lastPreviewScroll).TotalMilliseconds < 30) return;
        _lastPreviewScroll = now;

        string ratio = Math.Clamp(payload.Ratio, 0, 1).ToString("0.######", CultureInfo.InvariantCulture);
        _ = HtmlWebView2.CoreWebView2.ExecuteScriptAsync(
            $"window.__scrollTo && window.__scrollTo({payload.TopLine}, {ratio});");
    }

    private static string BuildMarkdownShell() => """
<!DOCTYPE html>
<html>
<head>
<meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1'>
<style>
  * { box-sizing: border-box; }
  html, body { margin: 0; padding: 0; height: 100%; background: #1a1a2e; }
  #md-root {
    position: relative;
    height: 100%;
    overflow-y: auto;
    padding: 24px 32px;
    color: #d4d4d4;
    font-family: -apple-system, 'Segoe UI', sans-serif;
    line-height: 1.75;
    font-size: 14px;
  }
  #md-root::-webkit-scrollbar { width: 8px; }
  #md-root::-webkit-scrollbar-thumb { background: #333; border-radius: 4px; }
  h1,h2,h3,h4,h5,h6 { color: #a599e9; margin: 20px 0 10px; padding-bottom: 6px; border-bottom: 1px solid #3d3d5c; }
  p { margin: 8px 0; }
  a { color: #6366f1; text-decoration: none; }
  a:hover { text-decoration: underline; }
  code { font-family: Consolas, 'Courier New', monospace; background: #252537; padding: 2px 6px; border-radius: 4px; font-size: 13px; }
  pre { background: #252537; border: 1px solid #3d3d5c; border-radius: 6px; padding: 14px; overflow-x: auto; margin: 12px 0; }
  pre code { background: transparent; padding: 0; }
  table { border-collapse: collapse; width: 100%; margin: 12px 0; }
  th, td { border: 1px solid #3d3d5c; padding: 8px 12px; text-align: left; }
  th { background: #252537; color: #a599e9; }
  tr:nth-child(even) { background: #1e1e38; }
  blockquote { border-left: 3px solid #6366f1; margin: 12px 0; padding: 8px 16px; color: #94a3b8; background: #1e1e38; border-radius: 0 4px 4px 0; }
  img { max-width: 100%; border-radius: 4px; }
  hr { border: none; border-top: 1px solid #3d3d5c; margin: 16px 0; }
  ul, ol { padding-left: 24px; margin: 8px 0; }
  li { margin: 4px 0; }
  .task-list-item { list-style: none; margin-left: -20px; }
</style>
</head>
<body>
<div id="md-root"></div>
<script>
(function () {
  var root = document.getElementById('md-root');
  var suppress = false;

  window.__setMarkdown = function (html) {
    root.innerHTML = html || '';
  };

  function ratio() {
    var max = root.scrollHeight - root.clientHeight;
    return max > 0 ? root.scrollTop / max : 0;
  }

  function topLine() {
    var items = root.querySelectorAll('[data-line]');
    var top = root.getBoundingClientRect().top;
    var current = 0;
    items.forEach(function (el) {
      var r = el.getBoundingClientRect();
      if (r.top - top <= 4) current = parseInt(el.getAttribute('data-line'), 10) || 0;
    });
    return current;
  }

  root.addEventListener('scroll', function () {
    if (suppress) return;
    try {
      window.chrome.webview.postMessage({ type: 'MD_SCROLL', ratio: ratio(), topLine: topLine() });
    } catch (e) { }
  });

  // line > 0 且有 data-line 元素时按行对齐，否则退回比例映射
  window.__scrollTo = function (line, r) {
    suppress = true;
    var best = null;
    if (line > 0) {
      root.querySelectorAll('[data-line]').forEach(function (el) {
        var ln = parseInt(el.getAttribute('data-line'), 10) || 0;
        if (ln <= line && (!best || ln > (parseInt(best.getAttribute('data-line'), 10) || 0))) best = el;
      });
    }
    if (best) {
      root.scrollTop = best.offsetTop - 8;
    } else {
      var max = root.scrollHeight - root.clientHeight;
      root.scrollTop = Math.max(0, Math.min(max, (r || 0) * max));
    }
    setTimeout(function () { suppress = false; }, 40);
  };
})();
</script>
</body>
</html>
""";


    private async Task DisplayHtml(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        // 切到文件/图片视图后，Markdown 外壳已被替换，下次预览需要重新导航
        _markdownVisible = false;
        _mdDocReady = false;

        try
        {
            // 确保 CoreWebView2 已经创建,如果 Loaded 还在初始化，这里会等待它完成
            await HtmlWebView2.EnsureCoreWebView2Async(await WebView2Service.GetEditorEnvironmentAsync());

            if (HtmlWebView2.CoreWebView2 == null)
            {
                LogService.Instance.AddLog("HtmlView", "WebView2 初始化未完成", "notice");
                return;
            }

            var ext = Path.GetExtension(path).ToLowerInvariant();

            // ★ 2026-10-24：SVG/HTML 走多标签（参照 md 编辑器 tab：可同时开多个、可关闭所有/左/右）
            if (ext is ".svg" or ".html" or ".htm")
            {
                OpenTab(path);
                return;
            }

            string uri = new Uri(path).AbsoluteUri;
            HtmlWebView2.CoreWebView2.Navigate(uri);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("HtmlView", $"初始化异常: {ex.Message}", "error");
        }
    }

    #region 多标签（SVG / HTML）

    private readonly ObservableCollection<HtmlTabItem> _tabs = new();

    /// <summary>打开（或激活已存在的）标签页。</summary>
    private void OpenTab(string path)
    {
        var existing = _tabs.FirstOrDefault(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null) { ActivateTab(existing); return; }

        _tabs.Add(new HtmlTabItem { Title = Path.GetFileName(path), Path = path });
        TabStrip.ItemsSource = _tabs;
        ActivateTab(_tabs[^1]);
    }

    private void ActivateTab(HtmlTabItem tab)
    {
        foreach (var t in _tabs) t.IsActive = ReferenceEquals(t, tab);
        TabStripHost.Visibility = Visibility.Visible;
        _ = RenderTabAsync(tab);
    }

    private async Task RenderTabAsync(HtmlTabItem tab)
    {
        _markdownVisible = false;
        _mdDocReady = false;

        try
        {
            if (HtmlWebView2.CoreWebView2 == null) return;
            if (tab.Path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                var svg = await File.ReadAllTextAsync(tab.Path);
                HtmlWebView2.CoreWebView2.NavigateToString(BuildSvgViewerHtml(svg));
            }
            else
            {
                HtmlWebView2.CoreWebView2.Navigate(new Uri(tab.Path).AbsoluteUri);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("HtmlView", $"渲染标签失败: {ex.Message}", "error");
        }
    }

    private void CloseTab(HtmlTabItem tab)
    {
        int i = _tabs.IndexOf(tab);
        if (i < 0) return;
        _tabs.RemoveAt(i);

        if (_tabs.Count == 0)
        {
            TabStripHost.Visibility = Visibility.Collapsed;
            _markdownVisible = false;
            _mdDocReady = false;
            try { HtmlWebView2.CoreWebView2?.NavigateToString("<html><body style='background:#1e1e1e'></body></html>"); } catch { }
            return;
        }
        ActivateTab(_tabs[Math.Min(i, _tabs.Count - 1)]);
    }

    private void TabItem_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is HtmlTabItem tab)
        {
            ActivateTab(tab);
            e.Handled = true;
        }
    }

    private void TabClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is HtmlTabItem tab)
        {
            CloseTab(tab);
            e.Handled = true;
        }
    }

    private void TabItem_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not HtmlTabItem tab) return;

        var cm = new ContextMenu();
        var miAll = new MenuItem { Header = "关闭所有" };
        miAll.Click += (_, _) => { foreach (var t in _tabs.ToList()) CloseTab(t); };
        var miLeft = new MenuItem { Header = "关闭左侧" };
        miLeft.Click += (_, _) => CloseSide(tab, left: true);
        var miRight = new MenuItem { Header = "关闭右侧" };
        miRight.Click += (_, _) => CloseSide(tab, left: false);
        cm.Items.Add(miAll);
        cm.Items.Add(miLeft);
        cm.Items.Add(miRight);

        fe.ContextMenu = cm;
        cm.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>关闭左侧（left=true）或右侧的标签，保留当前标签。</summary>
    private void CloseSide(HtmlTabItem anchor, bool left)
    {
        int idx = _tabs.IndexOf(anchor);
        if (idx < 0) return;
        var targets = left ? _tabs.Take(idx).ToList() : _tabs.Skip(idx + 1).ToList();
        foreach (var t in targets) CloseTab(t);
    }

    #endregion

    /// <summary>
    /// SVG 查看器包装（2026-10-24 二次修订）：
    /// · 背景改纯黑（#000），贴合电气图纸的深色底；HUD 用深色半透明。
    /// · ★ 放大不再用 CSS `transform: scale()`——那会让 WebView2 把内容**栅格化成位图再拉伸，必然模糊**
    ///   （尤其配 `will-change: transform` 直接建合成层）。现在缩放 = **改 SVG 的 CSS 宽高**，
    ///   浏览器按新尺寸**重新做矢量绘制**，任何倍率都清晰；transform 只用于**平移**（平移不涉及重采样）。
    /// · 初始"适应窗口"（等比 ×0.96 居中）；滚轮以鼠标为锚点缩放 0.05x~40x；拖拽平移；双击复位。
    /// </summary>
    private static string BuildSvgViewerHtml(string svg)
    {
        if (string.IsNullOrWhiteSpace(svg)) return "<html><body style='background:#000'>（空 SVG）</body></html>";
        var i = svg.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
        if (i > 0) svg = svg[i..];   // 去掉 XML 声明/注释前缀，避免 NavigateToString 解析问题

        const string head = """
<!DOCTYPE html><html><head><meta charset="utf-8"><style>
html,body{margin:0;height:100%;background:#000;overflow:hidden;font-family:'Microsoft YaHei',Arial,sans-serif}
#stage{position:fixed;inset:0;overflow:hidden;background:#000;cursor:grab}
#stage.dragging{cursor:grabbing}
#wrap{transform-origin:0 0;display:inline-block}
#wrap svg{display:block}
#hud{position:fixed;right:10px;bottom:10px;font-size:12px;color:#d8d8d8;background:rgba(24,24,24,.88);
     border:1px solid #3a3a3a;border-radius:4px;padding:3px 8px;pointer-events:none;user-select:none}
</style></head><body>
<div id="stage"><div id="wrap">
""";

        const string tail = """
</div></div><div id="hud">滚轮缩放 · 拖拽平移 · 双击适应窗口</div>
<script>
(function(){
 var stage=document.getElementById('stage'),wrap=document.getElementById('wrap'),svg=wrap.querySelector('svg');
 var scale=1,tx=0,ty=0,nat={w:800,h:600},dragging=false,sx=0,sy=0,baseTx=0,baseTy=0;

 function natural(){
   if(!svg) return {w:800,h:600};
   var vb=svg.viewBox&&svg.viewBox.baseVal;
   if(vb&&vb.width>0&&vb.height>0) return {w:vb.width,h:vb.height};
   var w=parseFloat(svg.getAttribute('width'))||0,h=parseFloat(svg.getAttribute('height'))||0;
   if(w>0&&h>0) return {w:w,h:h};
   var r=svg.getBoundingClientRect();return {w:r.width||800,h:r.height||600};
 }
 // ★ 缩放 = 改 SVG 自身尺寸（矢量重绘，清晰）；平移 = transform:translate（不重采样）
 function apply(){
   svg.style.width=(nat.w*scale)+'px';
   svg.style.height=(nat.h*scale)+'px';
   svg.style.maxWidth='none'; svg.style.maxHeight='none';
   wrap.style.transform='translate('+tx+'px,'+ty+'px)';
 }
 function fit(){
   var W=stage.clientWidth,H=stage.clientHeight;
   scale=Math.min(W/nat.w,H/nat.h)*0.96;
   tx=(W-nat.w*scale)/2; ty=(H-nat.h*scale)/2; apply();
 }
 function zoomAt(mx,my,k){
   var ns=Math.max(0.05,Math.min(40,scale*k));
   if(ns===scale) return;
   var docX=(mx-tx)/scale, docY=(my-ty)/scale;   // 鼠标下的内容坐标
   scale=ns;
   tx=mx-docX*ns; ty=my-docY*ns; apply();
 }
 stage.addEventListener('wheel',function(e){
   e.preventDefault();
   var r=stage.getBoundingClientRect();
   zoomAt(e.clientX-r.left,e.clientY-r.top,e.deltaY<0?1.12:1/1.12);
 },{passive:false});
 stage.addEventListener('mousedown',function(e){
   dragging=true;sx=e.clientX;sy=e.clientY;baseTx=tx;baseTy=ty;stage.classList.add('dragging');
 });
 window.addEventListener('mousemove',function(e){
   if(!dragging)return; tx=baseTx+(e.clientX-sx); ty=baseTy+(e.clientY-sy); apply();
 });
 window.addEventListener('mouseup',function(){dragging=false;stage.classList.remove('dragging');});
 stage.addEventListener('dblclick',fit);
 window.addEventListener('resize',fit);

 nat=natural();
 svg.removeAttribute('height');
 svg.setAttribute('width',nat.w);
 apply();fit();
})();
</script></body></html>
""";

        return head + svg + tail;
    }

    public async void Dispose()
    {
        if (HtmlWebView2 == null) return;
        try
        {
            HtmlWebView2.Dispose();
            await WebView2Service.DisposeControlAsync(HtmlWebView2);
            HtmlWebView2.CoreWebView2.ContextMenuRequested -= CoreWebView2_ContextMenuRequested;
            HtmlWebView2.CoreWebView2.WebMessageReceived -= CoreWebView2_WebMessageReceived;
            _webView2Initialized = false;
        }
        catch { }
    }

    #region 导航

    public void OnNavigatedTo(NavigationContext navigationContext) { }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext) { }

    #endregion
}

/// <summary>
/// SVG/HTML 多标签项（2026-10-24）：标题 + 路径 + 选中态配色（VS Code 风格）。
/// </summary>
public sealed class HtmlTabItem : INotifyPropertyChanged
{
    private static readonly Brush ActiveBg = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));
    private static readonly Brush ActiveBorder = new SolidColorBrush(Color.FromRgb(0x3E, 0x3E, 0x3E));
    private static readonly Brush IdleFg = new SolidColorBrush(Color.FromRgb(0x9C, 0x9C, 0x9C));
    private static readonly Brush ActiveFg = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));

    public string Title { get; init; } = "";
    public string Path { get; init; } = "";

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            Raise(nameof(IsActive));
            Raise(nameof(TabBackground));
            Raise(nameof(TabBorder));
            Raise(nameof(TabForeground));
        }
    }

    public Brush TabBackground => IsActive ? ActiveBg : Brushes.Transparent;
    public Brush TabBorder => IsActive ? ActiveBorder : Brushes.Transparent;
    public Brush TabForeground => IsActive ? ActiveFg : IdleFg;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}