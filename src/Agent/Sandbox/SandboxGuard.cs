using System;
using System.IO;
using System.Linq;

namespace Agent.Sandbox;

/// <summary>
/// 写盘前的沙箱预检（2026-12-07，G2）。
///
/// <para><b>为什么需要它</b>：<see cref="SandboxPolicy.AllowsWrite"/> 写完之后一直**没有消费方**
/// ——策略很完整，没人调用等于没有。真正的风险不是"模型主动写 C:\Windows"，
/// 而是 <b>路径穿越</b>：`create_file` 的 `path` 支持 `分类/文件名` 写法，
/// 一个 `..\..\..\..\Windows\System32\x.dll` 就能把文件写到数据根外面去，
/// 而当前实现只做 <c>Path.Combine</c>，没有任何越界检查。</para>
///
/// <para><b>口径</b>：只做"写"的预检（读不受限，见 <see cref="SandboxPolicy.AllowsRead"/>）。
/// 拒绝时返回**给模型看的**说明——必须带可写根与放开方式，否则模型只会换个路径再试一次。</para>
/// </summary>
public static class SandboxGuard
{
    /// <summary>
    /// 检查一次写入是否在沙箱允许范围内。
    /// </summary>
    /// <param name="path">**已解析**的目标路径（绝对路径；相对路径会按当前目录解析）。</param>
    /// <param name="toolName">工具名，只用于日志/提示措辞。</param>
    /// <param name="policy">默认用 <see cref="SandboxPolicy.Current"/>；测试可注入。</param>
    /// <returns>null = 允许；否则是拒绝说明（直接作为工具返回值）。</returns>
    public static string? CheckWrite(string? path, string toolName, SandboxPolicy? policy = null)
    {
        var p = policy ?? SandboxPolicy.Current;

        // 观测模式：只记策略、不拦（用户显式关了 enforce）
        if (!p.Enforce) return null;

        if (p.AllowsWrite(path)) return null;

        var roots = p.EffectiveRoots();
        var target = SafeDisplay(path);

        return $"错误：拒绝写入 {target}（工具 {toolName}）。\n"
             + $"当前沙箱档位 {SandboxPolicy.ModeToken(p.Mode)}，可写范围只有：\n"
             + string.Join("\n", roots.Select(r => "  - " + r)) + "\n"
             + "写工作区内的文件请用「分类/文件名」形式（相对路径），不要用绝对路径或 ../ 跳出。\n"
             + $"确需放开：在 logs/sandbox.txt 里加 roots=<目录>（或 mode=danger-full-access），重启生效。";
    }

    /// <summary>把路径变成可以放进提示的形态（解析失败就原样给，别因为路径非法再抛一次）。</summary>
    private static string SafeDisplay(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "(空路径)";
        try { return Path.GetFullPath(path); }
        catch { return path!; }
    }
}
