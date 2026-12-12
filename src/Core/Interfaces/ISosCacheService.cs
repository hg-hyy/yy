using Core.Models;

namespace Core.Interfaces;

public interface ISosCacheService
{
    //void SaveCache(SosFileIndexCache cache, string cachePath);
    //SosFileIndexCache LoadCache(string cachePath);

    void SaveCache<T>(T data, string path);

    public T LoadCache<T>(string path) where T : class;
}
