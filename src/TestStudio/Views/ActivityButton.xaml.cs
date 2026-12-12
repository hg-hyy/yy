using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TestStudio.Views;

public partial class ActivityButton : UserControl
{
    public ActivityButton()
    {
        InitializeComponent();
    }

    public string TargetView
    {
        get { return (string)GetValue(TargetViewProperty); }
        set { SetValue(TargetViewProperty, value); }
    }

    public static readonly DependencyProperty TargetViewProperty =
    DependencyProperty.Register("TargetView", typeof(string), typeof(ActivityButton), new PropertyMetadata(string.Empty));

    // 按钮图标 (Segoe MDL2 编码)
    public string Icon { get => (string)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register("Icon", typeof(string), typeof(ActivityButton));

    // 是否处于激活状态
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register("IsActive", typeof(bool), typeof(ActivityButton), new PropertyMetadata(false));

    // 绑定的命令
    public ICommand Command { get => (ICommand)GetValue(CommandProperty); set => SetValue(CommandProperty, value); }
    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register("Command", typeof(ICommand), typeof(ActivityButton));

    // 命令参数
    public object CommandParameter { get => GetValue(CommandParameterProperty); set => SetValue(CommandParameterProperty, value); }
    public static readonly DependencyProperty CommandParameterProperty = DependencyProperty.Register("CommandParameter", typeof(object), typeof(ActivityButton));


    // 徽章显示内容 (例如 "1", "99+", "●")
    public string BadgeValue { get => (string)GetValue(BadgeValueProperty); set => SetValue(BadgeValueProperty, value); }
    public static readonly DependencyProperty BadgeValueProperty =
        DependencyProperty.Register("BadgeValue", typeof(string), typeof(ActivityButton), new PropertyMetadata(string.Empty));

    // 是否显示徽章
    public bool IsBadgeVisible { get => (bool)GetValue(IsBadgeVisibleProperty); set => SetValue(IsBadgeVisibleProperty, value); }
    public static readonly DependencyProperty IsBadgeVisibleProperty =
        DependencyProperty.Register("IsBadgeVisible", typeof(bool), typeof(ActivityButton), new PropertyMetadata(false));


}