
using Core.Services;
using Core.Interfaces;
using SecurityModule.ViewModels;
using SecurityModule.Views;
using Tools.Services;

namespace SecurityModule;

public class Security : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View
        containerRegistry.RegisterForNavigation<AwvsScanView, AwvsScanViewModel>();
        containerRegistry.RegisterForNavigation<AppScanView, AppScanViewModel>();
        containerRegistry.RegisterForNavigation<ClamAvView, ClamAvViewModel>();
        containerRegistry.RegisterForNavigation<GvmScanView, GvmScanViewModel>();
        containerRegistry.RegisterForNavigation<NmapView, NmapViewModel>();
        containerRegistry.RegisterForNavigation<NucleiView, NucleiViewModel>();
        containerRegistry.RegisterForNavigation<SecurityToolsView, SecurityToolsViewModel>();

        containerRegistry.RegisterSingleton<SecurityReportService>();
        containerRegistry.RegisterSingleton<IGvmService, GvmService>();
        containerRegistry.RegisterSingleton<IAwvsApiService, AwvsApiService>();
        containerRegistry.RegisterSingleton<IClamAvService, ClamAvService>();
        containerRegistry.RegisterSingleton<INmapService, NmapService>();
        containerRegistry.RegisterSingleton<INucleiService, NucleiService>();
        containerRegistry.RegisterSingleton<IHuorongService, HuorongService>();
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 2026-11-05：把安全扫描工具挂给 Agent。
        //   工具逻辑早就写在 Tools/Services/SecurityScanTools.cs（38 个方法），
        //   但 Provider 一直是注释草稿，从没挂上。这里只挑高频子集：
        //   全量 38 个工具的 schema 每轮都要重送，约 6-8k token，不值得。
        try
        {
            var logic = new SecurityScanTools(
                containerProvider.Resolve<IStudioInterface>(),
                containerProvider.Resolve<IGvmService>(),
                containerProvider.Resolve<IAwvsApiService>(),
                containerProvider.Resolve<IAppScanService>(),
                containerProvider.Resolve<INmapService>(),
                containerProvider.Resolve<INucleiService>(),
                containerProvider.Resolve<IClamAvService>(),
                containerProvider.Resolve<SecurityReportService>(),
                containerProvider.Resolve<IStorageService>(),
                containerProvider.Resolve<IEventAggregator>());

            SecurityToolsRegistry.Bind(logic);
        }
        catch (Exception ex)
        {
            // 服务没注册全（例如安全模块半装）时不能让主壳起不来，退化为"没有安全工具"
            Core.Services.LogService.Instance.AddLog("Security",
                $"安全扫描工具未挂载：{ex.Message}", "warning");
        }

        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("ContentRegion", typeof(SecurityToolsView));
    }

}
