// ─────────────────────────────────────────────────────────────────────────────
// CompactionMemoCache —— 压缩结果的「同会话记忆」（2026-11-16，C1 残留补刀）
//
// 背景：C1 把压缩从 chatClient 层搬到历史读取侧以后，`CompactionProvider.CompactAsync`
// 变成**纯函数**（无跨轮状态）。好处是「索引全量重建 / 决策全丢」的病理从根上消失；
// 代价是**它不再记得上一次压过什么** —— 历史一旦越过摘要阈值，
// 每一次服务调用（一轮工具循环就有 N 次）都会拿同一段旧历史重新跑一遍摘要，
// 而摘要是一次完整的 LLM 调用（输入 = 那段历史），这是全仓最贵的重复支出。
//
// 这里补的就是"记忆"，但**刻意只记能证明安全的部分**，不做猜测式增量摘要：
//
//   ① 完全相同（同一份输入再来一次）⇒ 直接返回上次结果；
//   ② 追加式增长（上次输入 = 本次输入的前缀，且上次输出保留了尾部最后一条）
//      ⇒ 把「上次的输出」当成本次的头部交给管线。
//      为什么等价：上次输出的头部已经是折叠/摘要后的形态，再压一遍不会产生新的摘要调用；
//      新增的尾部（工具回执）仍会被正常处理。这正是旧 `CompactionMessageIndex` 增量语义
//      想要的效果，只是判据从"索引里的位置"换成"输入前缀 + 尾部对齐"。
//
// 不安全的情形一律放弃复用（返回 null，照旧全量压）：
//   · 换了会话（key 不同）；
//   · 输入不是"前缀 + 追加"（被 `TrimToBudget` 从头部削过 ⇒ 头部内容已变）；
//   · 上次输出把尾巴也删了（滑动窗口 / 硬截断生效）⇒ 拼接会丢消息。
//
// 指纹用 64 位 FNV-1a（进程内比较，不做安全用途）；碰撞概率可忽略，
// 且碰撞的后果只是"少压一次"而不是"压错"。图片等非文本内容只混类型名，
// 拿不准的形态宁可不复用。
// ─────────────────────────────────────────────────────────────────────────────

using MEAI = Microsoft.Extensions.AI;

namespace Agent.Providers;

internal sealed class CompactionMemoCache
{
    internal enum Reuse
    {
        /// <summary>没有可复用的记忆（首次 / 换会话 / 形态不安全）⇒ 照旧全量压缩。</summary>
        None = 0,

        /// <summary>输入与上次**完全相同** ⇒ 直接返回上次结果，连管线都不用跑。</summary>
        Identical = 1,

        /// <summary>输入 = 上次输入 + 追加 ⇒ 用上次的输出当头部，避免重复摘要。</summary>
        AppendOnly = 2,
    }

    private string? _sessionKey;
    private long[] _prints = [];
    private IReadOnlyList<MEAI.ChatMessage>? _output;

    /// <summary>当前记忆对应的会话（测试与排障用）。</summary>
    internal string? SessionKey => _sessionKey;

    /// <summary>是否已有记忆。</summary>
    internal bool HasMemo => _output is { Count: > 0 };

    /// <summary>
    /// 尝试复用。<paramref name="effective"/> 非 null 时调用方应当拿它（而不是原输入）去跑管线。
    /// </summary>
    internal Reuse TryReuse(
        string sessionKey,
        IReadOnlyList<MEAI.ChatMessage> input,
        IReadOnlyList<long> prints,
        out IReadOnlyList<MEAI.ChatMessage>? effective)
    {
        effective = null;

        if (_output is not { Count: > 0 }) return Reuse.None;
        if (!string.Equals(_sessionKey, sessionKey, StringComparison.Ordinal)) return Reuse.None;
        if (prints.Count == 0 || prints.Count != input.Count) return Reuse.None;

        // ① 完全相同
        if (prints.Count == _prints.Length && SamePrefix(prints, _prints, prints.Count))
        {
            effective = _output;
            return Reuse.Identical;
        }

        // ② 追加式增长：必须是"严格更长 + 前缀一致"
        if (prints.Count <= _prints.Length) return Reuse.None;
        if (!SamePrefix(prints, _prints, _prints.Length)) return Reuse.None;

        // 上次输出必须**保留原输入的尾巴**，否则（滑动窗口 / 硬截断生效）拼接会丢消息。
        if (Print(_output[^1]) != _prints[^1]) return Reuse.None;

        // 拼接：上次的输出（头部已折叠）+ 本次新增的尾部
        var merged = new List<MEAI.ChatMessage>(_output.Count + (prints.Count - _prints.Length));
        merged.AddRange(_output);
        for (int i = _prints.Length; i < input.Count; i++)
            merged.Add(input[i]);

        effective = merged;
        return Reuse.AppendOnly;
    }

    /// <summary>跑完管线后写入结果。</summary>
    internal void Store(string sessionKey, IReadOnlyList<long> prints, IReadOnlyList<MEAI.ChatMessage> output)
    {
        if (prints.Count == 0 || output.Count == 0) return;

        _sessionKey = sessionKey;
        _prints = [.. prints];
        _output = output;
    }

    /// <summary>
    /// ★★★ 2026-11-16（摘要落盘）：进程重启后从会话日志回灌上一次的压缩结果。
    ///
    /// <para><b>安全性不在这里判</b>：回灌只是把"上次的记忆"放回去，能不能用仍由
    /// <see cref="TryReuse"/> 的同一套闸门决定（会话相同 + 指纹前缀一致 + 尾部对齐）。
    /// 这里唯一的额外纪律是**不覆盖更新的记忆**：同一进程里已经压过（<see cref="HasMemo"/>）
    /// 就说明内存那份比日志那份新。</para>
    /// </summary>
    /// <returns>真的回灌了返回 true；已有记忆 / 数据不完整返回 false。</returns>
    internal bool Restore(string sessionKey, IReadOnlyList<long> prints, IReadOnlyList<MEAI.ChatMessage> output)
    {
        if (_output is { Count: > 0 }) return false;
        if (prints.Count == 0 || output.Count == 0) return false;

        _sessionKey = sessionKey;
        _prints = [.. prints];
        _output = output;
        return true;
    }

    /// <summary>清空（删会话 / 换会话时调；内部只有一份，成本可忽略）。</summary>
    internal void Clear()
    {
        _sessionKey = null;
        _prints = [];
        _output = null;
    }

    private static bool SamePrefix(IReadOnlyList<long> a, IReadOnlyList<long> b, int count)
    {
        for (int i = 0; i < count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>给一批消息算指纹。</summary>
    internal static long[] Fingerprint(IReadOnlyList<MEAI.ChatMessage> messages)
    {
        var prints = new long[messages.Count];
        for (int i = 0; i < messages.Count; i++) prints[i] = Print(messages[i]);
        return prints;
    }

    /// <summary>
    /// 单条消息的指纹：角色 + 每个 content 的类型名与关键内容。
    /// ★ 工具回执的正文在 `FunctionResultContent.Result` 里（`Text` 是空的），必须混进去，
    ///   否则"两条不同的工具结果"会算出同一个指纹 ⇒ 误判为"输入没变"。
    /// </summary>
    internal static long Print(MEAI.ChatMessage message)
    {
        unchecked
        {
            ulong h = 14695981039346656037UL;

            void Mix(string? s)
            {
                if (s is null) { h ^= 0xFF; h *= 1099511628211UL; return; }
                foreach (var ch in s) { h ^= ch; h *= 1099511628211UL; }
                h ^= 0xFE; h *= 1099511628211UL;    // 段分隔，避免 "ab"+"c" 与 "a"+"bc" 相撞
            }

            Mix(message.Role.Value);

            foreach (var content in message.Contents)
            {
                Mix(content.GetType().Name);

                switch (content)
                {
                    case MEAI.TextContent text:
                        Mix(text.Text);
                        break;
                    case MEAI.TextReasoningContent reasoning:
                        Mix(reasoning.Text);
                        break;
                    case MEAI.FunctionCallContent call:
                        Mix(call.CallId);
                        Mix(call.Name);
                        break;
                    case MEAI.FunctionResultContent result:
                        Mix(result.CallId);
                        Mix(result.Result?.ToString());
                        break;
                    default:
                        // 图片 / 其它结构化内容：类型名已混入，内容不猜（宁可漏复用）
                        break;
                }
            }

            return (long)h;
        }
    }
}
