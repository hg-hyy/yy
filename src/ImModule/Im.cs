using ImModule.ViewModels;
using ImModule.Views;
using Prism.Ioc;
using Prism.Modularity;

namespace ImModule;

/// <summary>
/// 企微机器人观察面板模块（2026-12-10，P4b）。
///
/// <para><b>只注册导航、不注入区域</b>：<c>RegisterViewWithRegion</c> 会在启动时就把面板塞进
/// 区域、盖掉默认内容；而这块面板是"想看的时侯点一下"的工具，不该抢占首屏。
/// 入口在「视图」菜单 → 企微机器人（<c>NavigateOrCollapse("WeComView")</c>）。</para>
/// </summary>
public class Im : IModule
{
    public void RegisterTypes(IContainerRegistry containerRegistry)
    {
        containerRegistry.RegisterForNavigation<WeComView, WeComViewModel>("WeComView");
    }

    public void OnInitialized(IContainerProvider containerProvider)
    {
        // 无需启动逻辑：数据在 ViewModel 激活时按需读取
    }
}
