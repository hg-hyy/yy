using Core.Enums;

namespace Core.Models;

public class AssertionModel : BindableBase
{
    private string _field = "";    // status / body / header
    public string Field
    {
        get => _field;
        set => SetProperty(ref _field, value);
    }

    private string _operator = "equals";
    public string Operator
    {
        get => _operator;
        set => SetProperty(ref _operator, value);
    }

    private string _expected = "";
    public string Expected
    {
        get => _expected;
        set => SetProperty(ref _expected, value);
    }
}

public class AssertionResultModel
{
    public string Field { get; set; } = "";
    public bool Passed { get; set; }
    public string Expected { get; set; } = "";
    public string Actual { get; set; } = "";
    public string Message => Passed ? $"✓ {Field}" : $"✗ {Field}: 期望 {Expected}，实际 {Actual}";
    public string Color => Passed ? "#6A9955" : "#F44747";
}

public class ApiMessageModel : BindableBase
{
    public DateTime Timestamp { get; set; } = DateTime.Now;


    public ApiProtocol Protocol { get; set; }

    public MessageType MessageType { get; set; }
    public string Topic { get; set; } // 仅针对 MQTT

    private string _content;
    public string Content
    {
        get => _content;
        set => SetProperty(ref _content, value);
    }
    public string DisplayTime => Timestamp.ToString("HH:mm:ss.fff");

    public MessageDirection Direction { get; set; }

    public string DirectionIcon => Direction switch
    {
        MessageDirection.Inbound => "↓",
        MessageDirection.Outbound => "↑",
        _ => "•"
    };
    public string DirectionColor => Direction switch
    {
        MessageDirection.Inbound => "#6A9955",
        MessageDirection.Outbound => "#569CD6",
        _ => "#CCA700"
    };

}

public class MqttMessageModel : ApiMessageModel
{
    public string Topic { get; set; }

    public int QoS { get; set; }

    public bool Retain { get; set; }

    public bool IsDuplicate { get; set; }

    public override string ToString()
    {
        return $"[{Topic}] {Content}";
    }
}

public class WebSocketMessageModel : ApiMessageModel
{
    public string MessageType { get; set; } = "Text"; // Text / Binary

    public int Length => Content?.Length ?? 0;
}

public class WebSocketSendModel
{
    public string Content { get; set; }

    public bool IsBinary { get; set; }
}

public class MqttPublishModel
{
    public string Topic { get; set; }

    public string Payload { get; set; }

    public int QoS { get; set; } = 0;

    public bool Retain { get; set; }
}
