using ICSharpCode.AvalonEdit.Folding;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace TestModule.Views;


/// <summary>
/// ApiTester.xaml 的交互逻辑
/// </summary>
public partial class ApiTestView : UserControl
{

    FoldingManager foldingManager = null;

    public ApiTestView()
    {
        InitializeComponent();
        SetupEventHandlers();
        foldingManager = FoldingManager.Install(BodyEditor.TextArea);
    }


    private void BtnFormat_Click(object sender, RoutedEventArgs e)
    {
        if (TryFormatJson(BodyEditor.Text, cmbIndent.SelectedIndex, compact: false, out var formatted))
        {
            BodyEditor.Text = formatted;
            statusText.Text = $"格式化成功 | 字符数: {formatted.Length}";
        }
        else
        {
            statusText.Text = "格式化失败：JSON语法错误";
        }
    }

    private void BtnCompact_Click(object sender, RoutedEventArgs e)
    {
        if (TryFormatJson(BodyEditor.Text, cmbIndent.SelectedIndex, compact: true, out var compact))
        {
            BodyEditor.Text = compact;
            statusText.Text = $"已压缩 | 字符数: {compact.Length}";
        }
        else
        {
            statusText.Text = "压缩失败：JSON语法错误";
        }
    }

    private void BtnValidate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(BodyEditor.Text))
        {
            statusText.Text = "内容为空";
            return;
        }

        statusText.Text = IsValidJson(BodyEditor.Text) ? "✓ JSON格式有效" : "✗ JSON格式无效";
    }

    private void ResponseFormat_Click(object sender, RoutedEventArgs e)
    {
        if (TryFormatJson(ResponseEditor.Text, cmbIndent1.SelectedIndex, compact: false, out var formatted))
        {
            ResponseEditor.Text = formatted;
            statusText1.Text = $"格式化成功 | 字符数: {formatted.Length}";
        }
        else
        {
            statusText1.Text = "格式化失败：JSON语法错误";
        }
    }

    private void ResponseCompact_Click(object sender, RoutedEventArgs e)
    {
        if (TryFormatJson(ResponseEditor.Text, cmbIndent1.SelectedIndex, compact: true, out var compact))
        {
            ResponseEditor.Text = compact;
            statusText1.Text = $"已压缩 | 字符数: {compact.Length}";
        }
        else
        {
            statusText1.Text = "压缩失败：JSON语法错误";
        }
    }

    private void ResponseValidate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ResponseEditor.Text))
        {
            statusText1.Text = "内容为空";
            return;
        }

        statusText1.Text = IsValidJson(ResponseEditor.Text) ? "✓ JSON格式有效" : "✗ JSON格式无效";
    }

    private static bool IsValidJson(string text)
    {
        try
        {
            JToken.Parse(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 用 JsonTextWriter 重排缩进，避免对字符串内容做 Replace 导致内容被破坏
    private static bool TryFormatJson(string text, int indentMode, bool compact, out string result)
    {
        result = text;

        if (string.IsNullOrWhiteSpace(text)) return false;

        try
        {
            var token = JToken.Parse(text);

            if (compact)
            {
                result = token.ToString(Formatting.None);
                return true;
            }

            using var writer = new StringWriter();
            using (var jsonWriter = new JsonTextWriter(writer)
            {
                Formatting = Formatting.Indented,
                CloseOutput = false
            })
            {
                switch (indentMode)
                {
                    case 1:
                        jsonWriter.Indentation = 4;
                        jsonWriter.IndentChar = ' ';
                        break;
                    case 2:
                        jsonWriter.Indentation = 1;
                        jsonWriter.IndentChar = '\t';
                        break;
                    default:
                        jsonWriter.Indentation = 2;
                        jsonWriter.IndentChar = ' ';
                        break;
                }

                token.WriteTo(jsonWriter);
            }

            result = writer.ToString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void SetupEventHandlers()
    {
        BodyEditor.TextArea.Caret.PositionChanged += (s, e) => UpdatePosition(BodyEditor, positionText);
        ResponseEditor.TextArea.Caret.PositionChanged += (s, e) => UpdatePosition(ResponseEditor, positionText1);
    }

    private static void UpdatePosition(ICSharpCode.AvalonEdit.TextEditor editor, TextBlock target)
    {
        var location = editor.Document.GetLocation(editor.CaretOffset);
        target.Text = $"Ln {location.Line}, Col {location.Column}";
    }

    private void CloseMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (foldingManager == null) return;
        var isFrist = true;
        foreach (var item in foldingManager.AllFoldings)
        {
            if (isFrist)
            {
                isFrist = false;
                continue;
            }
            item.IsFolded = true;
        }
    }

    private void OpenMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (foldingManager == null) return;
        foreach (var item in foldingManager.AllFoldings)
        {
            item.IsFolded = false;
        }
    }
}
