using System.Linq;
using ElectricalModule.Infrastructure;
using ElectricalModule.Services;
using ElectricalModule.ViewModels;
using ElectricalModule.Views;
using Prism.Ioc;
using Shared.Services;
using Core.Services;

namespace ElectricalModule;

public class Electrical : IModule
{
    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 服务定位：供 Window code-behind（无构造注入）通过 DialogBridges 弹非模态对话框
        ElectricalServices.Container = containerProvider;

        // ★ AI 助手本地 API（127.0.0.1:5567）：/electrical/import|generate|status|demo + Web 查看器。
        //   启动失败（端口被占 / 缺 urlacl 权限）只记日志，绝不影响模块加载。
        try
        {
            containerProvider.Resolve<ElectricalApiServer>().Start();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Electrical",
                $"电气本地 API 启动失败（不影响模块）: {ex.Message}", "warning");
        }
    }

    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        // ★ PLC 通讯服务单例：画布 VM 与 PLC 通讯面板共享同一实例（否则面板操作不影响画布）
        containerRegistry.RegisterSingleton<Services.PlcCommunicationService>();
        containerRegistry.RegisterDialog<Views.PlcCommDialog, ViewModels.PlcCommDialogViewModel>("PlcCommDialog");
        containerRegistry.RegisterDialog<Views.ElectricalAuditDialog, ViewModels.ElectricalAuditDialogViewModel>("ElectricalAuditDialog");

        containerRegistry.RegisterDialog<ManualComponentDialog, ManualComponentDialogViewModel>();
        containerRegistry.RegisterDialog<AiGenerateDialog, AiGenerateDialogViewModel>("AiGeneratePromptDialog");
        containerRegistry.RegisterDialog<AiAuditConfigDialog, AiAuditConfigDialogViewModel>("AiAuditConfigDialog");
        containerRegistry.RegisterDialog<AiCreateComponentDialog, AiCreateComponentDialogViewModel>("AiCreateComponentDialog");
        containerRegistry.RegisterDialog<ComponentPropertiesDialog, ComponentPropertiesDialogViewModel>("ComponentPropertiesDialog");
        containerRegistry.RegisterDialog<IoListConfirmDialog, IoListConfirmDialogViewModel>("IoListConfirmDialog");
        containerRegistry.RegisterDialog<DevicePropertiesDialog, DevicePropertiesDialogViewModel>("DevicePropertiesDialog");
        containerRegistry.RegisterDialog<FullDeviceTagDialog, FullDeviceTagDialogViewModel>("FullDeviceTagDialog");
        containerRegistry.RegisterDialog<SelectStructureIdentifierDialog, SelectStructureIdentifierDialogViewModel>("SelectStructureIdentifierDialog");
        containerRegistry.RegisterDialog<FunctionDefinitionDialog, FunctionDefinitionDialogViewModel>("FunctionDefinitionDialog");
        containerRegistry.RegisterDialog<PlaceConnectionPointDialog, PlaceConnectionPointDialogViewModel>("PlaceConnectionPointDialog");
        containerRegistry.RegisterDialog<FullPageNameDialog, FullPageNameDialogViewModel>("FullPageNameDialog");
        containerRegistry.RegisterDialog<ReportBlockStartPageDialog, ReportBlockStartPageDialogViewModel>("ReportBlockStartPageDialog");
        containerRegistry.RegisterDialog<RenameProjectDialog, RenameProjectDialogViewModel>("RenameProjectDialog");
        containerRegistry.RegisterDialog<CreateProjectDialog, CreateProjectDialogViewModel>("CreateProjectDialog");
        containerRegistry.RegisterDialog<ProjectPropertiesDialog, ProjectPropertiesDialogViewModel>("ProjectPropertiesDialog");
        containerRegistry.RegisterDialog<AddPageTypeDialog, AddPageTypeDialogViewModel>("AddPageTypeDialog");
        containerRegistry.RegisterDialog<PagePropertiesDialog, PagePropertiesDialogViewModel>("PagePropertiesDialog");
        containerRegistry.RegisterDialog<SelectReportTypeDialog, SelectReportTypeDialogViewModel>("SelectReportTypeDialog");
        containerRegistry.RegisterDialog<ReportSettingsDialog, ReportSettingsDialogViewModel>("ReportSettingsDialog");
        containerRegistry.RegisterDialog<PageClassificationDialog, PageClassificationDialogViewModel>("PageClassificationDialog");
        containerRegistry.RegisterDialog<GenerateReportDialog, GenerateReportDialogViewModel>("GenerateReportDialog");
        containerRegistry.RegisterDialog<TerminalStripDialog, TerminalStripDialogViewModel>("TerminalStripDialog");
        containerRegistry.RegisterDialog<PlcAssignmentDialog, PlcAssignmentDialogViewModel>("PlcAssignmentDialog");
        containerRegistry.RegisterDialog<StructureIdentifierDialog, StructureIdentifierDialogViewModel>("StructureIdentifierDialog");
        containerRegistry.RegisterDialog<FilterConfigDialog, FilterConfigDialogViewModel>("FilterConfigDialog");
        containerRegistry.RegisterDialog<SelectCadPageDialog, SelectCadPageDialogViewModel>("SelectCadPageDialog");
        containerRegistry.RegisterDialog<DesignateConnectionsDialog, DesignateConnectionsDialogViewModel>("DesignateConnectionsDialog");
        containerRegistry.RegisterDialog<ConnectionNumberingConfigDialog, ConnectionNumberingConfigDialogViewModel>("ConnectionNumberingConfigDialog");
        containerRegistry.RegisterDialog<RenumberPagesDialog, RenumberPagesDialogViewModel>("RenumberPagesDialog");
        containerRegistry.RegisterForNavigation<ElectricalDesignView, ElectricalDesignViewModel>();
        // 电气工程文件通道（资源管理器双击打开）—— 必须是单例，事件订阅才不会被 GC 剪枝
        containerRegistry.RegisterSingleton<IElectricalFileService, ElectricalFileService>();
        // ★ AI 助手本地 API 桥（单例：VM 订阅 + 弱引用宿主登记）+ HTTP 服务器（随模块启动）
        containerRegistry.RegisterSingleton<IElectricalAiBridge, ElectricalAiBridge>();
        containerRegistry.RegisterSingleton<ElectricalApiServer>();
    }
}