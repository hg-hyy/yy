using Microsoft.Xaml.Behaviors;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Core.Models;

namespace Shared.Behaviors;

public class TreeViewFileDropBehavior : Behavior<TreeView>
{
    // 定义绑定的命令：传递 (string[] files, ExplorerItemModel target)
    public static readonly DependencyProperty DropCommandProperty =
        DependencyProperty.Register(nameof(DropCommand), typeof(ICommand), typeof(TreeViewFileDropBehavior));

    // 增加一个新的属性用于内部移动命令
    public static readonly DependencyProperty MoveCommandProperty =
        DependencyProperty.Register(nameof(MoveCommand), typeof(ICommand), typeof(TreeViewFileDropBehavior));


    public ICommand MoveCommand
    {
        get => (ICommand)GetValue(MoveCommandProperty);
        set => SetValue(MoveCommandProperty, value);
    }
    public ICommand DropCommand
    {
        get => (ICommand)GetValue(DropCommandProperty);
        set => SetValue(DropCommandProperty, value);
    }

    protected override void OnAttached()
    {
        AssociatedObject.AllowDrop = true;
        AssociatedObject.DragOver += OnDragOver;
        AssociatedObject.Drop += OnDrop;
    }

    protected override void OnDetaching()
    {
        AssociatedObject.DragOver -= OnDragOver;
        AssociatedObject.Drop -= OnDrop;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var target = GetTargetModel(e.OriginalSource as DependencyObject);

        bool isValidTarget = target != null && IsDroppable(target);
        bool isCompatible = e.Data.GetDataPresent(DataFormats.FileDrop) ||
                            e.Data.GetDataPresent("ExplorerModel");

        e.Effects = (isValidTarget && isCompatible)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var targetModel = GetTargetModel(e.OriginalSource as DependencyObject);

        // ✅ 文件不能作为拖拽目标，只有文件夹（含虚拟）才行
        if (targetModel == null || targetModel.ItemType == ExplorerItemType.File) return;

        // ✅ 改为用 IsDroppable 判断，同时支持 Folder 和 VirtualFolder
        if (targetModel == null || !IsDroppable(targetModel)) return;

        if (e.Data.GetDataPresent("ExplorerModel"))
        {
            var sources = e.Data.GetData("ExplorerModel") as List<ExplorerItemModel>;
            if (sources == null || sources.Count == 0) return;

            sources = sources.Where(s => s != targetModel).ToList();
            if (sources.Count == 0) return;

            MoveCommand?.Execute(new ItemMoveParams { Sources = sources, Target = targetModel });
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            DropCommand?.Execute(new FileDropParams { Files = files, Target = targetModel });
        }

        e.Handled = true;
    }

    // ✅ 统一判断是否可作为拖拽目标
    private bool IsDroppable111(ExplorerItemModel model)
    {
        return model.ItemType == ExplorerItemType.Folder ||
               model.ItemType == ExplorerItemType.VirtualFolder;
    }

    // TreeViewFileDropBehavior.cs
    private bool IsDroppable(ExplorerItemModel model)
    {
        // 物理文件夹 或 虚拟分组文件夹 都可以作为拖拽目标
        return model.ItemType == ExplorerItemType.Folder; // 两种都是 Folder，统一放行
                                                          // 如果有 File 类型也不应该作为目标，这里已经排除了
    }

    private ExplorerItemModel GetTargetModel(DependencyObject obj)
    {
        while (obj != null && !(obj is TreeViewItem))
            obj = VisualTreeHelper.GetParent(obj);

        return (obj as TreeViewItem)?.DataContext as ExplorerItemModel;
    }
}

public class FileDropParams
{
    public string[] Files { get; set; }
    public ExplorerItemModel Target { get; set; }
}

// 对应参数类
public class ItemMoveParams
{
    public List<ExplorerItemModel> Sources { get; set; }
    public ExplorerItemModel Target { get; set; }
}