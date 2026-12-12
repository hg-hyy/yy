using Core.Models;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;


namespace TestModule.Views;

public partial class ApiDateGrid : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(ObservableCollection<KeyValueModel>),
            typeof(ApiDateGrid),
            new PropertyMetadata(null));

    public ObservableCollection<KeyValueModel> ItemsSource
    {
        get => (ObservableCollection<KeyValueModel>)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public ApiDateGrid()
    {
        InitializeComponent();
    }
}