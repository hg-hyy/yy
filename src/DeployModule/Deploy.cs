using Core.Interfaces;
using DeployModule.Views;
using Tools.Services;


namespace DeployModule;

public class Deploy : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View
        containerRegistry.RegisterForNavigation<DeployView>();
        containerRegistry.RegisterForNavigation<MonitorView>();
        containerRegistry.RegisterForNavigation<FtpPathView>();
        containerRegistry.RegisterForNavigation<HostView>();

        containerRegistry.RegisterSingleton<IFtpService, FtpService>();
        containerRegistry.RegisterSingleton<IHostDeploy, HostDeployService>();
        containerRegistry.RegisterSingleton<IHostMonitor, HostMonitorService>();
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("ContentRegion", typeof(DeployView));
    }
}
