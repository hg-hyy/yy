using System.Windows.Controls;
using System.Windows.Input;
using TestStudio.ViewModels;

namespace TestStudio.Views;

public partial class CommandView : UserControl
{
    public CommandView()
    {
        InitializeComponent();

        // 核心修复：当 Visibility 变为 Visible 时强制聚焦
        this.IsVisibleChanged += (s, e) =>
        {
            if ((bool)e.NewValue) // 如果变为可见
            {
                FocusSearchInput();
            }
        };

        this.Loaded += (s, e) => FocusSearchInput();
    }

    private void FocusSearchInput()
    {
        // 延迟执行，确保 UI 树完全渲染并激活
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchInput.Focus();
            Keyboard.Focus(SearchInput);
            // 额外强制设置逻辑焦点
            System.Windows.Input.FocusManager.SetFocusedElement(this, SearchInput);
        }), System.Windows.Threading.DispatcherPriority.Render);
    }

    private void Global_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not CommandViewModel vm) return;

        // 如果按的是字母或数字，且当前焦点不在 TextBox 上，则自动把焦点还给 TextBox
        if (!SearchInput.IsFocused && e.Key != Key.Down && e.Key != Key.Up && e.Key != Key.Enter && e.Key != Key.Escape)
        {
            SearchInput.Focus();
        }

        switch (e.Key)
        {
            case Key.Down:
                if (ResultList.SelectedIndex < ResultList.Items.Count - 1)
                    ResultList.SelectedIndex++;
                ResultList.ScrollIntoView(ResultList.SelectedItem);
                e.Handled = true;
                break;

            case Key.Up:
                if (ResultList.SelectedIndex > 0)
                    ResultList.SelectedIndex--;
                ResultList.ScrollIntoView(ResultList.SelectedItem);
                e.Handled = true;
                break;

            case Key.Enter:
                ExecuteCurrentCommand(vm);
                e.Handled = true;
                break;

            case Key.Escape:
                vm.CloseCommand?.Execute();
                e.Handled = true;
                break;
        }
    }


    private void ExecuteCurrentCommand(CommandViewModel vm)
    {
        if (vm.SelectedCommand != null && vm.ExecuteSelectedCommand.CanExecute())
        {
            vm.ExecuteSelectedCommand.Execute();
        }
    }

    // 搜索框的回车处理已经很好了
    private void SearchInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not CommandViewModel vm) return;

        switch (e.Key)
        {
            case Key.Down:
                if (ResultList.SelectedIndex < ResultList.Items.Count - 1)
                    ResultList.SelectedIndex++;
                ResultList.ScrollIntoView(ResultList.SelectedItem); // 确保可见
                e.Handled = true;
                break;
            case Key.Up:
                if (ResultList.SelectedIndex > 0)
                    ResultList.SelectedIndex--;
                ResultList.ScrollIntoView(ResultList.SelectedItem); // 确保可见
                e.Handled = true;
                break;
            case Key.Enter:
                ExecuteCurrentCommand(vm);
                e.Handled = true;
                break;
            case Key.Escape:
                vm.CloseCommand.Execute();
                e.Handled = true;
                break;
        }
    }


    private void OnItemMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is CommandViewModel vm)
        {
            ExecuteCurrentCommand(vm);
        }
    }

}