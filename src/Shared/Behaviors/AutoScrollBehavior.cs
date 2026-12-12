
using Microsoft.Xaml.Behaviors;
using System.Collections.Specialized;
using System.Windows.Controls;



namespace Shared.Behaviors;
public class AutoScrollBehavior : Behavior<ScrollViewer>
{
    protected override void OnAttached()
    {
        base.OnAttached();
        AssociatedObject.Loaded += OnLoaded;
    }

    protected override void OnDetaching()
    {
        AssociatedObject.Loaded -= OnLoaded;
        base.OnDetaching();
    }

    private void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        // 找到 ItemsControl 监听集合变化
        if (AssociatedObject.Content is ItemsControl ic
            && ic.ItemsSource is INotifyCollectionChanged col)
        {
            col.CollectionChanged += (_, _) =>
                AssociatedObject.Dispatcher.BeginInvoke(
                    () => AssociatedObject.ScrollToEnd());
        }
    }
}
