using System.Text.RegularExpressions;

namespace ProtocolKit;

/// <summary>
/// 点位地址方言：一种地址写法对应哪个读/写操作。
/// 电气面板、通道编址这类"只有一个地址框"的宿主靠它把 COIL5 / DB10.X18.0 解成
/// （操作 + 传给该操作的地址），于是协议知识留在 provider 的声明里 ——
/// 宿主不会再写一份 ^(?:COIL|CO|C)(\d+)$ 这种协议专属正则，加协议也不必改宿主代码。
/// </summary>
public sealed class ProtocolPointDialect
{
    /// <summary>匹配整个地址写法的正则（不区分大小写、忽略空格），按归一化后的地址书写。</summary>
    public required string Pattern { get; init; }

    /// <summary>取哪个捕获组作为传给操作的 address 参数；0 = 用归一化后的整串地址。</summary>
    public int AddressGroup { get; init; }

    /// <summary>区域名（线圈 / 保持寄存器 / DB 位…），提示与报错文案直接复用。</summary>
    public string Label { get; init; } = "";

    public required string ReadOperation { get; init; }

    /// <summary>写操作；留空表示该区域只读（Modbus 离散输入与输入寄存器、S7 输入区 I）。</summary>
    public string WriteOperation { get; init; } = "";

    private Regex? _rx;
    internal Regex Compiled => _rx ??= new Regex(Pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
}

/// <summary>地址解析结果：该用哪个操作读写、address 参数填什么。</summary>
public sealed class ProtocolPointTarget
{
    public required ProtocolPointDialect Dialect { get; init; }

    /// <summary>传给操作 address 参数的地址（已归一）。</summary>
    public required string Address { get; init; }

    /// <summary>归一后的用户写法（回显、日志、冲突检查用）。</summary>
    public required string Raw { get; init; }

    public string ReadOperation => Dialect.ReadOperation;
    public string WriteOperation => Dialect.WriteOperation;
    public string Label => Dialect.Label;
    public bool IsReadOnly => string.IsNullOrEmpty(Dialect.WriteOperation);

    /// <summary>只读区被要求写入时的提示（宿主不用再自己拼协议区域名）。</summary>
    public string ReadOnlyMessage => $"{Raw} 是只读点位（{Label}）";
}
