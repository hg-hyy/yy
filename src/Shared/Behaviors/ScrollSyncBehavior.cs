using Microsoft.Xaml.Behaviors;
using System.Windows;
using System.Windows.Controls;

namespace Shared.Behaviors;

public class ScrollSyncBehavior : Behavior<ScrollViewer>
{
    public ScrollViewer Target
    {
        get { return (ScrollViewer)GetValue(TargetProperty); }
        set { SetValue(TargetProperty, value); }
    }

    public static readonly DependencyProperty TargetProperty =
        DependencyProperty.Register(nameof(Target),
            typeof(ScrollViewer),
            typeof(ScrollSyncBehavior),
            new PropertyMetadata(null));

    protected override void OnAttached()
    {
        AssociatedObject.ScrollChanged += OnScrollChanged;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        Target?.ScrollToVerticalOffset(e.VerticalOffset);
    }

    protected override void OnDetaching()
    {
        AssociatedObject.ScrollChanged -= OnScrollChanged;
    }
}
