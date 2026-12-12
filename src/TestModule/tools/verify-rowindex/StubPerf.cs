// 依赖 stub：PlaywrightTools 仅在菜单抓取路径用 IPerfTestService，本 harness 不走该路径
using Core.Interfaces;
using Core.Models;

sealed class StubPerf : IPerfTestService
{
    public Task<List<MenuItem>> FetchMenuItemAsync(object page, CancellationToken ct = default) => throw new NotImplementedException();
    public List<MenuItem> ParseMenuResponse(string responseBody) => throw new NotImplementedException();
    public Task<List<MenuItem>> ParseMenuFromDomAsync(object page) => throw new NotImplementedException();
    public Task<PerformanceRecord> ClickMenuAndMeasureAsync(object page, MenuItem menu, CancellationToken ct = default) => throw new NotImplementedException();
}

/// <summary>
/// PostProcessSteps 的提示词 stub：返回与 src/Agent/Resources/Prompts/postrule.md 同步的规则 JSON。
/// </summary>
sealed class StubPrompt : IPromptService
{
    private readonly Dictionary<string, string> _prompts;
    public StubPrompt(string postruleJson) => _prompts = new() { ["postrule"] = postruleJson };
    public string GetPrompt(string type, string subTask = null) => _prompts.TryGetValue(type, out var p) ? p : "";
    public void ReloadPrompt() { }
    public void UpdatePrompt(string type, string newContent) => _prompts[type] = newContent;
    public string LoadOrCreatePrompt(string type) => GetPrompt(type);
    public void ResetAll() { }
    public void ResetToDefault(string type) { }
}
