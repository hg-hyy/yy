using GitModule.Infrastructure;
using GitModule.Services;
using GitModule.ViewModels;
using GitModule.Views;
using Prism.Ioc;
using Prism.Modularity;

namespace GitModule;

/// <summary>
/// Prism 模块入口。类名避开 "GitModule" 以免与命名空间冲突，如项目已有统一的模块命名规范请改名。
/// 注册：moduleCatalog.AddModule&lt;GitModuleRegistry&gt;();
/// </summary>
public sealed class GitModuleRegistry : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // IGitLog 如已由 LogModule 提供实现，请删掉下面这行，改用已有注册。
        containerRegistry.RegisterSingleton<IGitLog, TraceGitLog>();
        containerRegistry.RegisterSingleton<GitRepositoryManager>();
        containerRegistry.RegisterSingleton<GitOperationCoordinator>();
        containerRegistry.RegisterSingleton<GitOperationRunner>();
        containerRegistry.RegisterSingleton<GitStatusService>();
        containerRegistry.RegisterSingleton<IGitService, GitService>();
        containerRegistry.RegisterSingleton<IGitDiffService, GitDiffService>();
        containerRegistry.RegisterSingleton<IGitHistoryService, GitHistoryService>();
        containerRegistry.RegisterSingleton<IGitBranchService, GitBranchService>();
        containerRegistry.RegisterSingleton<IGitRemoteService, GitRemoteService>();
        containerRegistry.RegisterSingleton<IGitCapabilityService, GitCapabilityService>();
        // 凭据提供者：UI 版（模态窗口 + SecureString）。测试可替换为 DelegateGitCredentialProvider。
        containerRegistry.RegisterSingleton<IGitCredentialProvider, UiGitCredentialProvider>();
        containerRegistry.RegisterSingleton<GitRepositoryWatcher>();

        containerRegistry.RegisterSingleton<IUiDispatcher, WpfUiDispatcher>();
        containerRegistry.RegisterSingleton<IGitDialogService, WpfGitDialogService>();

        // 面板、状态栏、角标共享同一份状态，所以 ViewModel 是单例。
        containerRegistry.RegisterSingleton<GitViewModel>();
        containerRegistry.RegisterSingleton<GitStatusIndicatorViewModel>();
        containerRegistry.RegisterSingleton<GitDiffTabsViewModel>();
        containerRegistry.RegisterSingleton<GitHistoryViewModel>();
        containerRegistry.RegisterSingleton<GitBranchViewModel>();

        containerRegistry.RegisterForNavigation<GitControlView>(GitViewNames.GitControl);
        containerRegistry.RegisterForNavigation<GitDiffTabsView>(GitViewNames.GitDiff);
        containerRegistry.RegisterForNavigation<GitHistoryView>(GitViewNames.GitHistory);
        containerRegistry.RegisterForNavigation<GitBranchView>(GitViewNames.GitBranches);
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 提前创建，使其在面板第一次显示之前就开始监听"打开仓库"事件和状态变化。
        // 顺序有意义：GitIndicatorChangedEvent 是一次性广播，订阅方（GitDiffTabsViewModel/GitBranchViewModel）
        // 必须先于发布方（GitStatusIndicatorViewModel 构造时的初始状态发布）存在。
        containerProvider.Resolve<GitDiffTabsViewModel>();
        containerProvider.Resolve<GitHistoryViewModel>();
        containerProvider.Resolve<GitBranchViewModel>();
        containerProvider.Resolve<GitViewModel>();
        containerProvider.Resolve<GitStatusIndicatorViewModel>();
        // 文件监听最后启动：此时订阅链完整，外部修改触发的刷新能正确送达各界面。
        containerProvider.Resolve<GitRepositoryWatcher>();
    }
}
