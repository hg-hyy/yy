using Core.Enums;
using Newtonsoft.Json;
using System.Collections.ObjectModel;

namespace Core.Models;

public class ApiRequestModel : TestBase
{
    // Id / Name / Description / FilePath / CreateBy / ImportOrCreatedDate /
    // LastModifiedDate 均来自 TestBase；Id 保持 null 默认（由保存流程赋值）。
    public ApiRequestModel()
    {
        Name = "新建接口";
        Description = "未命名接口";
    }

    private ConnectionState _connState = ConnectionState.Disconnected;
    [JsonIgnore]
    public ConnectionState ConnState
    {
        get => _connState;
        set => SetProperty(ref _connState, value);
    }

    private ApiProtocol _protocol;
    public ApiProtocol Protocol { get => _protocol; set { SetProperty(ref _protocol, value); RaisePropertyChanged(nameof(AvailableMethods)); } }

    /// <summary>
    /// ProtocolKit 类请求用：注册表里的协议 key（如 modbus_tcp / siemens_s7）。
    /// 其余协议忽略此字段。具体协议有哪些操作、要哪些连接参数，全由该协议的描述子决定。
    /// </summary>
    private string _protocolKey = "";
    public string ProtocolKey { get => _protocolKey; set => SetProperty(ref _protocolKey, value); }


    private ApiStatus _status = ApiStatus.Develop;
    public ApiStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }


    private string _method = "GET";
    public string Method { get => _method; set => SetProperty(ref _method, value); }


    private string _url = "http://";
    public string Url { get => _url; set => SetProperty(ref _url, value); }

    // 参数集合
    public ObservableCollection<KeyValueModel> Headers { get; set; } = new();
    public ObservableCollection<KeyValueModel> Params { get; set; } = new();


    // 只有当协议不是 MQTT 时，才序列化 Headers
    public bool ShouldSerializeHeaders()
    {
        return Protocol != ApiProtocol.MQTT;
    }


    // 只有当协议不是 MQTT 时，才序列化 Params
    public bool ShouldSerializeParams()
    {
        return Protocol != ApiProtocol.MQTT;
    }

    // 只有 MQTT 协议才保存这些
    public bool ShouldSerializeQoS() => Protocol == ApiProtocol.MQTT;
    public bool ShouldSerializeRetain() => Protocol == ApiProtocol.MQTT;
    public bool ShouldSerializeSubscribeTopics() => Protocol == ApiProtocol.MQTT;
    public bool ShouldSerializeClientId() => Protocol != ApiProtocol.HTTP;


    // Body 内容
    private string _body = "{}";
    public string Body { get => _body; set => SetProperty(ref _body, value); }

    // MQTT/WS 特有
    private string _topic;
    public string Topic
    {
        get => _topic;
        set => SetProperty(ref _topic, value);
    }

    public string ClientId { get; set; } = "TestClient_" + Guid.NewGuid().ToString().Substring(0, 5);

    // 根据协议动态返回可选方法
    [JsonIgnore]
    public List<string> AvailableMethods => Protocol switch
    {
        ApiProtocol.HTTP => new List<string> { "GET", "POST", "PUT", "DELETE", "PATCH" },
        ApiProtocol.MQTT => new List<string> { "PUBLISH", "SUBSCRIBE" },
        ApiProtocol.WebSocket => new List<string> { "SEND" },
        _ => new List<string>()
    };

    // 认证信息
    private AuthType _authType = AuthType.None;
    public AuthType AuthType { get => _authType; set => SetProperty(ref _authType, value); }

    public string AuthUsername { get; set; }
    public string AuthPassword { get; set; }
    public string AuthToken { get; set; }


    // 提供一个初始化方法：专门给“新建”按钮用
    public void InitializeNew()
    {
        if (Params.Count == 0) Params.Add(new KeyValueModel());
        if (Headers.Count == 0) Headers.Add(new KeyValueModel());
    }

    // WebSocket / MQTT 共用

    public string Username { get; set; } = "";
    public string Password { get; set; } = "";

    // WebSocket：调试自签名证书时跳过服务端证书校验
    private bool _ignoreSslErrors;
    public bool IgnoreSslErrors
    {
        get => _ignoreSslErrors;
        set => SetProperty(ref _ignoreSslErrors, value);
    }

    // MQTT 专用

    private int _qos = 0;
    public int QoS
    {
        get => _qos;
        set => SetProperty(ref _qos, value);
    }
    public bool _retain = false;
    public bool Retain
    {
        get => _retain;
        set => SetProperty(ref _retain, value);
    }

    // 必须改为 ObservableCollection
    private ObservableCollection<string> _subscribeTopics = new();
    public ObservableCollection<string> SubscribeTopics
    {
        get => _subscribeTopics;
        set => SetProperty(ref _subscribeTopics, value);
    }

    // 断言
    public List<AssertionModel> Assertions { get; set; } = new();

    private TestType _type = TestType.Functional;
    public TestType Type
    {
        get => _type;
        set => SetProperty(ref _type, value);
    }
}