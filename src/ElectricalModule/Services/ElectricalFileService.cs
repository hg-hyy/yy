using System.IO;
using System.Text.Json;
using Core.Events;
using Prism.Events;
using Prism.Navigation.Regions;
using Shared.Services;
using Core.Services;

namespace ElectricalModule.Services;

/// <summary>电气工程文件打开载荷：Json = 文件原文（工程文档或裸 cells 导出）。</summary>
public sealed record ElectricalFilePayload(string Json, string Title, string FilePath);

public interface IElectricalFileService
{
    /// <summary>工作区视图名（区域导航用）。</summary>
    const string DesignViewName = "ElectricalDesignView";

    /// <summary>资源管理器双击电气工程文件后触发，由电气设计工作台 VM 订阅加载。</summary>
    event EventHandler<ElectricalFilePayload>? ElectricalFileRequested;

    /// <summary>
    /// 读取并校验电气工程文件（须含 graphData 的工程文档，或含 cells 的裸导出），
    /// 成功后触发 <see cref="ElectricalFileRequested"/>。
    /// </summary>
    bool OpenElectricalFile(string path);
}

/// <summary>
/// 电气工程文件通道（单例）：订阅资源管理器的 <see cref="OpenElectricalFileEvent"/>，
/// 补导航到电气设计工作台并校验/分发文件。
/// ★ Prism 事件订阅必须挂在单例服务上 —— 挂模块实例会被 EventAggregator 的弱引用
///   订阅 GC 剪枝（MindModule 第 24 轮教训：「发布了但没人收到」）。
/// </summary>
public sealed class ElectricalFileService : IElectricalFileService
{
    private readonly IEventAggregator _ea;
    private readonly IRegionManager _regionManager;

    public event EventHandler<ElectricalFilePayload>? ElectricalFileRequested;

    public ElectricalFileService(IEventAggregator ea, IRegionManager regionManager)
    {
        _ea = ea;
        _regionManager = regionManager;

        // 本服务是单例，订阅不会被 GC 剪枝
        _ea.GetEvent<OpenElectricalFileEvent>().Subscribe(OnOpenElectricalFile);
    }

    public bool OpenElectricalFile(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return false;

            // 必须是电气图纸：工程文档（graphData）、X6 裸导出（cells）或语义拓扑（nodes/edges），
            // 避免把无关 json 灌进画布
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("graphData", out _)
                && !root.TryGetProperty("cells", out _)
                && !root.TryGetProperty("nodes", out _))
                return false;

            // 标题优先取 metadata.title（工程文档为 camelCase），否则用文件名
            var title = root.TryGetProperty("metadata", out var md) &&
                        md.TryGetProperty("title", out var t) &&
                        t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? Path.GetFileName(path)
                : Path.GetFileName(path);

            ElectricalFileRequested?.Invoke(this, new ElectricalFilePayload(text, title, path));
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesign", $"打开电气工程文件失败: {ex.Message}", "warning");
            return false;
        }
    }

    private void OnOpenElectricalFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            OnUi(() =>
            {
                LogService.Instance.AddLog("ElectricalDesign", $"收到 OpenElectricalFileEvent: {path}", "info");
                // OnOpen（资源管理器）总是先导航再 Publish；仅当工作台不是活动视图时补导航
                bool active = false;
                try
                {
                    active = _regionManager.Regions["ContentRegion"].ActiveViews
                        .Any(v => v.GetType().Name == "ElectricalDesignView");
                }
                catch { /* 区域未就绪则照常导航 */ }
                if (!active) _regionManager.RequestNavigate("ContentRegion", IElectricalFileService.DesignViewName);
                if (!OpenElectricalFile(path))
                    LogService.Instance.AddLog("ElectricalDesign",
                        $"电气工程文件读取/校验失败（须为含 graphData / cells / nodes 的 .elec.json/.json/.elec）: {path}", "warning");
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ElectricalDesign", $"处理 OpenElectricalFileEvent 异常: {ex}", "error");
        }
    }

    private static void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }
}
