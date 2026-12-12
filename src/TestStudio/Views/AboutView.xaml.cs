using System.Windows;
using System.Windows.Input;
using TestStudio.ViewModels;

namespace TestStudio.Views;

public partial class AboutView : Window
{
    public AboutView()
    {
        InitializeComponent();
    }
    // 窗口拖动
    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)=>Close();
}
