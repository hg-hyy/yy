using System;
using System.Windows;

namespace GitModule.Infrastructure;

/// <summary>把回调投递到 UI 线程。ViewModel 通过它接收后台线程触发的服务事件，也便于单元测试替换。</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class WpfUiDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("应用程序尚未初始化，无法获取 UI 线程。");
        // 始终异步投递，保证事件处理顺序与触发顺序一致。
        dispatcher.BeginInvoke(action);
    }
}
