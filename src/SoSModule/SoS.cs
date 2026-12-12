
using Core.Interfaces;
using SoSModule.ViewModels;
using SoSModule.Views;
using System.Reflection;
using Tools.Services;

namespace SoSModule;

public class SoS : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // 在这里注册该模块特有的 ViewModel 和 View
        containerRegistry.RegisterForNavigation<SosView, SosViewModel>();
        containerRegistry.RegisterDialog<GetLatestFileDialog, GetLatestFileViewModel>();
        containerRegistry.RegisterDialog<ViewOrEditFileDialog, ViewOrEditFileViewModel>();
        containerRegistry.RegisterDialog<CheckInDialog, CheckInDialogViewModel>();
        containerRegistry.RegisterDialog<DiffDialog, DiffDialogViewModel>();
        containerRegistry.RegisterDialog<ShareFileDialog, ShareFileDialogViewModel>();
        containerRegistry.RegisterDialog<FileHistoryDialog, FileHistoryViewModel>();
        containerRegistry.RegisterDialog<FileInfoDialog, FileInfoViewModel>();
        containerRegistry.RegisterDialog<DeletedFilesDialog, DeletedFilesViewModel>();
        containerRegistry.RegisterDialog<UploadFile, UploadFileViewModel>();
        containerRegistry.RegisterDialog<InputDialog, InputViewModel>();

        containerRegistry.RegisterSingleton<ISosCommandService, SosCommandService>();
        containerRegistry.RegisterSingleton<ISosDbService, SosDbService>();

        // 正文索引编排：一轮建索引是长任务，必须单例，否则两个入口能同时跑起来
        containerRegistry.RegisterSingleton<SosTextIndexService>();
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 将 View 注入到主壳定义的 Region 中
        var regionManager = containerProvider.Resolve<IRegionManager>();
        regionManager.RegisterViewWithRegion("ContentRegion", typeof(SosView));
    }
}
