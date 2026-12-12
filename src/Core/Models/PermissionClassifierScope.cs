namespace Core.Models;

/// <summary>
/// 权限分类器的**作用范围**（2026-12-08，B1 收尾）。
///
/// <para><b>为什么不是"开 / 关"两档</b>：分类器判 <c>Allow</c> 的效果是**跳过人工审批**。
/// 全量打开时，一次误判就等于"写盘/执行被静默放行"——代价是不可逆的；
/// 而只读动作本来就没什么可失去的（误判最多是少弹一次窗）。
/// 所以默认只在**高危动作**（写盘 / 执行 / 外发 / 不可逆）上启用：
/// 即使它偶发判错，代价也只是一次多余的弹窗，绝不会静默放行。</para>
/// </summary>
public enum PermissionClassifierScope
{
    /// <summary>不启用（默认）。审批行为与引入分类器之前逐字一致。</summary>
    Off = 0,

    /// <summary>
    /// 只对**高危动作**启用（推荐）。判据见
    /// <c>ToolAccessPolicy.IsHighRiskAction</c>：写盘 / 执行命令与脚本 / 凭据外发 / 不可逆。
    /// 只读工具根本不进分类器 —— 它们维持"按原审批路径走"的现状。
    /// </summary>
    HighRisk = 1,

    /// <summary>对所有 Explicit 档工具启用（含只读）。慎用：只读误判只是少弹一次窗，但写盘误判代价大。</summary>
    All = 2,
}
