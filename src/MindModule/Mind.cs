using Core.Interfaces;
using MindModule.Services;
using MindModule.ViewModels;
using MindModule.Views;
using Shared.Services;
using Core.Services;

namespace MindModule;

/// <summary>
/// MindModule 模块入口：
/// · 注册脑图工作台的 View / ViewModel 与 <see cref="ITestMindService"/>；
/// · 注册并启动 MindFlow 本地 API（回环 127.0.0.1:5568，见 <see cref="MindFlowApiServer"/>）；
/// · Prism 事件（SelectMindMapEvent / OpenMindFlowFileEvent）的订阅在
///   <see cref="TestMindService"/>（单例）构造函数里完成 —— 不能订阅在模块实例上：
///   模块初始化后不被持有，EventAggregator 的弱引用订阅会被 GC 剪枝，
///   表现为「事件 Publish 了但没人收到」。
/// </summary>
public class Mind : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        containerRegistry.RegisterForNavigation<MindWorkbenchView, MindWorkbenchViewModel>();
        // X6 / WebView2 版工作台（思维导图 + 流程图），作为默认打开目标
        containerRegistry.RegisterForNavigation<MindFlowView, MindFlowViewModel>();

        containerRegistry.RegisterSingleton<ITestMindService>(c =>
        {
            IPromptService? prompt = null;
            try { prompt = c.Resolve<IPromptService>(); }
            catch { /* 提示词服务可选 */ }

            return new TestMindService(
                c.Resolve<IStorageService>(),
                c.Resolve<IStudioInterface>(),
                c.Resolve<IEventAggregator>(),
                c.Resolve<IRegionManager>(),
                c.Resolve<ILogService>(),
                prompt);
        });

        // ★ AI 助手 / Web 看图壳的本地通道：桥（单例，弱引用登记工作台 VM）+ HTTP 服务器（随模块启动）
        containerRegistry.RegisterSingleton<IMindFlowHostBridge, MindFlowHostBridge>();
        containerRegistry.RegisterSingleton<MindFlowApiServer>();
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 启动时强制构造单例服务：其构造函数会完成全部 Prism 事件订阅
        containerProvider.Resolve<ITestMindService>();

        // ★ MindFlow 本地 API（127.0.0.1:5568）：/mindflow/import|generate|status + 只读看图壳。
        //   启动失败（端口被占 / 缺 urlacl 权限）只记日志，绝不影响模块加载。
        try
        {
            containerProvider.Resolve<MindFlowApiServer>().Start();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("MindFlowApiServer",
                $"MindFlow 本地 API 启动失败（不影响模块；端口被占时可执行 " +
                $"netsh http add urlacl url=http://127.0.0.1:5568/ user=Everyone 后重启产品）: {ex.Message}",
                "warning");
        }
    }
}
