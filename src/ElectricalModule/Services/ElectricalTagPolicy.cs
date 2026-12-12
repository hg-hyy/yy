using Core.Models;

namespace ElectricalModule.Services;

/// <summary>
/// 设备位号（标识符）生成规则。
///
/// ★ 为什么在 Services（2026-11-13 接缝收敛 第二期）：
///   这是纯规则（给一批已有位号 → 算下一个可用位号），和 UI 弹窗、画布都无关。
///   留在 VM 里既无法单测，也无法被报表/导入链路复用。
/// </summary>
public static class ElectricalTagPolicy
{
    /// <summary>
    /// 生成下一个不重号的设备代号：按工业标识字母在现有设备库中查重，取**最小可用编号**。
    /// 例：已有 -X1 / -X2 → 下一个 -X3；已有 -X1 / -X3 → 下一个 -X2（补空号，不是 max+1）。
    /// </summary>
    /// <param name="letter">标识字母（K / X / W / M…），大小写不敏感。</param>
    /// <param name="definitions">设备库已定义项；null 视为空库。</param>
    public static string NextDeviceTag(string letter, IEnumerable<DeviceDefinitionModel>? definitions)
    {
        var used = new HashSet<int>();
        if (definitions != null)
        {
            foreach (var d in definitions)
            {
                if (!string.Equals(d.IdentifierLetter, letter, StringComparison.OrdinalIgnoreCase)) continue;
                var tail = d.DisplayTag?.TrimStart('-') ?? "";
                if (tail.Length > letter.Length && int.TryParse(tail.Substring(letter.Length), out var n))
                    used.Add(n);
            }
        }
        var idx = 1;
        while (used.Contains(idx)) idx++;
        return $"-{letter}{idx}";
    }
}
