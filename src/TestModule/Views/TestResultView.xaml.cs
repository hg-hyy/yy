using Core.Events;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace TestModule.Views
{
    public partial class TestResultView : UserControl
    {
        private enum ColumnType { Small, Narrow, Normal, Wide }

        private IEventAggregator _ea;

        public TestResultView(IEventAggregator eventAggregator)
        {
            InitializeComponent();

            _ea = eventAggregator;

            _ea.GetEvent<RequestRebuildColumnsEvent>().Subscribe(columnNames =>
            {
                Dispatcher.Invoke(() => BuildDynamicColumns(columnNames));
            });

        }

        private static ColumnType GetColumnType(string colName)
        {

            if (colName.Contains("序号"))
                return ColumnType.Small;

            if (colName.Contains("正常异常") || colName.Contains("编号") || colName.Contains("用例级别"))
                return ColumnType.Narrow;


            if (colName.Contains("条件") || colName.Contains("步骤") || colName.Contains("预期") || colName.Contains("元数据") || colName.Contains("执行结果"))
                return ColumnType.Wide;

            return ColumnType.Normal;
        }

        private static DataGridLength GetColumnWidth(ColumnType type) => type switch
        {
            ColumnType.Small => new DataGridLength(30, DataGridLengthUnitType.Pixel),
            ColumnType.Narrow => new DataGridLength(80, DataGridLengthUnitType.Pixel),
            ColumnType.Wide => new DataGridLength(2.5, DataGridLengthUnitType.Star),
            _ => new DataGridLength(1, DataGridLengthUnitType.Star)
        };

        private Style CreateEditingStyle(bool leftAlign)
        {
            var style = new Style(typeof(TextBox));
            style.Setters.Add(new Setter(TextBox.FontSizeProperty, 13.0));
            style.Setters.Add(new Setter(TextBox.BackgroundProperty, System.Windows.Media.Brushes.Black));
            style.Setters.Add(new Setter(TextBox.ForegroundProperty, System.Windows.Media.Brushes.White));
            style.Setters.Add(new Setter(TextBox.CaretBrushProperty, System.Windows.Media.Brushes.White));
            style.Setters.Add(new Setter(TextBox.TextWrappingProperty, TextWrapping.Wrap));
            style.Setters.Add(new Setter(TextBox.AcceptsReturnProperty, true));
            style.Setters.Add(new Setter(TextBox.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(TextBox.PaddingProperty, new Thickness(5)));
            style.Setters.Add(new Setter(TextBox.VerticalContentAlignmentProperty, VerticalAlignment.Top));

            // --- 关键修改：垂直对齐 ---
            style.Setters.Add(new Setter(TextBox.VerticalContentAlignmentProperty,
                leftAlign ? VerticalAlignment.Top : VerticalAlignment.Center));

            style.Setters.Add(new Setter(TextBox.HorizontalContentAlignmentProperty,
                leftAlign ? HorizontalAlignment.Left : HorizontalAlignment.Center));


            // --- 设置最大高度并允许滚动 ---
            style.Setters.Add(new Setter(TextBox.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));
            if (leftAlign)
            {
                style.Setters.Add(new Setter(TextBox.MinHeightProperty, 40.0));  // 编辑时给个舒适的起步高度
                style.Setters.Add(new Setter(TextBox.MaxHeightProperty, 200.0)); // 限制最高 200，超过则内部滚动
            }


            style.Setters.Add(new Setter(TextBox.HorizontalContentAlignmentProperty, HorizontalAlignment.Left));
            return style;
        }

        private Style CreateElementStyle(bool leftAlign, string colName)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.FontSizeProperty, 13.0));

            var toolTipStyle = this.TryFindResource("ScrollableToolTipStyle") as Style;


            var jsonConverter = this.FindResource("JsonObjectConverter") as IValueConverter;

            if (toolTipStyle != null)
            {
                // 1. 明确使用类的全名创建对象，避免与属性名冲突
                var tt = new System.Windows.Controls.ToolTip
                {
                    Style = toolTipStyle
                };

                // 绑定也加上转换器
                var ttBinding = new Binding($"[{colName}]") { Converter = jsonConverter };
                BindingOperations.SetBinding(tt, System.Windows.Controls.ToolTip.ContentProperty, ttBinding);

                style.Setters.Add(new Setter(TextBlock.ToolTipProperty, tt));
                style.Setters.Add(new Setter(ToolTipService.ShowDurationProperty, 30000));
            }
            else
            {
                style.Setters.Add(new Setter(TextBlock.ToolTipProperty, new Binding($"[{colName}]")));
            }


            //style.Setters.Add(new Setter(TextBlock.ToolTipProperty, new Binding($"[{colName}]")));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.None));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
            style.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(5)));
            style.Setters.Add(new Setter(TextBlock.LineHeightProperty, 20.0));
            style.Setters.Add(new Setter(TextBlock.MaxHeightProperty, 120.0));
            style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Top));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, leftAlign ? TextAlignment.Left : TextAlignment.Center));


            // --- 关键修改：根据是否是宽列决定垂直对齐 ---
            style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty,
                leftAlign ? VerticalAlignment.Top : VerticalAlignment.Center));

            // 水平对齐：宽列左对齐，普通列居中
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,
                leftAlign ? TextAlignment.Left : TextAlignment.Center));

            return style;
        }

        private static int GetColumnPriority(string colName)
        {
            // 定义核心列的顺序
            return colName switch
            {
                "序号" => 10,
                "用例编号" => 20,
                "用例名称" => 30,
                "用例级别" => 40,
                "功能模块" => 50,
                "正常/异常" => 60,
                "预置条件" => 70,
                "步骤描述" => 80,
                "预期输出" => 90,
                "状态" => 100,
                "执行时间" => 110,
                "执行耗时" => 120,
                "执行结果详情" => 130,
                "元数据" => 140, // 元数据通常放在最后
                _ => 70   // 其他未知列放在中间靠后的位置
            };
        }

        public void BuildDynamicColumns(List<string> columnNames)
        {
            if (columnNames == null) return;

            // --- 关键：按照定义的优先级对列名进行排序 ---
            var sortedColumnNames = columnNames
                .OrderBy(name => GetColumnPriority(name))
                .ToList();

            TestResultDataGrid.Columns.Clear();

            var centerEditing = CreateEditingStyle(leftAlign: false);

            var leftEditing = CreateEditingStyle(leftAlign: true);

            var jsonConverter = this.FindResource("JsonObjectConverter") as IValueConverter;

            foreach (var colName in sortedColumnNames)
            {
                var type = GetColumnType(colName);
                var isWide = type == ColumnType.Wide;


                var binding = new Binding($"[{colName}]") { Mode = BindingMode.TwoWay };

                // --- 关键修改：如果是元数据列，挂载转换器 ---
                if (colName == "元数据" || colName.Contains("Json"))
                {
                    binding.Converter = jsonConverter;
                }

                var column = new DataGridTextColumn
                {
                    Header = colName,
                    //Binding = new Binding($"[{colName}]") { Mode = BindingMode.TwoWay },
                    Binding = binding, // 使用带转换器的绑定
                    Width = GetColumnWidth(type),
                    MinWidth = type == ColumnType.Narrow ? 50 : 80,
                    ElementStyle = isWide ? CreateElementStyle(leftAlign: true, colName) : CreateElementStyle(leftAlign: false, colName),
                    EditingElementStyle = isWide ? leftEditing : centerEditing
                };

                TestResultDataGrid.Columns.Add(column);
            }
        }

        #region 编辑测试用例

        private void TestCaseDataGrid_PreparingCellForEdit111(object sender, DataGridPreparingCellForEditEventArgs e)
        {
            // 长文本列编辑时撑高行
            var colName = e.Column.Header?.ToString() ?? "";
            if (GetColumnType(colName) == ColumnType.Wide)
            {
                if (e.Row != null)
                {
                    e.Row.MinHeight = 50;
                }
            }

            // 聚焦 TextBox
            if (e.EditingElement is TextBox tb)
            {
                tb.Focus();
                tb.CaretIndex = tb.Text.Length;
            }
        }

        private void TestCaseDataGrid_PreparingCellForEdit(object sender, DataGridPreparingCellForEditEventArgs e)
        {
            var colName = e.Column.Header?.ToString() ?? "";
            if (GetColumnType(colName) == ColumnType.Wide)
            {
                // 稍微调大一点最小行高，但不要强行设置很大的值
                if (e.Row != null)
                {
                    e.Row.MinHeight = 60;
                }
            }

            if (e.EditingElement is TextBox tb)
            {
                tb.Focus();
                tb.CaretIndex = tb.Text.Length;

                // 解决在 DataGrid 内部 TextBox 无法通过滚轮滚动的常见问题
                tb.PreviewMouseWheel += (s, args) =>
                {
                    var scv = GetVisualChild<ScrollViewer>(tb);
                    if (scv != null)
                    {
                        if (args.Delta > 0) scv.LineUp(); else scv.LineDown();
                        args.Handled = true;
                    }
                };
            }
        }

        // 查找 TextBox 内部的 ScrollViewer
        private T GetVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child != null && child is T t) return t;
                var childOfChild = GetVisualChild<T>(child);
                if (childOfChild != null) return childOfChild;
            }
            return null;
        }

        // 编辑结束恢复行高
        private void TestCaseDataGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.Row != null)
                e.Row.MinHeight = 45; // 恢复默认最小行高
        }

        private void TestCaseDataGrid_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 只处理 Enter 键
            if (e.Key == Key.Enter)
            {
                // 1. 找到当前正在编辑并拥有焦点的控件
                // 在 DataGrid 编辑时，焦点通常就在内部的 TextBox 上
                if (Keyboard.FocusedElement is TextBox textBox)
                {
                    // 2. 检查这个 TextBox 是否允许换行 (我们在 Style 里设置过)
                    if (textBox.AcceptsReturn)
                    {
                        // 3. 关键：手动在光标位置插入换行符
                        int caretIndex = textBox.CaretIndex;

                        // 使用 SelectedText 插入可以支持撤销操作，且能处理选中文本后的替换
                        textBox.SelectedText = Environment.NewLine;

                        // 4. 重置光标位置
                        textBox.CaretIndex = caretIndex + Environment.NewLine.Length;

                        // 5. 极其重要：标记事件已处理
                        // 这将阻止 DataGrid 接收到 Enter 键，从而不会提交编辑或跳到下一行
                        e.Handled = true;
                    }
                }
            }
        }

        #endregion
    }
}
