using System;
using System.Windows.Input;

namespace GitModule.Infrastructure;

/// <summary>
/// 命令刷新辅助：Prism 9 起异步命令是独立的 <see cref="Prism.Commands.AsyncDelegateCommand"/> 类
/// （旧版 DelegateCommand.FromAsyncHandler 的继任者），与同步 DelegateCommand 没有共同基类，
/// 统一在这里触发 CanExecuteChanged。
/// </summary>
internal static class CommandExtensions
{
    public static void RaiseCanExecute(this ICommand command)
    {
        switch (command)
        {
            case Prism.Commands.AsyncDelegateCommand async:
                async.RaiseCanExecuteChanged();
                break;
            case Prism.Commands.DelegateCommand sync:
                sync.RaiseCanExecuteChanged();
                break;
        }
    }
}
