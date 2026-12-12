using EditorModule.ViewModels;
using EditorModule.Views;
using ExplorerModule.ViewModels;
using ExplorerModule.Views;
using Tools.Services;

namespace EditorModule;

public class Editor : IModule
{

    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View
        containerRegistry.RegisterForNavigation<ExplorerPanel, ExplorerPanelViewModel>();

        containerRegistry.RegisterForNavigation<AvalonView, AvalonViewModel>();
        containerRegistry.RegisterForNavigation<MonacoView>();
        containerRegistry.RegisterForNavigation<HtmlView>();

        containerRegistry.RegisterForNavigation<ScenarioView, ScenarioViewModel>();
        containerRegistry.RegisterSingleton<ScenarioService>();

    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("ExplorerRegion", typeof(ExplorerPanel));
        regionManager.RegisterViewWithRegion("ContentRegion", typeof(AvalonView));
    }
}
