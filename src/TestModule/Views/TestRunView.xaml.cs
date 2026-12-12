using System.Windows;
using System.Windows.Controls;

namespace TestModule.Views;

public partial class TestRunView : UserControl
{
    public TestRunView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 拦掉「展开/折叠步骤」引发的自动滚动（2026-11-18）。
    ///
    /// <para><b>现象</b>：点开左侧某条用例的步骤，滚动条会跳一下，正在看的条目直接被推走。</para>
    ///
    /// <para><b>成因</b>：WPF 在元素获得焦点（Expander 头部是 ToggleButton）时会发
    /// <c>RequestBringIntoView</c>，要求把"整个元素"滚进视野。折叠时一项只有几十像素，
    /// 展开后变成几百像素 —— 同一个元素现在必须上移才能全部可见，于是列表被整体推走。
    /// 这不是绑定写错，是控件默认行为；ScrollUnit 改像素只能修"项高度变化导致 offset 漂移"，
    /// 管不住这一下主动滚动，两者要一起修才不跳。</para>
    ///
    /// <para><b>为什么只拦内部元素</b>：ListBox 自己的"选中项滚入视野"（键盘上下键）也走同一条路，
    /// 那是需要保留的。所以仅在 <c>TargetObject</c> 不是容器本身（ListBoxItem）时才吞掉。</para>
    /// </summary>
    private void OnItemRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (!ReferenceEquals(e.TargetObject, sender))
            e.Handled = true;
    }
}
