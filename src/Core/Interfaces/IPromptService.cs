namespace Core.Interfaces;

public interface IPromptService
{
    string GetPrompt(string type, string subTask = null);
    void ReloadPrompt();
    void UpdatePrompt(string type, string newContent);
    string LoadOrCreatePrompt(string type);

    void ResetAll();
    void ResetToDefault(string type); // 新增：重置为默认
}
