using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ElectricalModule.Services;

/// <summary>
/// 关联参考（EPLAN 交叉引用）写回器 —— 把前端算出的引用索引落到**图纸 JSON**。
///
/// ★ 为什么在 Services（2026-11-13 接缝收敛 第二期）：
///   这是纯字符串 → 字符串的业务变换（不碰画布、不碰 WPF、不碰 VM 状态），
///   留在 VM 里既无法单测，也无法被导出/报表复用。
///   前端的 <c>computeProjectCrossRefs</c> 只负责"算"，本类只负责"写"，职责不重叠。
/// </summary>
public static class ElectricalCrossRefService
{
/// <summary>
/// 把前端算出的关联参考写进一页的 JsonContent。
///   refs = { [cellId]: { kind: "interruption"|"device", ref: "/3.2 /5.1" } }
///   interruption → attrs.ref.text；device → attrs.xref.text
/// 返回改写后的 JSON 字符串（无改动时原样返回入参，便于调用方判等）。
/// </summary>
public static string ApplyRefsToPageJson(string json, JsonElement refs)
{
    if (string.IsNullOrWhiteSpace(json)) return json;
    JsonNode? root;
    try { root = JsonNode.Parse(json); } catch { return json; }
    if (root is not JsonObject rootObj) return json;
    if (rootObj["cells"] is not JsonArray cells) return json;

    var changed = false;
    foreach (var cellNode in cells)
    {
        if (cellNode is not JsonObject cell) continue;
        var id = cell["id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id)) continue;
        if (!refs.TryGetProperty(id, out var info)) continue;
        if (info.ValueKind != JsonValueKind.Object) continue;

        var refText = info.TryGetProperty("ref", out var rEl) ? (rEl.GetString() ?? "") : "";
        if (string.IsNullOrEmpty(refText)) continue;
        var kind = info.TryGetProperty("kind", out var kEl) ? (kEl.GetString() ?? "device") : "device";
        var selector = kind.Equals("interruption", StringComparison.OrdinalIgnoreCase) ? "ref" : "xref";

        if (cell["attrs"] is not JsonObject attrs)
        {
            attrs = new JsonObject();
            cell["attrs"] = attrs;
        }
        if (attrs[selector] is JsonObject curObj)
        {
            if (curObj["text"]?.GetValue<string>() == refText) continue;
            curObj["text"] = refText;
        }
        else
        {
            attrs[selector] = new JsonObject { ["text"] = refText };
        }
        changed = true;
    }

    if (!changed) return json;
    return rootObj.ToJsonString(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
}
