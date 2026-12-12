using Core.Events;
using EditorModule.ViewModels;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace EditorModule.Views;

public partial class AvalonView : UserControl
{
    private readonly IEventAggregator _ea;

    private bool _suppressScrollPublish;
    private DateTime _lastScrollPublish = DateTime.MinValue;

    public AvalonView(IEventAggregator eventAggregator)
    {
        InitializeComponent();
        _ea = eventAggregator;

        BodyEditor.TextArea.TextView.ScrollOffsetChanged += TextView_ScrollOffsetChanged;

        _ea.GetEvent<SyncPreviewScrollEvent>().Subscribe(
            OnPreviewScrolled, ThreadOption.UIThread);

        Loaded += (_, __) =>
        {
            if (DataContext is AvalonViewModel vm) vm.IsViewAttached = true;
            _ea.GetEvent<EditorContextEvent>().Publish(true);
        };
        Unloaded += (_, __) =>
        {
            if (DataContext is AvalonViewModel vm) vm.IsViewAttached = false;
            _ea.GetEvent<EditorContextEvent>().Publish(false);
        };
    }

    private void EditorSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {

        if (MdPanel.ActualWidth > 0)
            _ea.GetEvent<SplitterDragCompletedEvent>().Publish(
                new SplitterDragCompletedPayload
                {
                    Target = "Md",
                    Size = MdPanel.ActualWidth
                });
    }

    /// <summary>编辑区滚动 → 预览区（按顶部行号映射，预览没有 data-line 时回退为比例）。</summary>
    private void TextView_ScrollOffsetChanged(object? sender, EventArgs e)
    {
        if (_suppressScrollPublish) return;
        if (MdPanel.ActualWidth <= 0) return; // 预览面板未展开

        var now = DateTime.UtcNow;
        if ((now - _lastScrollPublish).TotalMilliseconds < 30) return;
        _lastScrollPublish = now;

        double ratio = 0;
        int topLine = 1;
        try
        {
            double total = BodyEditor.ExtentHeight;
            double viewport = BodyEditor.ViewportHeight;
            ratio = total > viewport && total > 0
                ? Math.Clamp(BodyEditor.VerticalOffset / (total - viewport), 0, 1)
                : 0;

            topLine = BodyEditor.TextArea.TextView.VisualLines.FirstOrDefault()
                ?.FirstDocumentLine.LineNumber ?? 1;
        }
        catch
        {
            // 视图尚未完成布局时拿不到 VisualLines，忽略本次滚动
        }

        _ea.GetEvent<SyncPreviewScrollEvent>().Publish(new PreviewScrollPayload
        {
            Source = "editor",
            Ratio = ratio,
            TopLine = topLine
        });
    }

    /// <summary>预览区滚动 → 编辑区。</summary>
    private void OnPreviewScrolled(PreviewScrollPayload payload)
    {
        if (payload == null || payload.Source != "preview") return;
        if (!IsLoaded || MdPanel.ActualWidth <= 0) return;

        _suppressScrollPublish = true;
        try
        {
            if (payload.TargetLine > 0)
            {
                BodyEditor.ScrollTo(payload.TargetLine, 1);
            }
            else
            {
                double max = BodyEditor.ExtentHeight - BodyEditor.ViewportHeight;
                if (max > 0)
                    BodyEditor.ScrollToVerticalOffset(Math.Clamp(payload.Ratio, 0, 1) * max);
            }
        }
        catch
        {
            // 编辑器尚未完成布局，忽略
        }
        finally
        {
            Dispatcher.BeginInvoke(new Action(() => _suppressScrollPublish = false),
                DispatcherPriority.Background);
        }
    }
}
