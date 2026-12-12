namespace Core.Enums;

/// <summary>工作模式与 SOP 提示词文件的映射（Agent 与 ChatPanel 共用一份）。</summary>
public static class ChatModeExtensions
{
    /// <summary>PromptService 的提示词 key（对应 PromptTemplates 下的 prompt_{key}.txt）。</summary>
    public static string PromptKey(this ChatMode mode) => mode switch
    {
        ChatMode.Chat => "chat",
        ChatMode.Control => "control",
        _ => "role"
    };
}
