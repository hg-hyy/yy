using Core.Interfaces;
using Newtonsoft.Json;
using Core.Services;

namespace Tools.Services;

public class SosCacheService : ISosCacheService
{
    // 使用 Newtonsoft.Json 序列化，忽略循环引用（以防万一）
    private JsonSerializerSettings _settings => new JsonSerializerSettings
    {
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
        Formatting = Formatting.Indented
    };

    public void SaveCache<T>(T data, string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            // 使用流式写入，避免在内存中生成大字符串
            using (StreamWriter sw = new StreamWriter(path))
            using (JsonTextWriter writer = new JsonTextWriter(sw))
            {
                JsonSerializer serializer = new JsonSerializer
                {
                    ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                    Formatting = Formatting.None // 大文件建议不要加空格，减小体积
                };
                serializer.Serialize(writer, data);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Cache", $"流式写入失败: {ex.Message}", "error");
        }
    }

    public T LoadCache<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            string json = File.ReadAllText(path);
            return JsonConvert.DeserializeObject<T>(json);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Cache", $"加载缓存失败: {ex.Message}", "error");
            return null;
        }
    }

}
