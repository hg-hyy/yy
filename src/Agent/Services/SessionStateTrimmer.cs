using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agent.Services;

/// <summary>
/// 会话导出裁剪：剥掉「可由历史重建的派生状态」（审计 C3，2026-11-15）。
///
/// <para><b>要解决的问题</b>：<c>CompactionProvider</c> 每轮把 <c>messageIndex.Groups</c>
/// 整份写回 <c>session.StateBag["&lt;策略名&gt;"]</c>（见框架
/// <c>Microsoft.Agents.AI/Compaction/CompactionProvider.cs</c> 的 <c>InvokingCoreAsync</c> 末尾），
/// 而 <c>State.MessageGroups</c> 的元素是**全部消息原文**。于是会话导出 JSON 里同时存在
/// 「历史表里的全部消息」和「压缩索引里的全部消息」两份等价数据；且索引是逐轮 append 的，
/// 同一批消息被反复写进会话头 ⇒ 会话文件随时间平方级膨胀，恢复会话时又要整份解析。</para>
///
/// <para><b>为什么剥掉是安全的</b>：索引是**派生状态**。恢复会话后
/// <c>CompactionProvider</c> 看到 <c>state.MessageGroups.Count == 0</c> 会走
/// <c>CompactionMessageIndex.Create(messageList)</c> 从真实历史重建，
/// 等价不变式「压缩只看得到历史 + 本轮新消息」仍然成立。剥离只省掉一次冗余存档，
/// 不改变任何一轮实际发给模型的消息集合。</para>
///
/// <para><b>边界</b>：本类只做纯 JSON 变换，不碰 Session 对象、不抛异常——
/// 裁剪失败一律返回原文（宁可文件大，绝不能因为裁剪把会话弄丢）。</para>
/// </summary>
internal static class SessionStateTrimmer
{
    /// <summary>压缩索引里承载「全部消息原文」的属性名（框架 <c>CompactionProvider.State</c> 的 JsonPropertyName）。</summary>
    internal const string MessageGroupsProperty = "messagegroups";

    /// <summary>会话根对象上 StateBag 的属性名（框架 <c>AgentSession.StateBag</c> 的 JsonPropertyName）。</summary>
    internal const string StateBagProperty = "stateBag";

    /// <summary>裁剪结果：<paramref name="Json"/> 为可落盘文本，<paramref name="RemovedKeys"/> 为被整条剥离的 StateBag 键。</summary>
    internal readonly record struct Result(string Json, IReadOnlyList<string> RemovedKeys, int StrippedGroups)
    {
        public bool Changed => StrippedGroups > 0 || RemovedKeys.Count > 0;
    }

    private static Result Unchanged(string json) => new(json, Array.Empty<string>(), 0);

    /// <summary>裁剪一次会话导出（<see cref="Microsoft.Agents.AI.AIAgent.SerializeSessionAsync"/> 的产物）。</summary>
    internal static Result Trim(JsonElement serializedSession)
    {
        // JsonElement 可能来自已释放的文档，取 RawText 是最稳的桥接方式（只读一次）。
        return serializedSession.ValueKind == JsonValueKind.Object
            ? Trim(serializedSession.GetRawText())
            : Unchanged(serializedSession.GetRawText());
    }

    /// <summary>裁剪一段会话 JSON 文本。</summary>
    internal static Result Trim(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Unchanged(json ?? string.Empty);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return Unchanged(json);
        }

        if (root is not JsonObject rootObject) return Unchanged(json);

        var removed = new List<string>();

        // ① 递归摘掉所有 messagegroups（框架只此一种压缩索引形状；用递归是为了
        //    不依赖 stateBag 的具体嵌套层级——将来框架把 state 再包一层也不用改这里）。
        int strippedGroups = StripMessageGroups(rootObject);

        // ② 若某个 StateBag 条目被摘成空对象，说明它是纯派生状态，整条删掉，
        //    让 Provider 下次 GetOrInitializeState 走全新初始化。
        if (rootObject[StateBagProperty] is JsonObject bag)
        {
            foreach (var key in bag.Select(kv => kv.Key).ToList())
            {
                if (bag[key] is JsonObject entry && entry.Count == 0)
                {
                    bag.Remove(key);
                    removed.Add(key);
                }
            }
        }

        // ★ 判「有没有改动」必须两个都看：条目只是变瘦（还留着别的字段）时
        //   RemovedKeys 是空的，只判它会静默跳过 ToJsonString ⇒ 白改一场。
        if (strippedGroups == 0 && removed.Count == 0) return Unchanged(json);

        try
        {
            return new Result(rootObject.ToJsonString(), removed, strippedGroups);
        }
        catch (Exception)
        {
            // 极端情况（循环引用等）不允许影响落盘：退回原文。
            return Unchanged(json);
        }
    }

    /// <summary>递归摘除 <c>messagegroups</c> 属性，返回摘除个数。</summary>
    private static int StripMessageGroups(JsonNode? node)
    {
        var count = 0;
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (string.Equals(key, MessageGroupsProperty, StringComparison.OrdinalIgnoreCase))
                    {
                        obj.Remove(key);
                        count++;
                        continue;
                    }

                    count += StripMessageGroups(obj[key]);
                }

                break;

            case JsonArray array:
                foreach (var item in array) count += StripMessageGroups(item);
                break;
        }

        return count;
    }
}
