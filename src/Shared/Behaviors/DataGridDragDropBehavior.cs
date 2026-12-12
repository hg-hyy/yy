using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace Shared.Behaviors;

public static class DragDropBehavior
{
    public static readonly DependencyProperty DropCommandProperty =
        DependencyProperty.RegisterAttached("DropCommand", typeof(ICommand), typeof(DragDropBehavior), new PropertyMetadata(null, OnDropCommandChanged));

    public static void SetDropCommand(DependencyObject d, ICommand value) => d.SetValue(DropCommandProperty, value);
    public static ICommand GetDropCommand(DependencyObject d) => (ICommand)d.GetValue(DropCommandProperty);

    private static void OnDropCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UIElement el)
        {
            el.Drop -= OnDrop;
            if (e.NewValue != null) el.Drop += OnDrop;
        }
    }

    private static void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            var cmd = GetDropCommand(sender as DependencyObject);
            if (cmd != null && cmd.CanExecute(files)) cmd.Execute(files);
        }
    }
}
