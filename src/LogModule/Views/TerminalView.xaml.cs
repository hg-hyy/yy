using Microsoft.Web.WebView2.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LogModule.ViewModels;
using Shared.Services;
using Core.Services;
using Tools.Services;

namespace LogModule.Views;

public partial class TerminalView : UserControl, INavigationAware
{
    private bool _terminalInitialized;

    public TerminalView()
    {
        InitializeComponent();

        this.SizeChanged += (s, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                if (DataContext is TerminalViewModel vm)
                    vm.SendActualSize();
            }
        };

        this.Loaded += TerminalWebView2_Loaded;
    }

    private async void TerminalWebView2_Loaded(object sender, RoutedEventArgs e)
    {
        // Tab 来回切换会反复触发 Loaded：WebView 只能初始化一次，
        // 否则 WebMessageReceived / SizeChanged 会被重复挂载，终端一次按键写入多遍
        if (_terminalInitialized || TerminalWebView2 == null) return;
        _terminalInitialized = true;

        try
        {
            await WebView2Service.InitializeControlAsync(TerminalWebView2);
        }
        catch (Exception ex)
        {
            _terminalInitialized = false;
            LogService.Instance.AddLog("Terminal", $"初始化终端失败: {ex.Message}", "error");
            return;
        }

        var core = TerminalWebView2.CoreWebView2;
        if (core == null)
        {
            _terminalInitialized = false;
            return;
        }

        // 开发时打开 DevTools
        //TerminalWebView2.CoreWebView2.OpenDevToolsWindow();

        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot", "Terminal");
        core.SetVirtualHostNameToFolderMapping(
            "terminal.app", path, CoreWebView2HostResourceAccessKind.Allow);

        TerminalWebView2.Source = new Uri("http://terminal.app/index.html");

        if (DataContext is TerminalViewModel vm)
        {
            vm.Initialize(TerminalWebView2);
        }
    }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        // 每次切回 Tab 时通知终端重新 fit + focus
        if (DataContext is TerminalViewModel vm)
            vm.RequestFocus();
    }
    public void OnNavigatedFrom(NavigationContext navigationContext) { }
}
