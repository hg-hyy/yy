using Core.Models;

namespace Core.Interfaces;

public interface IZenTaoService
{
    /// <summary>最近一次登录失败的可读原因（网络异常、密码错误、账号锁定等）。</summary>
    string LastLoginError { get; }

    /// <summary>当前会话的 Token（可能是刚“测试连接”拿到、尚未保存的那一个）。</summary>
    string CurrentToken { get; }

    /// <summary>当前登录用户（来自 /user），未登录时为 null。</summary>
    ZenDaoUser CurrentUser { get; }

    Task<bool> LoginAsync(string username, string password, string baseUrl = null);
    Task<string> CreateBugAsync(int productId, TestBug bug);
    Task<string> CreateStoryAsync(int productId, ZenDaoStory zenDaoStory);
    Task<List<ZenDaoStory>> GetStoriesAsync(int productId);
    Task<ZenDaoStory> GetStoryAsync(int storyId);
    Task<List<ZenDaoBug>> GetBugsAsync(int productId);
    Task<List<ZenDaoProduct>> GetProductsAsync(string baseUrl = null);
    Task<List<ZenDaoUser>> GetUsersAsync();
}
