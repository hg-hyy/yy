namespace ElectricalModule.Services;

/// <summary>
/// 画布命令批（接缝·命令面收敛 第二期）。
///
/// ★ 解决什么：同一件业务动作往往要连发 8~10 条细粒度 <c>window.*</c> 命令，
///   每条都是一次 <c>ExecuteScriptAsync</c> 往返（JS eval + IPC + 各自重绘）且 await 串行。
///   本类型把它们拼成一次往返，前端由 <c>window.canvasBatch</c> 逐条执行、逐条 try/catch。
///
/// ★ 使用边界：**只装"命令"（无返回值副作用），不装"查询"**。
///   需要读取结果的调用无法批量 —— 硬塞进来会拿到 undefined。
///
/// ★ 参数口径：每个 arg 就是一条 JS 实参。字符串会按 JSON 字符串字面量下传，
///   所以"已经是 JSON 文本"的参数（如双序列化的属性字典）会被当成**一段文本**，
///   与原来手写 <c>window.f(id, "{...}")</c> 的语义完全一致。
/// </summary>
public sealed class CanvasBatch
{
    private readonly List<Dictionary<string, object?>> _ops = new();

    /// <summary>已排队的命令条数。</summary>
    public int Count => _ops.Count;

    /// <summary>排队一条画布命令。</summary>
    public CanvasBatch Add(string fn, params object?[] args)
    {
        _ops.Add(new Dictionary<string, object?> { ["fn"] = fn, ["args"] = args });
        return this;
    }

    /// <summary>条件排队（条件不成立时原样返回，便于链式书写）。</summary>
    public CanvasBatch AddIf(bool condition, string fn, params object?[] args)
        => condition ? Add(fn, args) : this;

    /// <summary>拼成一条可下发的脚本。</summary>
    public string ToScript()
        => $"window.canvasBatch({System.Text.Json.JsonSerializer.Serialize(_ops)});";
}
