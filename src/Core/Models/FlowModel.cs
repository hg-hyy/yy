using Core.Enums;
using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Core.Models;

public record struct CorePoint(double X, double Y)
{
    public static CorePoint Empty => new(0, 0);

    // 可以在这里添加一些基础运算逻辑
    public bool IsEmpty => X == 0 && Y == 0;
}

public class NodeConfig : BindableBase
{
    // HTTP
    private string _httpMethod = "GET";
    public string HttpMethod { get => _httpMethod; set => SetProperty(ref _httpMethod, value); }
    private string _httpUrl = "";
    public string HttpUrl { get => _httpUrl; set => SetProperty(ref _httpUrl, value); }
    private string _httpBody = "";
    public string HttpBody { get => _httpBody; set => SetProperty(ref _httpBody, value); }
    public ObservableCollection<KeyValueEntry> HttpHeaders { get; set; } = new();
    public ObservableCollection<KeyValueEntry> HttpParams { get; set; } = new();

    // Login
    private string _loginUrl = "";
    public string LoginUrl { get => _loginUrl; set => SetProperty(ref _loginUrl, value); }
    private string _username = "";
    public string Username { get => _username; set => SetProperty(ref _username, value); }
    private string _password = "";
    public string Password { get => _password; set => SetProperty(ref _password, value); }
    private string _tokenPath = "$.data.token";
    public string TokenPath { get => _tokenPath; set => SetProperty(ref _tokenPath, value); }

    // Assertion
    private string _assertPath = "";
    public string AssertPath { get => _assertPath; set => SetProperty(ref _assertPath, value); }
    private string _assertOperator = "equals";
    public string AssertOperator { get => _assertOperator; set => SetProperty(ref _assertOperator, value); }
    private string _assertExpected = "";
    public string AssertExpected { get => _assertExpected; set => SetProperty(ref _assertExpected, value); }

    // Condition
    private string _conditionExpression = "";
    public string ConditionExpression { get => _conditionExpression; set => SetProperty(ref _conditionExpression, value); }

    // Trigger
    private string _triggerMode = "Manual";
    public string TriggerMode { get => _triggerMode; set => SetProperty(ref _triggerMode, value); }
    private int _triggerInterval = 5;
    public int TriggerInterval { get => _triggerInterval; set => SetProperty(ref _triggerInterval, value); }
    private string _triggerUnit = "Seconds";
    public string TriggerUnit { get => _triggerUnit; set => SetProperty(ref _triggerUnit, value); }

    // UI Automation
    private string _selector = "";
    public string Selector { get => _selector; set => SetProperty(ref _selector, value); }
    private string _selectorType = "CSS";
    public string SelectorType { get => _selectorType; set => SetProperty(ref _selectorType, value); }
    private string _inputValue = "";
    public string InputValue { get => _inputValue; set => SetProperty(ref _inputValue, value); }
    private string _attributeName = "";
    public string AttributeName { get => _attributeName; set => SetProperty(ref _attributeName, value); }
    private string _navigateUrl = "";
    public string NavigateUrl { get => _navigateUrl; set => SetProperty(ref _navigateUrl, value); }
    private int _waitTimeout = 10000;
    public int WaitTimeout { get => _waitTimeout; set => SetProperty(ref _waitTimeout, value); }
    private string _browserType = "Chrome";
    public string BrowserType { get => _browserType; set => SetProperty(ref _browserType, value); }
    private string _scrollDirection = "Down";
    public string ScrollDirection { get => _scrollDirection; set => SetProperty(ref _scrollDirection, value); }
    private int _scrollAmount = 300;
    public int ScrollAmount { get => _scrollAmount; set => SetProperty(ref _scrollAmount, value); }
    private string _screenshotPath = "";
    public string ScreenshotPath { get => _screenshotPath; set => SetProperty(ref _screenshotPath, value); }
    private string _selectValue = "";
    public string SelectValue { get => _selectValue; set => SetProperty(ref _selectValue, value); }
    private string _uploadFilePath = "";
    public string UploadFilePath { get => _uploadFilePath; set => SetProperty(ref _uploadFilePath, value); }

    // Form
    private ObservableCollection<FormData> _form = new();
    public ObservableCollection<FormData> Form { get => _form; set => SetProperty(ref _form, value); }

    // Database
    private string _dbConnectionString = "";
    public string DbConnectionString { get => _dbConnectionString; set => SetProperty(ref _dbConnectionString, value); }
    private string _sqlQuery = "";
    public string SqlQuery { get => _sqlQuery; set => SetProperty(ref _sqlQuery, value); }
    private string _dbType = "MySQL";
    public string DbType { get => _dbType; set => SetProperty(ref _dbType, value); }

    // Loop
    private int _loopCount = 3;
    public int LoopCount { get => _loopCount; set => SetProperty(ref _loopCount, value); }
    private string _loopVariable = "";
    public string LoopVariable { get => _loopVariable; set => SetProperty(ref _loopVariable, value); }
    private string _loopDataSource = "";
    public string LoopDataSource { get => _loopDataSource; set => SetProperty(ref _loopDataSource, value); }
    private string _loopMode = "Count";
    public string LoopMode { get => _loopMode; set => SetProperty(ref _loopMode, value); }

    // Script / Log
    private string _scriptCode = "";
    public string ScriptCode { get => _scriptCode; set => SetProperty(ref _scriptCode, value); }
    private string _logMessage = "";
    public string LogMessage { get => _logMessage; set => SetProperty(ref _logMessage, value); }
    private string _logLevel = "Info";
    public string LogLevel { get => _logLevel; set => SetProperty(ref _logLevel, value); }

    // AI
    private string _aiPrompt = "";
    public string AiPrompt { get => _aiPrompt; set => SetProperty(ref _aiPrompt, value); }
    private string _aiExpectedOutput = "";
    public string AiExpectedOutput { get => _aiExpectedOutput; set => SetProperty(ref _aiExpectedOutput, value); }

    // SetVariable
    private string _variableName = "";
    public string VariableName { get => _variableName; set => SetProperty(ref _variableName, value); }
    private string _variableValue = "";
    public string VariableValue { get => _variableValue; set => SetProperty(ref _variableValue, value); }

    // Extractor
    private string _extractorType = "JsonPath";
    public string ExtractorType { get => _extractorType; set => SetProperty(ref _extractorType, value); }
    private string _extractorPattern = "";
    public string ExtractorPattern { get => _extractorPattern; set => SetProperty(ref _extractorPattern, value); }
    private string _extractorSource = "__last_response__";
    public string ExtractorSource { get => _extractorSource; set => SetProperty(ref _extractorSource, value); }

    // Delay
    private int _delayMs = 1000;
    public int DelayMs { get => _delayMs; set => SetProperty(ref _delayMs, value); }

    // SubFlow
    private string _subFlowId = "";
    public string SubFlowId { get => _subFlowId; set => SetProperty(ref _subFlowId, value); }

    // MQTT
    private string _mqttOperation = "Connect";
    public string MqttOperation { get => _mqttOperation; set => SetProperty(ref _mqttOperation, value); }
    private string _mqttConnectionName = "mqtt1";
    public string MqttConnectionName { get => _mqttConnectionName; set => SetProperty(ref _mqttConnectionName, value); }
    private string _mqttServer = "mqtt://127.0.0.1:1883";
    public string MqttServer { get => _mqttServer; set => SetProperty(ref _mqttServer, value); }
    private string _mqttClientId = "";
    public string MqttClientId { get => _mqttClientId; set => SetProperty(ref _mqttClientId, value); }
    private string _mqttUsername = "";
    public string MqttUsername { get => _mqttUsername; set => SetProperty(ref _mqttUsername, value); }
    private string _mqttPassword = "";
    public string MqttPassword { get => _mqttPassword; set => SetProperty(ref _mqttPassword, value); }
    private string _mqttTopic = "test/topic";
    public string MqttTopic { get => _mqttTopic; set => SetProperty(ref _mqttTopic, value); }
    private string _mqttPayload = "{\"hello\":\"world\"}";
    public string MqttPayload { get => _mqttPayload; set => SetProperty(ref _mqttPayload, value); }
    private int _mqttQos;
    public int MqttQos { get => _mqttQos; set => SetProperty(ref _mqttQos, value); }
    private bool _mqttRetain;
    public bool MqttRetain { get => _mqttRetain; set => SetProperty(ref _mqttRetain, value); }
    private int _mqttTimeoutMs = 10000;
    public int MqttTimeoutMs { get => _mqttTimeoutMs; set => SetProperty(ref _mqttTimeoutMs, value); }

    // WebSocket
    private string _wsOperation = "Connect";
    public string WsOperation { get => _wsOperation; set => SetProperty(ref _wsOperation, value); }
    private string _wsConnectionName = "ws1";
    public string WsConnectionName { get => _wsConnectionName; set => SetProperty(ref _wsConnectionName, value); }
    private string _wsUrl = "wss://echo.websocket.events";
    public string WsUrl { get => _wsUrl; set => SetProperty(ref _wsUrl, value); }
    private string _wsSubProtocol = "";
    public string WsSubProtocol { get => _wsSubProtocol; set => SetProperty(ref _wsSubProtocol, value); }
    private string _wsHeaders = "";
    public string WsHeaders { get => _wsHeaders; set => SetProperty(ref _wsHeaders, value); }
    private string _wsSendMessage = "hello";
    public string WsSendMessage { get => _wsSendMessage; set => SetProperty(ref _wsSendMessage, value); }
    private int _wsTimeoutMs = 10000;
    public int WsTimeoutMs { get => _wsTimeoutMs; set => SetProperty(ref _wsTimeoutMs, value); }

    // File / Data-driven
    private string _fileOperation = "Read";
    public string FileOperation { get => _fileOperation; set => SetProperty(ref _fileOperation, value); }
    private string _filePath = "";
    public string FilePath { get => _filePath; set => SetProperty(ref _filePath, value); }
    private string _fileFormat = "Auto";
    public string FileFormat { get => _fileFormat; set => SetProperty(ref _fileFormat, value); }
    private string _fileEncoding = "UTF-8";
    public string FileEncoding { get => _fileEncoding; set => SetProperty(ref _fileEncoding, value); }
    private string _fileCsvDelimiter = ",";
    public string FileCsvDelimiter { get => _fileCsvDelimiter; set => SetProperty(ref _fileCsvDelimiter, value); }
    private bool _fileHasHeader = true;
    public bool FileHasHeader { get => _fileHasHeader; set => SetProperty(ref _fileHasHeader, value); }
    private string _fileSheet = "";
    public string FileSheet { get => _fileSheet; set => SetProperty(ref _fileSheet, value); }
    private string _fileData = "";
    public string FileData { get => _fileData; set => SetProperty(ref _fileData, value); }

    // Process / Shell
    private string _processCommand = "";
    public string ProcessCommand { get => _processCommand; set => SetProperty(ref _processCommand, value); }
    private string _processArguments = "";
    public string ProcessArguments { get => _processArguments; set => SetProperty(ref _processArguments, value); }
    private string _processWorkingDirectory = "";
    public string ProcessWorkingDirectory { get => _processWorkingDirectory; set => SetProperty(ref _processWorkingDirectory, value); }
    private bool _processUseShell = true;
    public bool ProcessUseShell { get => _processUseShell; set => SetProperty(ref _processUseShell, value); }
    private int _processTimeoutMs = 60000;
    public int ProcessTimeoutMs { get => _processTimeoutMs; set => SetProperty(ref _processTimeoutMs, value); }
    private bool _processFailOnNonZero = true;
    public bool ProcessFailOnNonZero { get => _processFailOnNonZero; set => SetProperty(ref _processFailOnNonZero, value); }

    // TCP / UDP
    private string _socketProtocol = "TCP";
    public string SocketProtocol { get => _socketProtocol; set => SetProperty(ref _socketProtocol, value); }
    private string _socketOperation = "Connect";
    public string SocketOperation { get => _socketOperation; set => SetProperty(ref _socketOperation, value); }
    private string _socketConnectionName = "tcp1";
    public string SocketConnectionName { get => _socketConnectionName; set => SetProperty(ref _socketConnectionName, value); }
    private string _socketHost = "127.0.0.1";
    public string SocketHost { get => _socketHost; set => SetProperty(ref _socketHost, value); }
    private int _socketPort = 9000;
    public int SocketPort { get => _socketPort; set => SetProperty(ref _socketPort, value); }
    private string _socketData = "hello";
    public string SocketData { get => _socketData; set => SetProperty(ref _socketData, value); }
    private string _socketEncoding = "UTF8";
    public string SocketEncoding { get => _socketEncoding; set => SetProperty(ref _socketEncoding, value); }
    private string _socketTerminator = "\\n";
    public string SocketTerminator { get => _socketTerminator; set => SetProperty(ref _socketTerminator, value); }
    private int _socketTimeoutMs = 10000;
    public int SocketTimeoutMs { get => _socketTimeoutMs; set => SetProperty(ref _socketTimeoutMs, value); }
    private int _socketLocalPort;
    public int SocketLocalPort { get => _socketLocalPort; set => SetProperty(ref _socketLocalPort, value); }

    // Kafka
    private string _kafkaOperation = "Produce";
    public string KafkaOperation { get => _kafkaOperation; set => SetProperty(ref _kafkaOperation, value); }
    private string _kafkaConnectionName = "kafka1";
    public string KafkaConnectionName { get => _kafkaConnectionName; set => SetProperty(ref _kafkaConnectionName, value); }
    private string _kafkaBootstrapServers = "127.0.0.1:9092";
    public string KafkaBootstrapServers { get => _kafkaBootstrapServers; set => SetProperty(ref _kafkaBootstrapServers, value); }
    private string _kafkaTopic = "test-topic";
    public string KafkaTopic { get => _kafkaTopic; set => SetProperty(ref _kafkaTopic, value); }
    private string _kafkaKey = "";
    public string KafkaKey { get => _kafkaKey; set => SetProperty(ref _kafkaKey, value); }
    private string _kafkaMessage = "";
    public string KafkaMessage { get => _kafkaMessage; set => SetProperty(ref _kafkaMessage, value); }
    private string _kafkaGroupId = "flow-test";
    public string KafkaGroupId { get => _kafkaGroupId; set => SetProperty(ref _kafkaGroupId, value); }
    private int _kafkaTimeoutMs = 10000;
    public int KafkaTimeoutMs { get => _kafkaTimeoutMs; set => SetProperty(ref _kafkaTimeoutMs, value); }
    private string _kafkaUsername = "";
    public string KafkaUsername { get => _kafkaUsername; set => SetProperty(ref _kafkaUsername, value); }
    private string _kafkaPassword = "";
    public string KafkaPassword { get => _kafkaPassword; set => SetProperty(ref _kafkaPassword, value); }
    private string _kafkaSecurityProtocol = "Plaintext";
    public string KafkaSecurityProtocol { get => _kafkaSecurityProtocol; set => SetProperty(ref _kafkaSecurityProtocol, value); }
    private string _kafkaAutoOffsetReset = "Latest";
    public string KafkaAutoOffsetReset { get => _kafkaAutoOffsetReset; set => SetProperty(ref _kafkaAutoOffsetReset, value); }

    // ── 通用协议节点（ProtocolKit）──────────────────────────────────────────
    // 这里只存"选了哪个协议、哪个操作、哪些参数"：协议的知识全在 ProtocolKit 的描述子里，
    // 所以新增一个协议不用往这里加字段，也不用改流程图表单与 AI 提示词。
    private string _protocolKey = "";
    public string ProtocolKey { get => _protocolKey; set => SetProperty(ref _protocolKey, value); }
    private string _protocolOperation = "";
    public string ProtocolOperation { get => _protocolOperation; set => SetProperty(ref _protocolOperation, value); }
    /// <summary>一次流程运行里同名连接复用同一条链路；主站与从站仿真必须用不同名字。留空时用描述子的默认名。</summary>
    private string _protocolConnectionName = "";
    public string ProtocolConnectionName { get => _protocolConnectionName; set => SetProperty(ref _protocolConnectionName, value); }
    private int _protocolTimeoutMs = 5000;
    public int ProtocolTimeoutMs { get => _protocolTimeoutMs; set => SetProperty(ref _protocolTimeoutMs, value); }
    /// <summary>协议参数（host / port / address / value …）：键与候选值来自描述子，值支持 ${变量} 模板。</summary>
    public ObservableCollection<KeyValueEntry> ProtocolParams { get; } = new();

    // Output
    private string _outputVariable = "";
    public string OutputVariable { get => _outputVariable; set => SetProperty(ref _outputVariable, value); }

    // Switch
    public ObservableCollection<SwitchCase> SwitchCases { get; } = new();
    private string _switchExpression = "";
    public string SwitchExpression { get => _switchExpression; set => SetProperty(ref _switchExpression, value); }
}

public class KeyValueEntry : BindableBase
{
    private string _key = "";
    public string Key { get => _key; set => SetProperty(ref _key, value); }

    private string _value = "";
    public string Value { get => _value; set => SetProperty(ref _value, value); }

    private bool _isEnabled = true;
    public bool IsEnabled { get => _isEnabled; set => SetProperty(ref _isEnabled, value); }
}

public class SwitchCase : BindableBase
{
    private string _label = "case";
    public string Label { get => _label; set => SetProperty(ref _label, value); }
    private string _value = "";
    public string Value { get => _value; set => SetProperty(ref _value, value); }
}

public class NodeTemplate : BindableBase
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public NodeType Type { get; set; }
    public string Icon { get; set; } = "";
    public string Color { get; set; } = "#6366F1";
    public string Category { get; set; } = "通用";
    /// <summary>协议类模板对应的描述子 key（只有 Type=Protocol 时有值，来自 ProtocolKit，不写死在模板里）。</summary>
    public string ProtocolKey { get; set; } = "";
}

public class FormData : BindableBase
{
    private string _username = "";
    public string Username { get => _username; set => SetProperty(ref _username, value); }
    private string _password = "";
    public string Password { get => _password; set => SetProperty(ref _password, value); }
    private string _email = "";
    public string Email { get => _email; set => SetProperty(ref _email, value); }
    private string _telephone = "";
    public string Telephone { get => _telephone; set => SetProperty(ref _telephone, value); }
}

public class NodePort : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Label { get; set; } = "";
    public ConnectorType PortType { get; set; } = ConnectorType.Output;
    public string OwnerNodeId { get; set; } = "";

    private CorePoint _position;
    public CorePoint Position { get => _position; set => SetProperty(ref _position, value); }
}

/// <summary>
/// 协议节点外观钩子。Core 不能引用 ProtocolKit（引用方向是 Core ← Shared ← ProtocolKit），
/// 所以由 Shared 在模块初始化时把"按描述子取图标/配色"的函数挂进来。
/// 效果：新增协议只需写 provider + 注册一行，画布图标自动跟随；这里永远不用改。
/// </summary>
public static class ProtocolNodeVisuals
{
    private const string FallbackIcon = "🏭";
    private const string FallbackColor = "#F97316";

    public static Func<string?, (string Icon, string Color)>? Resolver { get; set; }

    public static (string Icon, string Color) For(string? protocolKey)
    {
        var v = Resolver?.Invoke(protocolKey) ?? default;
        return string.IsNullOrWhiteSpace(v.Icon) ? (FallbackIcon, FallbackColor) : v;
    }
}

public class FlowNode : BindableBase
{
    /// <summary>添加构造函数：端口数量变化时自动重算高度</summary>
    public FlowNode()
    {
        OutputPorts.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(Height));
        _config.PropertyChanged += OnConfigVisualPropertyChanged;
    }

    /// <summary>协议节点的外观跟着 Config.ProtocolKey 变，所以换协议要重画图标与配色。</summary>
    private NodeConfig _config = new();
    public NodeConfig Config
    {
        get => _config;
        set
        {
            _config.PropertyChanged -= OnConfigVisualPropertyChanged;
            _config = value ?? new();
            _config.PropertyChanged += OnConfigVisualPropertyChanged;
        }
    }

    private void OnConfigVisualPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NodeConfig.ProtocolKey))
        {
            RaisePropertyChanged(nameof(Icon));
            RaisePropertyChanged(nameof(Color));
        }
    }

    public string Id { get; set; } = Guid.NewGuid().ToString();
    public NodeType Type { get; set; }

    private string _title = "";
    public string Title { get => _title; set => SetProperty(ref _title, value); }

    private double _x;
    public double X { get => _x; set => SetProperty(ref _x, value); }

    private double _y;
    public double Y { get => _y; set => SetProperty(ref _y, value); }


    // FlowNode.cs 新增
    /// <summary>UI 实际渲染高度，由 View 的 SizeChanged 回写</summary>
    [JsonIgnore]
    private double _actualRenderHeight;

    [JsonIgnore]
    public double ActualRenderHeight
    {
        get => _actualRenderHeight > 0 ? _actualRenderHeight : Height;
        set => SetProperty(ref _actualRenderHeight, value);
    }


    public double Width { get; set; } = 180;

    /// <summary>
    /// 高度根据输出端口数量自动计算（响应式）
    /// 每个端口项：Ellipse(14px) + Margin(上6px + 下6px) = 26px
    /// </summary>
    [JsonIgnore]
    public double Height
    {
        get
        {
            const double minHeight = 80.0;
            const double portItemH = 26.0; // 14 椭圆 + 6×2 margin
            const double vertPadding = 20.0;
            int cnt = Math.Max(1, OutputPorts.Count);
            return Math.Max(minHeight, cnt * portItemH + vertPadding);
        }
    }

    [JsonIgnore]
    private NodeStatus _status = NodeStatus.Idle;
    [JsonIgnore]
    public NodeStatus Status
    {
        get => _status;
        set { if (SetProperty(ref _status, value)) RaisePropertyChanged(nameof(StatusColor)); }
    }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    public ObservableCollection<NodePort> OutputPorts { get; } = new();
    public NodePort InputPort { get; set; } = new() { Label = "in" };

    [JsonIgnore] private string _resultText = "";
    [JsonIgnore] public string ResultText { get => _resultText; set => SetProperty(ref _resultText, value); }

    [JsonIgnore] private long _executionMs;
    [JsonIgnore] public long ExecutionMs { get => _executionMs; set => SetProperty(ref _executionMs, value); }

    public string Icon => Type switch
    {
        NodeType.Start => "▶",
        NodeType.Trigger => "⚡",
        NodeType.End => "⏹",
        NodeType.HttpRequest => "🌐",
        NodeType.Assertion => "✓",
        NodeType.Login => "🔑",
        NodeType.Condition => "◈",
        NodeType.Switch => "⇄",
        NodeType.Parallel => "⊞",
        NodeType.ParallelJoin => "⊟",
        NodeType.Delay => "⏱",
        NodeType.Log => "📝",
        NodeType.Script => "{ }",
        NodeType.AiStep => "🤖",
        NodeType.Database => "🗄",
        NodeType.Loop => "🔁",
        NodeType.SetVariable => "𝑥",
        NodeType.Extractor => "⛏",
        NodeType.JsonProcess => "{ }",
        NodeType.BrowserOpen => "🌍",
        NodeType.Navigate => "➡",
        NodeType.FindElement => "🔍",
        NodeType.Click => "🖱",
        NodeType.Input => "⌨",
        NodeType.Form => "📋",
        NodeType.Select => "▾",
        NodeType.WaitElement => "⏳",
        NodeType.Scroll => "⇵",
        NodeType.GetText => "📄",
        NodeType.Screenshot => "📸",
        NodeType.CloseBrowser => "✖",
        NodeType.SubFlow => "⧉",
        NodeType.Mqtt => "📡",
        NodeType.WebSocket => "🔌",
        NodeType.FileData => "📁",
        NodeType.Process => "⌘",
        NodeType.TcpUdp => "🌐",
        NodeType.Kafka => "🅺",
        NodeType.Protocol => ProtocolNodeVisuals.For(Config.ProtocolKey).Icon,
        _ => "◎"
    };

    public string Color => Type switch
    {
        NodeType.Start or NodeType.Trigger => "#22C55E",
        NodeType.End => "#EF4444",
        NodeType.HttpRequest or NodeType.Login => "#3B82F6",
        NodeType.Condition or NodeType.Switch => "#F59E0B",
        NodeType.Loop => "#8B5CF6",
        NodeType.Database => "#06B6D4",
        NodeType.SetVariable or NodeType.Extractor => "#0EA5E9",
        NodeType.Assertion => "#10B981",
        NodeType.Delay or NodeType.Log or NodeType.Script => "#94A3B8",
        NodeType.AiStep => "#EC4899",
        NodeType.Parallel or NodeType.ParallelJoin => "#8B5CF6",
        NodeType.BrowserOpen or NodeType.Navigate => "#0EA5E9",
        NodeType.FindElement or NodeType.Click or NodeType.Input => "#6366F1",
        NodeType.Form or NodeType.Select => "#8B5CF6",
        NodeType.WaitElement => "#F59E0B",
        NodeType.Scroll or NodeType.GetText => "#10B981",
        NodeType.Screenshot => "#EC4899",
        NodeType.CloseBrowser => "#EF4444",
        NodeType.JsonProcess => "#F59E0B",
        NodeType.SubFlow => "#6366F1",
        NodeType.Mqtt => "#14B8A6",
        NodeType.WebSocket => "#0EA5E9",
        NodeType.FileData => "#F59E0B",
        NodeType.Process => "#94A3B8",
        NodeType.TcpUdp => "#0EA5E9",
        NodeType.Kafka => "#E11D48",
        NodeType.Protocol => ProtocolNodeVisuals.For(Config.ProtocolKey).Color,
        _ => "#64748B"
    };

    [JsonIgnore]
    public string StatusColor => Status switch
    {
        NodeStatus.Running => "#6366F1",
        NodeStatus.Success => "#22C55E",
        NodeStatus.Failed => "#EF4444",
        NodeStatus.Skipped => "#94A3B8",
        NodeStatus.Waiting => "#F59E0B",
        _ => Color
    };
}

public class FlowConnection : BindableBase
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string SourceNodeId { get; set; } = "";
    public string SourcePortId { get; set; } = "";
    public string TargetNodeId { get; set; } = "";

    private CorePoint _startPoint;
    public CorePoint StartPoint
    {
        get => _startPoint;
        set { if (SetProperty(ref _startPoint, value)) { RaisePropertyChanged(nameof(BezierPath)); UpdateLabelPosition(); } }
    }

    private CorePoint _endPoint;
    public CorePoint EndPoint
    {
        get => _endPoint;
        set { if (SetProperty(ref _endPoint, value)) { RaisePropertyChanged(nameof(BezierPath)); UpdateLabelPosition(); } }
    }

    private bool _isActive;
    public bool IsActive { get => _isActive; set => SetProperty(ref _isActive, value); }

    public string BezierPath
    {
        get
        {
            double dx = Math.Abs(EndPoint.X - StartPoint.X);
            double cp = Math.Max(dx * 0.5, 60);
            return $"M {StartPoint.X},{StartPoint.Y} C {StartPoint.X + cp},{StartPoint.Y} {EndPoint.X - cp},{EndPoint.Y} {EndPoint.X},{EndPoint.Y}";
        }
    }

    private double _labelX;
    public double LabelX { get => _labelX; set => SetProperty(ref _labelX, value); }

    private double _labelY;
    public double LabelY { get => _labelY; set => SetProperty(ref _labelY, value); }

    private string _label = "";
    public string Label { get => _label; set => SetProperty(ref _label, value); }

    public void UpdateLabelPosition()
    {
        LabelX = (StartPoint.X + EndPoint.X) / 2 - 25;
        LabelY = (StartPoint.Y + EndPoint.Y) / 2 - 12;
    }

    /// <summary>连线颜色，由源端口类型决定</summary>
    private string _color = "#4FC3F7";
    public string Color
    {
        get => _color;
        set => SetProperty(ref _color, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public class FlowModel : BindableBase
{
    public string Id { get; set; }
    
    private string _name = "新建流程";
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public TestType Type { get; set; } = TestType.Functional;
    public string FilePath { get; set; } = "";
    public string Description { get; set; } = string.Empty;
    public TestFlowGraph Origin { get; set; } = TestFlowGraph.Generate;
    public string ImportOrCreatedDate { get; set; }
    public DateTime LastModifiedDate { get; set; }

    public string CreateBy { get; set; } = "AI";

    public TestFlowStatus Status { get; set; } = TestFlowStatus.NotRun;

    public ObservableCollection<FlowNode> Nodes { get; set; } = new();
    public ObservableCollection<FlowConnection> Connections { get; set; } = new();
    public Dictionary<string, object> Variables { get; set; } = new();
}


