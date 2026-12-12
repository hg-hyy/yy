using System.Diagnostics.CodeAnalysis;

namespace ProtocolKit;

/// <summary>
/// 默认会话作用域：一条连接名 = 一个会话对象，创建串行（避免并发建两条 TCP —— 现场从站常限单连接），
/// 取用时可声明"活性判定"，链路断了就按原参数重连，而不是让后面的节点一直报错。
/// </summary>
public sealed class ProtocolSessionScope : IProtocolSessionScope
{
    private readonly Dictionary<string, object> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();
    private readonly SemaphoreSlim _createGate = new(1, 1);
    private readonly object _gate = new();
    private bool _disposed;

    public string Label { get; }

    public ProtocolSessionScope(string label) => Label = label ?? "";

    public async Task<T> GetOrCreateAsync<T>(
        string key, Func<Task<T>> factory, Func<T, bool>? isAlive = null) where T : class
    {
        ThrowIfDisposed();
        await _createGate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                if (_sessions.TryGetValue(key, out var exist) && exist is T typed)
                {
                    if (isAlive?.Invoke(typed) ?? true) return typed;
                    // 死会话先摘掉再重连：Dispose 放到锁外做，别把字典锁压在 IO 上
                    _sessions.Remove(key);
                    _order.Remove(key);
                }
            }

            T created = await factory();
            lock (_gate)
            {
                if (_disposed) { created = null!; }
                else
                {
                    _sessions[key] = created;
                    _order.Add(key);
                }
            }
            if (created is null) throw new ObjectDisposedException(nameof(ProtocolSessionScope), Label);
            return created;
        }
        finally
        {
            _createGate.Release();
        }
    }

    public void Register(string key, object session)
    {
        ThrowIfDisposed();
        if (session == null) throw new ArgumentNullException(nameof(session));
        object? previous;
        _createGate.Wait();
        try
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                _ = _sessions.TryGetValue(key, out previous);
                _sessions[key] = session;
                if (!_order.Contains(key, StringComparer.OrdinalIgnoreCase)) _order.Add(key);
            }
        }
        finally
        {
            _createGate.Release();
        }
        // 同名连接重复显式建链：旧链路让位，别把上一条 TCP/监听端口悬在那儿
        if (!ReferenceEquals(previous, session)) SafeDispose(previous);
    }

    public bool TryGet<T>(string key, [MaybeNullWhen(false)] out T session) where T : class
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(key, out var obj) && obj is T typed)
            {
                session = typed;
                return true;
            }
        }
        session = null;
        return false;
    }

    public void Close(string key)
    {
        object? victim;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out victim)) return;
            _sessions.Remove(key);
            _order.Remove(key);
        }
        SafeDispose(victim);
    }

    public IReadOnlyList<string> Keys
    {
        get { lock (_gate) return _order.ToList(); }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException($"协议会话作用域 [{Label}] 已释放");
    }

    private static void SafeDispose(object? session)
    {
        try { (session as IDisposable)?.Dispose(); } catch { /* 释放失败不阻断：调用方已经放弃这条链路 */ }
    }

    public void Dispose()
    {
        List<object> victims;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            victims = _sessions.Values.ToList();
            _sessions.Clear();
            _order.Clear();
        }
        foreach (var v in victims) SafeDispose(v);
        _createGate.Dispose();
    }
}
