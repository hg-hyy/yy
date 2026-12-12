using Microsoft.Xaml.Behaviors;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Core.Models;


namespace Shared.Behaviors;


public class SmartRowBehavior : Behavior<DataGrid>
{
    public static readonly DependencyProperty SourceProperty =
        DependencyProperty.Register(nameof(Source), typeof(ObservableCollection<KeyValueModel>),
            typeof(SmartRowBehavior), new PropertyMetadata(null, OnSourceChanged));

    public ObservableCollection<KeyValueModel> Source
    {
        get => (ObservableCollection<KeyValueModel>)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SmartRowBehavior b) return;
        if (e.OldValue is ObservableCollection<KeyValueModel> old) old.CollectionChanged -= b.OnCollectionChanged;
        if (e.NewValue is ObservableCollection<KeyValueModel> newCol)
        {
            newCol.CollectionChanged += b.OnCollectionChanged;
            b.SyncSubscriptions(); // 重新同步所有行的订阅
            b.EnsurePlaceholder();
        }
    }


    protected override void OnAttached()
    {
        base.OnAttached();
        // 监听焦点离开 DataGrid 整体
        AssociatedObject.IsKeyboardFocusWithinChanged += OnFocusWithinChanged;
        // 专门处理单元格编辑结束的事件，确保状态同步
        AssociatedObject.CellEditEnding += OnCellEditEnding;

        if (Source != null)
        {
            Source.CollectionChanged += OnCollectionChanged;
            SyncSubscriptions();
            EnsurePlaceholder();
        }
    }


    private void OnFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
        {
            // 只有焦点真的跳出 DataGrid 范围时，才尝试提交
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (AssociatedObject != null)
                {
                    // 提交行编辑，第二个参数设为 true 表示如果校验失败也强制退出（或按需设为 false）
                    AssociatedObject.CommitEdit(DataGridEditingUnit.Row, true);
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void OnCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        // 如果是 Key 列编辑结束，我们可以手动清理一下状态
        // 防止 DataGrid 内部状态机卡死
        if (e.EditAction == DataGridEditAction.Commit)
        {
            // 可以在这里触发校验，但不要在这里增行
        }
    }

    private void OnItemPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KeyValueModel.Key) || e.PropertyName == nameof(KeyValueModel.IsPlaceholder))
        {
            // 【核心修复】使用最低优先级 ApplicationIdle
            // 这样增行动作会等到 UI 完全渲染完、编辑框彻底关闭后才执行
            Dispatcher.BeginInvoke(new Action(() =>
            {
                EnsurePlaceholder();
                ValidateDuplicates();
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    protected override void OnDetaching()
    {
        AssociatedObject.IsKeyboardFocusWithinChanged -= OnFocusWithinChanged;
        if (Source != null) Source.CollectionChanged -= OnCollectionChanged;
        base.OnDetaching();
    }

    // 核心修复：鼠标移开即提交编辑
    private void OnDataGridLostFocus(object sender, RoutedEventArgs e)
    {
        // 如果焦点离开的是单元格里的编辑器，强制提交
        if (e.OriginalSource is TextBox || e.OriginalSource is DataGridCell)
        {
            AssociatedObject.CommitEdit(DataGridEditingUnit.Row, true);
        }
    }
    private void OnCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (KeyValueModel item in e.NewItems)
                item.PropertyChanged += OnItemPropertyChanged;
        }

        // 同样使用较低优先级
        Dispatcher.BeginInvoke(new Action(() => EnsurePlaceholder()),
            System.Windows.Threading.DispatcherPriority.Background);
    }
    private void ValidateDuplicates()
    {
        if (Source == null) return;

        // 1. 提取所有真实存在的 Key (忽略占位行，忽略空字符串)
        var realItems = Source.Where(x => !x.IsPlaceholder && !string.IsNullOrWhiteSpace(x.Key)).ToList();

        // 2. 找出重复项名单
        var duplicates = realItems.GroupBy(x => x.Key.Trim())
                                  .Where(g => g.Count() > 1)
                                  .Select(g => g.Key)
                                  .ToList();

        // 3. 遍历 Source，精准更新 HasError 状态
        foreach (var item in Source)
        {
            bool isDup = !item.IsPlaceholder &&
                         !string.IsNullOrWhiteSpace(item.Key) &&
                         duplicates.Contains(item.Key.Trim());

            // 只有在状态确实需要变更时才触发，防止频繁刷新
            if (item.HasError != isDup)
            {
                item.HasError = isDup;
            }
        }
    }

    private void SyncSubscriptions()
    {
        if (Source == null) return;
        foreach (var item in Source)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
            item.PropertyChanged += OnItemPropertyChanged;
        }
    }

    private bool _isProcessing = false;

    private void EnsurePlaceholder()
    {
        if (Source == null || _isProcessing) return;
        _isProcessing = true;
        try
        {
            // 清理冗余占位行
            var placeholders = Source.Where(x => x.IsPlaceholder).ToList();
            if (placeholders.Count > 1)
            {
                for (int i = 0; i < placeholders.Count - 1; i++) Source.Remove(placeholders[i]);
            }

            // 检查末尾。如果最后一行被填了内容，就追加一行新的占位行
            var last = Source.LastOrDefault();
            if (last == null || !last.IsPlaceholder)
            {
                var ph = new KeyValueModel { IsPlaceholder = true, IsEnabled = false };
                ph.PropertyChanged += OnItemPropertyChanged;
                Source.Add(ph);
            }
        }
        finally { _isProcessing = false; }
    }
}