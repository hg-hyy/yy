using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;

namespace ProbeScroll;

/// <summary>
/// 判定 ChatPanel 消息列表的滚动单位到底是「条目」还是「像素」，
/// 以及单条目高度变化后 ExtentHeight 是否跟着更新（不更新 ⇒ 滚到底看不全）。
///
/// 只回答事实，不做推测：所有结论都来自实际布局后的 IScrollInfo 读数。
/// </summary>
internal static class Program
{
    private const int Count = 20;

    [STAThread]
    private static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("条目高度构成：10 条 260px（折叠态） + 10 条 1800px（展开态），每条 Margin 4");
        Console.WriteLine($"理论内容总高 = 10*(260+4) + 10*(1800+4) = {10 * 264 + 10 * 1804}px");
        Console.WriteLine();

        Run("A. ScrollUnit 挂在 Panel 上（我上一轮的写法）", onPanel: true, onItems: false);
        Run("B. ScrollUnit 挂在 ItemsControl 上（官方示例写法）", onPanel: false, onItems: true);
        Run("C. 两边都挂", onPanel: true, onItems: true);
        Run("D. 不挂（默认条目单位）", onPanel: false, onItems: false);

        Console.WriteLine("=== 可达性：一条 1800px 的消息在 600px 视口里，能否滚到它最后一行 ===");
        Console.WriteLine("（这是「长内容无法看全」的机器判据；需要最大可滚 ≥ 1200px）");
        ReachTest("条目单位（修复前）", pixel: false);
        ReachTest("像素单位（本次修复）", pixel: true);

        Console.WriteLine("=== 判据 ===");
        Console.WriteLine("  ExtentHeight ≈ 20680  ⇒ 像素单位（ScrollUnit=Pixel 生效）");
        Console.WriteLine("  ExtentHeight ≈ 20     ⇒ 条目单位（一次滚轮 = N 条 = 视觉跳 N 屏）");
    }

    private static void Run(string label, bool onPanel, bool onItems)
    {
        Console.WriteLine($"── {label}");

        var unit = onPanel ? @"VirtualizingPanel.ScrollUnit=""Pixel""" : string.Empty;
        var itemsUnit = onItems ? @"VirtualizingPanel.ScrollUnit=""Pixel""" : string.Empty;

        var xaml = $@"
<ItemsControl xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
              xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
              {itemsUnit}>
  <ItemsControl.Template>
    <ControlTemplate TargetType='ItemsControl'>
      <ScrollViewer x:Name='SV'
                    CanContentScroll='True'
                    HorizontalScrollBarVisibility='Disabled'
                    VerticalScrollBarVisibility='Auto'>
        <ItemsPresenter />
      </ScrollViewer>
    </ControlTemplate>
  </ItemsControl.Template>
  <ItemsControl.ItemsPanel>
    <ItemsPanelTemplate>
      <VirtualizingStackPanel VirtualizingPanel.IsVirtualizing='True'
                              VirtualizingPanel.VirtualizationMode='Recycling'
                              VirtualizingPanel.CacheLength='3'
                              VirtualizingPanel.CacheLengthUnit='Page'
                              {unit} />
    </ItemsPanelTemplate>
  </ItemsControl.ItemsPanel>
  <ItemsControl.ItemTemplate>
    <DataTemplate>
      <Border Height='{{Binding Height}}' Margin='0,2' Background='#333344' />
    </DataTemplate>
  </ItemsControl.ItemTemplate>
  <ItemsControl.ItemContainerStyle>
    <Style TargetType='ContentPresenter'>
      <Setter Property='HorizontalAlignment' Value='Stretch' />
    </Style>
  </ItemsControl.ItemContainerStyle>
</ItemsControl>";

        var host = new Border
        {
            Width = 800,
            Height = 600,
            Child = (UIElement)XamlReader.Parse(xaml)
        };

        var ic = (ItemsControl)host.Child;
        var items = new ObservableCollection<Row>();
        for (var i = 0; i < Count; i++)
            items.Add(new Row { Height = i % 2 == 0 ? 260 : 1800 });
        ic.ItemsSource = items;

        Layout(host);

        var sv = FindChild<ScrollViewer>(ic);
        var vsp = FindChild<VirtualizingStackPanel>(ic);
        if (sv is null || vsp is null)
        {
            Console.WriteLine("   ✗ 找不到 ScrollViewer / VirtualizingStackPanel");
            return;
        }

        var si = (IScrollInfo)vsp;
        Console.WriteLine($"   ScrollUnit(Panel)={VirtualizingPanel.GetScrollUnit(vsp)}, ScrollUnit(Items)={VirtualizingPanel.GetScrollUnit(ic)}");
        Console.WriteLine($"   VSP.ScrollOwner 已挂接 = {si.ScrollOwner != null}   （false ⇒ 虚拟化静默失败）");
        Console.WriteLine($"   ScrollViewer extent/viewport = {sv.ExtentHeight:F1} / {sv.ViewportHeight:F1}");
        Console.WriteLine($"   VSP(IScrollInfo) extent/viewport = {si.ExtentHeight:F1} / {si.ViewportHeight:F1}");

        // 滚轮一次的真实位移：条目模式下 = 1 条；像素模式下 = 120px
        sv.ScrollToVerticalOffset(0);
        Layout(host);
        var before = sv.VerticalOffset;

        si.SetVerticalOffset(before + 3);   // 代码后端条目模式的步进写法
        Layout(host);
        var afterItem = sv.VerticalOffset;

        sv.ScrollToVerticalOffset(120);     // 像素模式的写法
        Layout(host);
        var afterPixel = sv.VerticalOffset;

        Console.WriteLine($"   SetVerticalOffset(0 + 3)  ⇒ offset {before:F1} → {afterItem:F1}");
        Console.WriteLine($"   ScrollToVerticalOffset(120) ⇒ offset {afterPixel:F1}");

        // 关键：单条目高度突变（折叠 → 展开）后，滚动范围是否跟着更新
        var extentBefore = si.ExtentHeight;
        items[0].Height = 3000;
        Layout(host);
        var extentAfter = si.ExtentHeight;

        Console.WriteLine($"   条目 0 高度 260 → 3000 后 extent {extentBefore:F1} → {extentAfter:F1}   Δ={extentAfter - extentBefore:F1}");
        Console.WriteLine($"   （Δ 应 ≈ 2740；Δ=0 ⇒ 滚动范围不更新，滚到底看不到新增内容）");
        Console.WriteLine();
    }

    /// <summary>
    /// 一条 1800px 的消息 + 4 条 260px，视口 600。要看到长消息的最后一行，
    /// 至少需要滚 1800 - 600 = 1200px。条目单位下最大可滚只有 4（条目），永远达不到。
    /// </summary>
    private static void ReachTest(string label, bool pixel)
    {
        var unit = pixel ? @"VirtualizingPanel.ScrollUnit=""Pixel""" : string.Empty;
        var xaml = $@"
<ItemsControl xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
              xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
              {unit}>
  <ItemsControl.Template>
    <ControlTemplate TargetType='ItemsControl'>
      <ScrollViewer x:Name='SV' CanContentScroll='True' VerticalScrollBarVisibility='Auto'>
        <ItemsPresenter />
      </ScrollViewer>
    </ControlTemplate>
  </ItemsControl.Template>
  <ItemsControl.ItemsPanel>
    <ItemsPanelTemplate>
      <VirtualizingStackPanel VirtualizingPanel.IsVirtualizing='True'
                              VirtualizingPanel.VirtualizationMode='Recycling' />
    </ItemsPanelTemplate>
  </ItemsControl.ItemsPanel>
  <ItemsControl.ItemTemplate>
    <DataTemplate>
      <Border Height='{{Binding Height}}' Margin='0,2' Background='#333344' />
    </DataTemplate>
  </ItemsControl.ItemTemplate>
</ItemsControl>";

        var host = new Border { Width = 800, Height = 600, Child = (UIElement)XamlReader.Parse(xaml) };
        var ic = (ItemsControl)host.Child;
        ic.ItemsSource = new ObservableCollection<Row>
        {
            new() { Height = 260 },
            new() { Height = 1800 },
            new() { Height = 260 },
            new() { Height = 260 },
            new() { Height = 260 },
        };

        Layout(host);
        var sv = FindChild<ScrollViewer>(ic);
        if (sv is null) { Console.WriteLine($"   {label}: 找不到 ScrollViewer"); return; }

        const double need = 1800 - 600;
        var ok = sv.ScrollableHeight >= need;
        Console.WriteLine($"   {label,-18} 最大可滚 {sv.ScrollableHeight,8:F0}  ⇒ {(ok ? "可达" : "不可达（长消息尾部永远看不到）")}");
    }

    private static void Layout(FrameworkElement e)
    {
        e.Measure(new Size(800, 600));
        e.Arrange(new Rect(0, 0, 800, 600));
        e.UpdateLayout();
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            var found = FindChild<T>(c);
            if (found != null) return found;
        }
        return null;
    }

    private sealed class Row : INotifyPropertyChanged
    {
        private double _height;
        public double Height
        {
            get => _height;
            set
            {
                if (Math.Abs(_height - value) < 0.01) return;
                _height = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Height)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
