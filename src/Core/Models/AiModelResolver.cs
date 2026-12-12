using Core.Enums;

namespace Core.Models;

/// <summary>
/// AI 模型按任务类型（<see cref="AiTaskType"/>）解析的单一真源。
/// 解析优先级：
///   1. 同类型且 IsActive == true 的模型（每个类型有且仅有一个，见 NormalizeActiveModels）
///   2. 同类型且命中 LastModelName 的模型（同类型内「上次用的」优先于字典序，保持粘性）
///   3. 同类型的首个模型（用户配了类型但忘了激活）
///   4. LastModelName 命中的模型（跨类型回退：老配置的单模型就在这一级被解析到）
///   5. 字典中的首个模型
///   6. 都没有 → null（调用方决定抛异常还是降级）
/// 第 2 级保证「单模型老配置」升级后行为不变（老配置里所有模型同类型且未激活，
/// LastModelName 即用户上次的选择）；第 4/5 级兜底保证任何配置下都能解析出模型。
/// </summary>
public static class AiModelResolver
{
    /// <summary>
    /// 按任务类型解析激活模型；解析不到该类型时逐级回退，绝不返回 null 以外的意外模型。
    /// </summary>
    /// <param name="models">配置名字典（key = 配置名，value = 模型）</param>
    /// <param name="type">任务类型</param>
    /// <param name="lastModelName">全局默认配置名（可为空）</param>
    public static AiModel? Resolve(IDictionary<string, AiModel> models, AiTaskType type, string? lastModelName = null)
    {
        if (models == null || models.Count == 0) return null;

        // 1. 同类型激活（Dictionary 遍历按插入序，多个激活时取靠前的——不变量见 NormalizeActiveModels）
        foreach (var kv in models)
            if (kv.Value.TaskType == type && kv.Value.IsActive)
                return kv.Value;

        // 2. 同类型且命中 LastModelName（粘性：同类型内优先用上次选择的）
        if (!string.IsNullOrEmpty(lastModelName) &&
            models.TryGetValue(lastModelName, out var lastOfType) &&
            lastOfType != null && lastOfType.TaskType == type)
            return lastOfType;

        // 3. 同类型首个
        foreach (var kv in models)
            if (kv.Value.TaskType == type)
                return kv.Value;

        // 4. 跨类型回退：LastModelName（老配置的单模型就在这一级被解析到）
        if (!string.IsNullOrEmpty(lastModelName) &&
            models.TryGetValue(lastModelName, out var last) && last != null)
            return last;

        // 5. 首个
        foreach (var kv in models)
            return kv.Value;

        return null;
    }

    /// <summary>
    /// 归一化「每个任务类型最多一个激活模型」：同类型多个激活时保留靠前的一个，其余关闭。
    /// 用于清除历史配置的多激活残留（老版本没有单激活约束时可能留下）。
    /// </summary>
    public static void NormalizeActiveModels(IDictionary<string, AiModel> models)
    {
        if (models == null) return;

        var seen = new HashSet<AiTaskType>();
        foreach (var kv in models)
        {
            if (!kv.Value.IsActive) continue;
            if (!seen.Add(kv.Value.TaskType))
                kv.Value.IsActive = false;
        }
    }

    /// <summary>
    /// 把指定配置激活为某任务类型的唯一模型（同类型互斥）。
    /// 目标不存在时仅执行同类型互斥，不抛异常（防御调用方竞态）。
    /// </summary>
    public static void Activate(IDictionary<string, AiModel> models, string configName, AiTaskType type)
    {
        if (models == null) return;

        foreach (var kv in models)
        {
            if (kv.Value.TaskType == type && kv.Key != configName)
                kv.Value.IsActive = false;
        }

        if (models.TryGetValue(configName, out var target) && target != null)
        {
            // 调用方显式把它用于该类型（如对话面板里选了一个 General 模型当对话模型）
            target.TaskType = type;
            target.IsActive = true;
        }
    }
}
