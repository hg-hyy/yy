using Core.Models;

namespace Core.Interfaces;

public interface IPerfTestService
{
    // 将 IPage 替换为 object
    Task<List<MenuItem>> FetchMenuItemAsync(object page, CancellationToken ct = default);

    List<MenuItem> ParseMenuResponse(string responseBody);

    Task<List<MenuItem>> ParseMenuFromDomAsync(object page);

    Task<PerformanceRecord> ClickMenuAndMeasureAsync(object page, MenuItem menu, CancellationToken ct = default);

}
