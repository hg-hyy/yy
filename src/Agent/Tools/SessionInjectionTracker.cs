using Microsoft.Agents.AI;
using System;
using System.Collections.Generic;

namespace Agent.Tools;

/// <summary>
/// 基于 <see cref="AgentSession.StateBag"/> 的轻量注入状态追踪器（会话级字符串状态）。
///
/// ★★★ 使用铁律（2026-10-31 定版，别再用错）：
///   <see cref="AIContext.Instructions"/> **只对本次请求生效，不会写进对话历史**。
///   所以：
///   ✅ 可以做「增量」——"上次之后**新增**了哪些用例/日志"，没新增就等于没有信息，
///      跳过完全正确（<see cref="SwapCount"/> / <see cref="Get"/> + <see cref="Set"/>）。
///   ❌ **绝不能**对 Instructions 做「内容没变就跳过注入」的指纹去重。
///      内容没变 ≠ 模型还记得。跳过注入等于从第 2 轮起把这条上下文删掉了，
///      模型只能靠上一轮自己的回复去猜，猜不到就开始编。
///      本类原先的 <c>IsSameAsLast</c> 就是这个反模式，已在 7 个 provider 里全部铲掉，
///      方法本身一并删除，防止再被拿来"省 token"。
/// </summary>
public static class SessionInjectionTracker
{
    // ── 用一个 Dictionary<string,string> 作为单一 StateBag entry ─────────
    // 这样只占用一个 slot，且完全规避 T : class 约束。
    private const string BagKey = "__sij_tracker__";

    private static Dictionary<string, string> GetOrCreate(AgentSession? session)
    {
        if (session is null) return new();
        var d = session.StateBag.GetValue<Dictionary<string, string>>(BagKey);
        if (d is null)
        {
            d = new Dictionary<string, string>(StringComparer.Ordinal);
            session.StateBag.SetValue(BagKey, d);
        }
        return d;
    }

    // ── 列表差量计数 
    /// <summary>
    /// 返回上次记录的计数，并将计数更新为 <paramref name="currentCount"/>。
    /// 用于"只发新增项"：<c>items.Skip(上次计数)</c>。
    /// </summary>
    public static int SwapCount(
        AgentSession? session, string scope, int currentCount)
    {
        if (session is null) return 0;
        var d = GetOrCreate(session);
        var key = "cnt_" + scope;
        int last = d.TryGetValue(key, out var s) && int.TryParse(s, out int n) ? n : 0;
        d[key] = currentCount.ToString();
        return last;
    }

    // ── 通用键值（增量注入用）────────────────────────────────────────────
    /// <summary>
    /// 读取一个与本次会话绑定的字符串状态（如"上次注入到第几条日志"）。
    /// 用途：把"全量重注入"改成"只注入上次之后的新增部分"。
    /// </summary>
    public static string? Get(AgentSession? session, string key)
    {
        if (session is null) return null;
        var d = GetOrCreate(session);
        return d.TryGetValue("kv_" + key, out var v) ? v : null;
    }

    /// <summary>写入会话级字符串状态；传 null 表示清除（下次会当作"没有历史"处理）。</summary>
    public static void Set(AgentSession? session, string key, string? value)
    {
        if (session is null) return;
        var d = GetOrCreate(session);
        if (value is null) d.Remove("kv_" + key);
        else d["kv_" + key] = value;
    }
}
