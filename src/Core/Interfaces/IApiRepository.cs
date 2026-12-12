
using Newtonsoft.Json;
using Core.Models;
using Core.Interfaces;
using Core.Enums;

namespace Core.IAgentService;

public interface IApiRepository
{
    Task<ApiRequestModel> FindApiByNameAsync(string apiName);
}

public class ApiRepository : IApiRepository
{
    private readonly IStorageService _storage;
    private IStudioInterface _appContext;
    public ApiRepository(IStorageService localStorageService,IStudioInterface studioInterface)
    {
        _appContext = studioInterface;
        _storage = localStorageService;

    }

    public async Task<ApiRequestModel> FindApiByNameAsync(string apiName)
    {
        var p = _appContext.CurrentProductModel.ProductName;
        var v = _appContext.CurrentVersionModel.VersionNumber;
        // 扫描 API 目录下所有的 .json 文件
        var apiFolder = _storage.GetFolder(p, v, FolderCategory.Http); // 简化逻辑，实际应扫描 Http/Mqtt/Ws
        var files = Directory.GetFiles(apiFolder, "*.json", SearchOption.AllDirectories);

        foreach (var file in files)
        {
            var json = await File.ReadAllTextAsync(file);
            var api = JsonConvert.DeserializeObject<ApiRequestModel>(json);
            if (api?.Name == apiName) return api;
        }
        return null;
    }
}
