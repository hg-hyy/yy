using Core.Services;
using System.Collections.ObjectModel;
using Core.Models;
using ProtocolKit;

namespace Core.Services;

/// <summary>
/// 描述子里的一条参数 = 界面上的一个输入框。流程图节点表单、电气 PLC 面板、用例步骤编辑共用它，
/// 所以"加一个协议"永远不需要往界面里补控件；界面只认 ProtocolParamKind。
/// </summary>
public sealed class ProtocolField : BindableBase
{
    private readonly ProtocolParam _param;
    private readonly Action<string> _write;
    private string _value;

    public ProtocolField(ProtocolParam param, string initial, Action<string> write)
    {
        _param = param;
        _value = initial;
        _write = write;
    }

    public string Key => _param.Key;
    public string Label => string.IsNullOrWhiteSpace(_param.Label) ? _param.Key : _param.Label;
    public string Hint => _param.Hint;
    public string Placeholder => _param.Placeholder;
    public string Default => _param.Default;
    public bool Required => _param.Required;
    public ProtocolParamKind Kind => _param.Kind;
    public string[] Options => _param.Options;

    public bool IsText => Kind is ProtocolParamKind.Text or ProtocolParamKind.Secret;
    public bool IsNumeric => Kind is ProtocolParamKind.Int or ProtocolParamKind.Number;
    public bool IsEnum => Kind == ProtocolParamKind.Enum;
    public bool IsBool => Kind == ProtocolParamKind.Bool;
    public bool IsMultiline => Kind == ProtocolParamKind.Multiline;
    /// <summary>单行输入框（文本 / 数字 / 口令）：界面用它决定普通 TextBox 是否出现。</summary>
    public bool IsPlainInput => IsText || IsNumeric;

    /// <summary>标签右侧的补充说明（必填星号 + 占位提示），界面直接绑定这一条就不用各写一份。</summary>
    public string DisplayLabel => Required ? $"{Label} *" : Label;

    public string Value
    {
        get => _value;
        set
        {
            if (!SetProperty(ref _value, value ?? "")) return;
            _write(value ?? "");
            RaisePropertyChanged(nameof(BoolValue));
        }
    }

    public bool BoolValue
    {
        get => Value.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";
        set => Value = value ? "true" : "false";
    }

    /// <summary>宿主里的值被外部改掉（例如 AI 重写节点）后，把界面拉回一致。</summary>
    public void Reload(string fromHost)
    {
        if (SetProperty(ref _value, fromHost ?? "")) RaisePropertyChanged(nameof(BoolValue));
    }
}

/// <summary>把"描述子 + 当前操作"翻译成一组 ProtocolField，值读写落在宿主自己的参数表上。</summary>
public static class ProtocolFields
{
    public static List<ProtocolField> Build(ProtocolDescriptor? d, string? operationKey, IDictionary<string, string> store)
    {
        var list = new List<ProtocolField>();
        if (d == null) return list;
        foreach (var p in VisibleParams(d, operationKey))
        {
            var key = p.Key;
            var initial = store.TryGetValue(key, out var v) ? v : p.Default;
            list.Add(new ProtocolField(p, initial, nv => store[key] = nv));
        }
        return list;
    }

    public static List<ProtocolField> Build(ProtocolDescriptor? d, string? operationKey, ObservableCollection<KeyValueEntry> entries)
    {
        var list = new List<ProtocolField>();
        if (d == null) return list;
        foreach (var p in VisibleParams(d, operationKey))
        {
            var entry = Upsert(entries, p.Key);
            var initial = string.IsNullOrEmpty(entry.Value) ? p.Default : entry.Value;
            list.Add(new ProtocolField(p, initial, nv => entry.Value = nv));
        }
        return list;
    }

    /// <summary>连接参数 + 当前操作参数（同键只留一份，连接区的定义优先）。</summary>
    public static IEnumerable<ProtocolParam> VisibleParams(ProtocolDescriptor d, string? operationKey)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in d.ConnectionParams.Concat(d.FindOperation(operationKey)?.Params ?? Array.Empty<ProtocolParam>()))
            if (seen.Add(p.Key)) yield return p;
    }

    private static KeyValueEntry Upsert(ICollection<KeyValueEntry> entries, string key)
    {
        foreach (var e in entries)
            if (string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)) return e;
        var fresh = new KeyValueEntry { Key = key };
        entries.Add(fresh);
        return fresh;
    }

    /// <summary>换协议时清掉新协议不认识的键，免得 Modbus 的 wordSwap / valueType 混进 S7 调用。</summary>
    public static void PruneTo(ObservableCollection<KeyValueEntry> entries, ProtocolDescriptor? d)
    {
        if (d == null) return;
        var keep = new HashSet<string>(d.AllParams().Select(p => p.Key), StringComparer.OrdinalIgnoreCase);
        for (var i = entries.Count - 1; i >= 0; i--)
            if (!keep.Contains(entries[i].Key)) entries.RemoveAt(i);
    }
}
