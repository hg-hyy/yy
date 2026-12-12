using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.Xaml.Behaviors;
using System.Windows;
using System.Windows.Input;
using System.Xml;

namespace Shared.Behaviors;

public sealed class AvalonEditBehaviour : Behavior<TextEditor>
{
    public static readonly DependencyProperty CodeTextProperty =
        DependencyProperty.Register(nameof(CodeText), typeof(string), typeof(AvalonEditBehaviour),
        new FrameworkPropertyMetadata(default(string), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, PropertyChangedCallback));

    public string Language { get; set; }

    // 定义一个依赖属性，用于将位置字符串传出（绑定到 ViewModel 或其他控件）
    public static readonly DependencyProperty CaretPositionStringProperty =
        DependencyProperty.Register(nameof(CaretPositionString), typeof(string), typeof(AvalonEditBehaviour), new PropertyMetadata("Ln 1, Col 1"));



    // 定义一个依赖属性用于显示选区信息
    public static readonly DependencyProperty SelectionInfoProperty =
        DependencyProperty.Register(nameof(SelectionInfo), typeof(string), typeof(AvalonEditBehaviour), new PropertyMetadata(string.Empty));


    // 定义依赖属性，开启双向绑定 (BindsTwoWayByDefault)
    public static readonly DependencyProperty HasSelectionProperty =
        DependencyProperty.Register(nameof(HasSelection), typeof(bool), typeof(AvalonEditBehaviour),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public bool HasSelection
    {
        get => (bool)GetValue(HasSelectionProperty);
        set => SetValue(HasSelectionProperty, value);
    }

    public string SelectionInfo
    {
        get => (string)GetValue(SelectionInfoProperty);
        set => SetValue(SelectionInfoProperty, value);
    }

    public string CaretPositionString
    {
        get => (string)GetValue(CaretPositionStringProperty);
        set => SetValue(CaretPositionStringProperty, value);
    }

    public string CodeText
    {
        get { return (string)GetValue(CodeTextProperty); }
        set { SetValue(CodeTextProperty, value); }
    }

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject != null)
        {
            UpdateHighlighting(); // 初始化高亮
            AssociatedObject.TextChanged += AssociatedObjectOnTextChanged;
            AssociatedObject.TextArea.SelectionChanged += TextArea_SelectionChanged;
            AssociatedObject.TextArea.Caret.PositionChanged += Caret_PositionChanged;
            AssociatedObject.PreviewMouseWheel += AssociatedObject_PreviewMouseWheel;
        }
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        if (AssociatedObject != null)
        {
            AssociatedObject.TextChanged -= AssociatedObjectOnTextChanged;
            AssociatedObject.TextArea.Caret.PositionChanged -= Caret_PositionChanged;
            AssociatedObject.TextArea.SelectionChanged -= TextArea_SelectionChanged;
            AssociatedObject.PreviewMouseWheel -= AssociatedObject_PreviewMouseWheel;
        }
    }

    private void AssociatedObject_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 检查是否按住了 Ctrl 键
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            double fontSize = AssociatedObject.FontSize;
            if (e.Delta > 0)
            {
                // 向上滚动，放大
                if (fontSize < 25) fontSize += 1;
            }
            else
            {
                // 向下滚动，缩小
                if (fontSize > 10) fontSize -= 1;
            }

            AssociatedObject.FontSize = fontSize;

            // 关键：如果你的 ViewModel 绑定了 FontSize，通过这种方式更新它
            // 或者在 XAML 中将 FontSize 绑定设置为 Mode=TwoWay
            e.Handled = true; // 禁止滚动条滚动
        }
    }
    private void TextArea_SelectionChanged(object sender, EventArgs e)
    {
        if (AssociatedObject == null) return;

        var selection = AssociatedObject.TextArea.Selection;
        bool hasSel = !selection.IsEmpty && selection.Length > 0;

        if (HasSelection != hasSel) HasSelection = hasSel;

        if (hasSel)
        {
            // 计算选中的行数
            int lineCount = 0;
            foreach (var segment in selection.Segments)
            {
                var startLine = AssociatedObject.Document.GetLineByOffset(segment.StartOffset).LineNumber;
                var endLine = AssociatedObject.Document.GetLineByOffset(segment.EndOffset).LineNumber;
                lineCount += (endLine - startLine + 1);
            }

            // 格式：已选择 15 个字符 (2 行)
            SelectionInfo = $"已选择 {selection.Length} 字符" + (lineCount > 1 ? $" ({lineCount} 行)" : "");
        }
        else
        {
            SelectionInfo = string.Empty;
        }
    }


    // 2. 实现 Markdown 高亮加载逻辑


    private void UpdateHighlighting()
    {
        if (AssociatedObject == null) return;

        if (string.IsNullOrEmpty(Language) || Language.Equals("Text", StringComparison.OrdinalIgnoreCase))
        {
            AssociatedObject.SyntaxHighlighting = null;
            return;
        }

        if (Language.Equals("Markdown", StringComparison.OrdinalIgnoreCase))
        {
            ApplyMarkdownHighlighting();
        }
        else
        {
            // 默认尝试从 AvalonEdit 内置库加载 (C#, Xml, HTML 等)
            AssociatedObject.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition(Language);
        }
    }
    private void ApplyMarkdownHighlighting()
    {
        try
        {
            // 这里的路径必须与你的项目资源路径完全一致
            // 确保 MarkDown.xshd 的 "生成操作" (Build Action) 设置为 "Resource"
            var uri = new Uri("pack://application:,,,/Shared;component/Resources/MarkDownWithFontSize.xshd");
            var streamInfo = Application.GetResourceStream(uri);

            if (streamInfo != null)
            {
                using (XmlReader reader = XmlReader.Create(streamInfo.Stream))
                {
                    AssociatedObject.SyntaxHighlighting = HighlightingLoader.Load(reader, HighlightingManager.Instance);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("加载Markdown高亮失败: " + ex.Message);
            // 备选方案：尝试加载内置的 HTML（因为 MD 类似 HTML）
            AssociatedObject.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("HTML");
        }
    }

    private void AssociatedObjectOnTextChanged(object sender, EventArgs eventArgs)
    {
        if (sender is TextEditor textEditor)
        {
            if (textEditor.Document != null)
                CodeText = textEditor.Document.Text;
        }
    }

    private void Caret_PositionChanged(object sender, System.EventArgs e)
    {
        if (AssociatedObject == null) return;

        var caret = AssociatedObject.TextArea.Caret;
        // 更新属性：Line 和 Column 都是从 1 开始的
        CaretPositionString = $"Ln {caret.Line}, Col {caret.Column}";
    }

    private static void PropertyChangedCallback(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        var behavior = dependencyObject as AvalonEditBehaviour;
        // 1. 使用安全转换并检查关联对象
        if (behavior?.AssociatedObject == null) return;

        var editor = behavior.AssociatedObject;
        if (editor.Document == null) return;

        // 2. 【核心修复】：安全地获取新值，如果为 null 则转为空字符串
        string newValue = e.NewValue?.ToString() ?? string.Empty;

        // 3. 性能优化：只有当内容真正发生变化时才更新文本
        // 这样可以避免光标在没必要的情况下跳动，也能防止潜在的死循环
        if (editor.Document.Text != newValue)
        {
            // 记录当前光标偏移量
            int caretOffset = editor.CaretOffset;

            editor.Document.Text = newValue;

            // 4. 恢复光标位置（增加长度安全检查）
            if (caretOffset <= editor.Document.TextLength)
            {
                editor.CaretOffset = caretOffset;
            }
            else
            {
                // 如果新内容变短了，将光标移到末尾
                editor.CaretOffset = editor.Document.TextLength;
            }
        }
    }
}

