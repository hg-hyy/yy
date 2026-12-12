using Core.Services;
using Shared.Services.Canvas;
using System.Windows;
using System.Windows.Controls;
using MindModule.ViewModels;

namespace MindModule.Views;

/// <summary>
/// MindFlow 工作台（X6 画布）：
/// 仿 ElectricalDesignView 的**组合根**模式 —— 本视图只做三件事：
///   ① 把 WebView2 控件包成 <see cref="ICanvasHost"/>；
///   ② 挂到 ViewModel（<c>SetCanvasHost</c>）；
///   ③ 引导一次（<c>InitializeAsync</c>）。
/// 环境创建 / 虚拟主机映射 / 缓存绕过 / 导航 / 事件签名全部下沉到
/// <see cref="WebView2CanvasHost"/>（与电气画布共用同一份实现）。
/// 通信协议仍是 JSON 字符串消息（前端 <c>window.chrome.webview.postMessage</c>）。
/// </summary>
public partial class MindFlowView : UserControl
{
    /// <summary>
    /// 画布宿主。MindFlow 的两处差异用 <see cref="CanvasHostOptions"/> 表达：
    ///   · 虚拟主机 mindflow.studio、前端目录 wwwroot/MindFlow；
    ///   · 禁用浏览器加速键 —— 整页 reload 会把正在编辑的文档状态（撤销栈、未保存改动）
    ///     连同画布一起撕掉。
    /// 引导只做一次由宿主内部的 IsBooted 保证（视图重激活不再重复 Navigate）。
    /// </summary>
    private readonly WebView2CanvasHost _canvasHost;

    public MindFlowView()
    {
        InitializeComponent();
        _canvasHost = new WebView2CanvasHost(MindFlowWebView, new CanvasHostOptions
        {
            VirtualHost = "mindflow.studio",
            WebSubDirectory = "MindFlow",
            DisableBrowserAcceleratorKeys = true,
        });
        Loaded += MindFlowView_Loaded;
    }

    private async void MindFlowView_Loaded(object sender, RoutedEventArgs e)
    {
        // 先挂宿主、后引导：确保导航完成时（webReady 上报）VM 已经订阅了消息。
        if (DataContext is MindFlowViewModel vm)
        {
            vm.SetCanvasHost(_canvasHost);
        }

        if (!await _canvasHost.InitializeAsync())
        {
            Core.Services.LogService.Instance.AddLog(
                "MindFlowView", "画布宿主初始化失败（WebView2 运行时或前端目录不可用）", "error");
        }
    }
}
