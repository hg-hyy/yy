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
