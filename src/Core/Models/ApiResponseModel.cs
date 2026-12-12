using Core.Enums;
using System.Collections.ObjectModel;

namespace Core.Models;

public class ApiResponseModel : BindableBase
{
    // --- 通用元数据 ---
    private long _elapsedMilliseconds;
    public long ElapsedMilliseconds { get => _elapsedMilliseconds; set => SetProperty(ref _elapsedMilliseconds, value); }

    private string _statusDescription = "Ready";
    public string StatusDescription { get => _statusDescription; set => SetProperty(ref _statusDescription, value); }

    // --- HTTP 特有属性 ---
    private int _statusCode;
    public int StatusCode
    {
        get => _statusCode;
        set
        {
            if (SetProperty(ref _statusCode, value))
                RaisePropertyChanged(nameof(StatusColor));
        }
    }

    private string _size; // 例如 "1.2 KB"
    public string Size { get => _size; set => SetProperty(ref _size, value); }

    //public ObservableCollection<KeyValueModel> ResponseHeaders { get; } = new();
    public Dictionary<string, string> ResponseHeaders { get; set; } = new();

    // --- 核心内容 (HTTP Body 或连接状态) ---
    private string _rawBody;
    public string RawBody { get => _rawBody; set => SetProperty(ref _rawBody, value); }

    // --- 实时流数据 (WebSocket / MQTT 专用) ---
    // 界面上的消息列表将绑定到此集合
    public ObservableCollection<ApiMessageModel> MessageStream { get; } = new();

    public ObservableCollection<ApiMessageModel> HttpMessages { get; } = new();

    public ObservableCollection<ApiMessageModel> WebSocketMessages { get; } = new();

    public ObservableCollection<ApiMessageModel> MqttMessages { get; } = new();

    public ObservableCollection<ApiMessageModel> AllMessages { get; } = new();

    // --- UI 逻辑计算属性 ---
    public string StatusColor => StatusCode switch
    {
        >= 200 and < 300 => "#22C55E", // 绿色 (Success)
        >= 400 and < 500 => "#EAB308", // 黄色 (Client Error)
        >= 500 => "#EF4444",           // 红色 (Server Error)
        _ => "#888888"
    };



    private string _prettyBody = "";
    public string PrettyBody
    {
        get => _prettyBody;
        set => SetProperty(ref _prettyBody, value);
    }

    private ApiTestStatus _status = ApiTestStatus.Idle;
    public ApiTestStatus Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set => SetProperty(ref _isConnected, value);
    }

    public ObservableCollection<AssertionResultModel> AssertionResults { get; } = new();


    public void PushMessage(ApiProtocol protocol, ApiMessageModel msg)
    {
        msg.Protocol = protocol;

        switch (protocol)
        {
            case ApiProtocol.HTTP:
                HttpMessages.Add(msg);
                break;

            case ApiProtocol.WebSocket:
                WebSocketMessages.Add(msg);
                break;

            case ApiProtocol.MQTT:
                MqttMessages.Add(msg);
                break;
        }

        AllMessages.Add(msg);
    }

}
