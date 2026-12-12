using Core.Services;
using System.Runtime.CompilerServices;
using Core.Models;
using ProtocolKit;

namespace Shared.Services;

/// <summary>
/// 把 ProtocolKit 描述子的图标/配色接到 Core 的协议节点外观钩子上。
/// 这里不按协议名做任何列举，所以新增协议不用改本文件。
/// </summary>
internal static class ProtocolVisualBootstrap
{
    // CA2255：这里确实是"高级启动装配"——Core 不能引用 ProtocolKit，只能在 Shared 这一层把描述子接上去。
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize() => ProtocolNodeVisuals.Resolver = key =>
    {
        var d = ProtocolRegistry.Find(key)?.Descriptor;
        return d == null ? default : (d.Icon, d.Color);
    };
}
