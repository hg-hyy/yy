using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using TestStudio.ViewModels;

namespace TestStudio.Views;

/// <summary>
/// DebugToolbarWindow.xaml 的交互逻辑
/// </summary>





public partial class DebugToolbar : Window
{
    private bool _isDragging = false;
    private Point _dragStartMouse;
    private Point _dragStartWindow;

    public DebugToolbar()
    {
        InitializeComponent();

        this.MouseLeftButtonDown += OnMouseLeftButtonDown;
        this.MouseMove += OnMouseMove;
        this.MouseLeftButtonUp += OnMouseLeftButtonUp;
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _dragStartMouse = PointToScreen(e.GetPosition(this));
        _dragStartWindow = new Point(this.Left, this.Top);
        this.CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        if (this.Owner is not MainWindow main) return;

        var current = PointToScreen(e.GetPosition(this));
        double dx = current.X - _dragStartMouse.X;
        double dy = current.Y - _dragStartMouse.Y;

        var dpi = PresentationSource.FromVisual(main)
                      ?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;

        var pos = main.ContentRegion.PointToScreen(new Point(0, 0));
        double regionLeft = pos.X / dpi;
        double regionTop = pos.Y / dpi;
        double regionRight = regionLeft + main.ContentRegion.ActualWidth;
        double regionBottom = regionTop + main.ContentRegion.ActualHeight;

        double newLeft = Math.Clamp(_dragStartWindow.X + dx / dpi, regionLeft, regionRight - this.Width);
        double newTop = Math.Clamp(_dragStartWindow.Y + dy / dpi, regionTop, regionBottom - this.Height);

        this.Left = newLeft;
        this.Top = newTop;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isDragging = false;
        this.ReleaseMouseCapture();

        if (this.Owner is MainWindow main)
        {
            main.UpdateToolbarOffset();
        }
    }
}



