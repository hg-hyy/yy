using Core.Models;
using System.Windows;
using System.Windows.Controls;


namespace Shared.Helpers;

public class ChatMessageTemplateSelector : DataTemplateSelector
{
    public DataTemplate UserTemplate { get; set; }
    public DataTemplate AiTemplate { get; set; }
    public DataTemplate SystemTemplate { get; set; }
    public DataTemplate ToolTemplate { get; set; }
    public DataTemplate TypingTemplate { get; set; }

    /*    public override DataTemplate SelectTemplate(object item, DependencyObject container)
        {
            if (item is not ChatItem msg) return base.SelectTemplate(item, container);

            if (msg.IsTyping) return TypingTemplate;
            if (msg.IsSystem) return SystemTemplate;
            if (msg.IsUser) return UserTemplate;
            return AiTemplate;
        }*/


    public override DataTemplate SelectTemplate(object item, DependencyObject container)
    {
        if (item is not ChatItem msg) return base.SelectTemplate(item, container);

        if (msg.IsSystem) return SystemTemplate;
        if (msg.IsUser) return UserTemplate;
        if (msg.IsTool) return ToolTemplate;
        // 统一返回 AI 模板，内部再去判断是否显示“思考中”
        return AiTemplate;
    }
}
