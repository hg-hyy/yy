using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElectricalModule.Services;

/// <summary>
/// 开关运行态（runtime-state.json）的**按页合并**算法。
///
/// ★ 为什么在 Services（2026-11-13 接缝收敛 第二期）：
///   合并规则是纯逻辑（两份 JSON → 一份 JSON），和"读哪个文件"无关。
///   搬出来之后 VM 只剩读盘/落盘，规则本身可单测、可被本地 API 复用。
///
/// ★★ 2026-10-28 事故（别把规则改回去）：
///   采集只覆盖**当前页**的开关，却把整个 runtime-state.json 整文件覆盖掉
///   ⇒ 离开第 7 页时写 {qf0:分闸}，到第 8 页采集到"没有分闸"就写空文件，
///   回来后 qf0 的纪录已经没了 ⇒ 前端 __applyRuntimeState 按默认合闸恢复
///   （用户报障：「qf0 分闸后切页再切回来变成合闸」）。
///   正解就是本类的规则：**按页合并** —— 本页的开关 id 用新值覆盖/删除，
///   其它页的条目原样保留。
/// </summary>
public static class ElectricalRuntimeStateStore
{
    /// <summary>
    /// 把"当前页采集到的开关运行态"合并进既有运行态。
    /// 规则：JS 通过 switchIds 报出本页所有开关 id ——
    ///   · 本页 id 有分闸记录 ⇒ 写入；没有 ⇒ 删除该 id 的旧记录（本页已复位/合闸）；
    ///   · 不在本页的 id ⇒ **原样保留**（这就是"切页丢状态"的修复点）。
    /// pressed / frTripped 属瞬态，整块替换。
    /// </summary>
    /// <param name="collectedJson">前端采集结果（含 switchIds / switches / pressed / frTripped）。</param>
    /// <param name="existingJson">既有运行态文件内容；空串或坏数据按空状态处理。</param>
    /// <param name="switchCount">合并后运行态里累计的开关条数。</param>
    /// <returns>合并后的 JSON 文本；解析失败时原样返回 <paramref name="collectedJson"/>。</returns>
    public static string Merge(string collectedJson, string? existingJson, out int switchCount)
    {
        switchCount = 0;
        try
        {
            var node = JsonNode.Parse(collectedJson) as JsonObject;
            if (node == null) return collectedJson;

            var switchIds = new List<string>();
            if (node["switchIds"] is JsonArray ids)
            {
                foreach (var it in ids)
                {
                    var id = it?.GetValue<string>() ?? "";
                    if (id.Length > 0) switchIds.Add(id);
                }
            }

            JsonObject merged = new();
            if (!string.IsNullOrWhiteSpace(existingJson))
            {
                try { merged = JsonNode.Parse(existingJson) as JsonObject ?? new JsonObject(); }
                catch { merged = new JsonObject(); }
            }

            if (merged["switches"] is not JsonObject sw) { sw = new JsonObject(); merged["switches"] = sw; }
            var fresh = node["switches"] as JsonObject ?? new JsonObject();
            foreach (var id in switchIds)
            {
                if (fresh.ContainsKey(id)) sw[id] = fresh[id]?.DeepClone();
                else sw.Remove(id);
            }
            switchCount = sw.Count;

            merged["pressed"] = node["pressed"]?.DeepClone() ?? new JsonObject();
            merged["frTripped"] = node["frTripped"]?.DeepClone() ?? new JsonObject();
            merged.Remove("switchIds");
            return merged.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        catch
        {
            return collectedJson;
        }
    }
}
