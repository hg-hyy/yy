using Prism.Ioc;

namespace ElectricalModule.Infrastructure;

/// <summary>
/// 模块级服务定位：Prism 模块初始化时由 <see cref="Electrical.OnInitialized"/> 注入容器。
/// 供 Window code-behind（无构造注入能力）等非 VM 场景解析对话框服务。
/// </summary>
public static class ElectricalServices
{
    /// <summary>Prism 容器提供者（模块 OnInitialized 时赋值）。</summary>
    public static IContainerProvider? Container { get; set; }

    /// <summary>解析对话框服务；未初始化时返回 null。</summary>
    public static IDialogService? ResolveDialogService() =>
        Container?.Resolve<IDialogService>();
}
