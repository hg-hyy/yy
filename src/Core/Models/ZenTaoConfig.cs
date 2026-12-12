
using Newtonsoft.Json;

namespace Core.Models;

public class ZenTaoConfig : BindableBase
{
    // 不预填具体服务器：避免新环境默认指到一个不存在的内网地址，由用户明确填写
    private string _baseUrl = string.Empty;
    public string BaseUrl { get => _baseUrl; set => SetProperty(ref _baseUrl, value); }

    private string _account;
    public string Account { get => _account; set => SetProperty(ref _account, value); }

    private string _password;
    public string Password { get => _password; set => SetProperty(ref _password, value); }


    private string _token;
    public string Token { get => _token; set => SetProperty(ref _token, value); }


    private int _productId;
    public int ProductId { get => _productId; set => SetProperty(ref _productId, value); }

    // 与 ProductId 成对保存，重启后即使还没连上服务器也能知道上次选的是哪个产品
    private string _productName = string.Empty;
    public string ProductName { get => _productName; set => SetProperty(ref _productName, value); }

    // 禅道产品 ID → 名称：TestStudio 展示用名称、调禅道用 ID，两边靠这张表关联；
    // 同时让配置页在还没连接服务器时也能直接从本地回显产品下拉项
    private Dictionary<int, string> _productMap = new();
    public Dictionary<int, string> ProductMap
    {
        get => _productMap;
        set => SetProperty(ref _productMap, value ?? new Dictionary<int, string>());
    }


    private ZenDaoUser zenDaoUser = new();
    // 旧配置里可能写成 "zenDaoUser": null，这里兜底成空对象，避免下游直接解引用崩溃
    public ZenDaoUser ZenDaoUser { get => zenDaoUser; set => SetProperty(ref zenDaoUser, value ?? new ZenDaoUser()); }


    private string _connectionStatus = "未连接";
    [JsonIgnore]
    public string ConnectionStatus { get => _connectionStatus; set => SetProperty(ref _connectionStatus, value); }

    private string _statusColor = "#888888";
    [JsonIgnore]
    public string StatusColor { get => _statusColor; set => SetProperty(ref _statusColor, value); }
}
