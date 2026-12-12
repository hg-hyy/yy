using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Shared.Behaviors;

public static class ListBoxAutoScrollBehavior
{
    public static readonly DependencyProperty EnableAutoScrollProperty =
        DependencyProperty.RegisterAttached(
            "EnableAutoScroll",
            typeof(bool),
            typeof(ListBoxAutoScrollBehavior),
            new PropertyMetadata(false, OnEnableAutoScrollChanged));

    private static readonly DependencyProperty HandlerProperty =
        DependencyProperty.RegisterAttached(
            "Handler",
            typeof(NotifyCollectionChangedEventHandler),
            typeof(ListBoxAutoScrollBehavior),
            new PropertyMetadata(null));

    public static void SetEnableAutoScroll(DependencyObject obj, bool value)
        => obj.SetValue(EnableAutoScrollProperty, value);

    public static bool GetEnableAutoScroll(DependencyObject obj)
        => (bool)obj.GetValue(EnableAutoScrollProperty);

    private static void OnEnableAutoScrollChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox listBox) return;

        // 监听 Items 而不是 ItemsSource，ItemsSource 被替换后依然有效
        var items = (INotifyCollectionChanged)listBox.Items;

        if ((bool)e.NewValue)
        {
            if (listBox.GetValue(HandlerProperty) is NotifyCollectionChangedEventHandler existing)
                items.CollectionChanged -= existing;

            NotifyCollectionChangedEventHandler handler = (_, args) =>
            {
                if (args.Action != NotifyCollectionChangedAction.Add) return;

                listBox.Dispatcher.InvokeAsync(() =>
                {
                    if (listBox.Items.Count == 0) return;
                    listBox.ScrollIntoView(listBox.Items[listBox.Items.Count - 1]);
                }, DispatcherPriority.Background);
            };

            items.CollectionChanged += handler;
            listBox.SetValue(HandlerProperty, handler);
        }
        else
        {
            if (listBox.GetValue(HandlerProperty) is NotifyCollectionChangedEventHandler handler)
                items.CollectionChanged -= handler;

            listBox.ClearValue(HandlerProperty);
        }
    }
}
