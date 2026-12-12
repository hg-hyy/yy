using System;
using System.Collections.Generic;
using System.Linq;

namespace Agent.Middlewares;

/// <summary>
/// 技能调用的名字校验（2026-12-11）。
///
/// <para><b>为什么要有它</b>：模型想"跑个脚本写文件"却不知道技能名时，会**直接编**一个。
/// 实测连续出现 <c>run_skill_script(skillName=dummy)</c>、<c>(skillName=doctor, scriptName=run_shell)</c>
/// —— 全是不存在的名字。每次都要用户点一次审批，然后必然失败，再点一次。
/// 提示词里写"禁止占位符"只能降低概率，拦不住。</para>
///
/// <para><b>做法</b>：技能清单本来就每轮注入（<see cref="Providers.SkillLibraryContextProvider"/>），
/// 这里把它缓存一份，在**执行前**校验 <c>skillName</c>：
/// 不存在就直接返回可读的错误（含可用清单），**不进审批、不执行**。
/// 于是"编名字"的代价从"一次审批 + 一次往返"降到"一条错误消息"。</para>
/// </summary>
internal static class SkillCallGuard
{
    /// <summary>可用技能名（由 SkillLibraryContextProvider 每轮刷新）。</summary>
    private static volatile string[] _names = Array.Empty<string>();

    public static void Publish(IEnumerable<string> names)
        => _names = names.Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static IReadOnlyList<string> Names => _names;

    /// <summary>本进程内"已经 load_skill 过"的技能名。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _loaded =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>记一次 load_skill（模型看过清单之后才允许跑脚本）。</summary>
    public static void NoteLoaded(string? skillName)
    {
        var name = (skillName ?? "").Trim();
        if (name.Length > 0) _loaded[name] = 1;
    }

    /// <summary>
    /// 硬门槛：**没 load_skill 过的技能名，一律不许 run_skill_script**。
    ///
    /// <para>为什么用这条而不是"比对已安装清单"：清单由 <c>SkillLibraryContextProvider</c> 每轮注入，
    /// 但那条链路依赖 provider 真的跑了、且 <c>ScanInstalled</c> 认得这些目录。
    /// 实测出现过清单为空、而技能工具照旧挂载的情况 —— 那时按名字比对等于不设防。
    /// "先 load_skill 再跑脚本"不依赖任何清单：没看过就不可能知道脚本名，调用必然是猜的。</para>
    /// </summary>
    public static bool WasLoaded(string? skillName)
        => !string.IsNullOrWhiteSpace(skillName) && _loaded.ContainsKey(skillName!.Trim());

    /// <summary>
    /// 校验一次 <c>run_skill_script</c> 的 skillName。
    /// 返回 null 表示放行；否则返回给模型看的拒绝文本。
    /// </summary>
    /// <param name="skillName">模型给的技能名（可能是占位符）。</param>
    /// <param name="scriptName">模型给的脚本名，仅用于措辞。</param>
    public static string? Check(string? skillName, string? scriptName)
    {
        // ① 硬门槛：没 load_skill 过 → 直接拒（不看清单，见 WasLoaded 的说明）
        if (!WasLoaded(skillName))
        {
            var hint = string.IsNullOrWhiteSpace(skillName)
                ? "没给 skillName"
                : $"`{skillName.Trim()}` 没有 load_skill 过";
            return $"[调用未执行] {hint}，所以本次 run_skill_script 不执行（也没弹审批）。\n"
                   + "顺序必须是：load_skill(技能名) 看说明与 scripts 清单 → 再 run_skill_script(技能名, 脚本名)。\n"
                   + "技能名不要猜（dummy / doctor / xxx 这类占位符必然失败）。";
        }

        var names = _names;
        if (names.Length == 0) return null;   // 清单还没注入：不拦，交给工具自己报错

        var name = (skillName ?? "").Trim();
        if (name.Length == 0)
            return Reject("没给 skillName", scriptName, names);

        if (names.Contains(name, StringComparer.OrdinalIgnoreCase)) return null;

        // 占位符单独点名：这类名字 100% 是猜的，措辞要更硬
        var placeholder = name.Equals("dummy", StringComparison.OrdinalIgnoreCase)
                          || name.Equals("none", StringComparison.OrdinalIgnoreCase)
                          || name.Equals("example", StringComparison.OrdinalIgnoreCase)
                          || name.Equals("placeholder", StringComparison.OrdinalIgnoreCase)
                          || name.Equals("test", StringComparison.OrdinalIgnoreCase);
        return Reject(placeholder ? $"`{name}` 是占位符，不是技能名" : $"没有名为 `{name}` 的技能",
            scriptName, names);
    }

    private static string Reject(string reason, string? scriptName, IReadOnlyList<string> names)
    {
        var sample = string.Join("、", names.Take(12));
        if (names.Count > 12) sample += $" 等 {names.Count} 个";
        var wanted = string.IsNullOrWhiteSpace(scriptName) ? "" : $"（你给的 scriptName=`{scriptName}` 一并作废）";

        return $"[调用未执行] {reason}{wanted}。\n"
               + $"run_skill_script 的 skillName 只能取自已安装技能：{sample}。\n"
               + "要看某个技能的完整说明与脚本清单，先调 load_skill(name)。\n"
               + "**不要重复同一个名字** —— 名字不存在时重试只会再失败一次，"
               + "还会让用户白点一次审批。做不了就如实说明卡点。";
    }
}
