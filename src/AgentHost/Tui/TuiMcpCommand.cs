namespace AgentHost.Tui;

/// <summary><c>/mcp</c> 的子命令。</summary>
internal sealed record McpCommand(string Action, string Target = "");

/// <summary>
/// <c>/mcp</c> 解析（2026-12-10）。
///
/// <para>单独抽出来是为了把"参数写错了会怎样"钉死：终端里手滑输错一个字，
/// 最糟的结果不是提示错误，而是**悄悄什么都没做**——用户还以为服务器停了。</para>
/// </summary>
internal static class TuiMcpCommand
{
    /// <summary>动作名统一小写，目标保留原样（技能 ID 大小写敏感）。</summary>
    public static bool TryParse(string? arg, out McpCommand command)
    {
        command = new McpCommand("list");
        var text = arg?.Trim() ?? "";
        if (text.Length == 0) return true;

        var space = text.IndexOfAny(new[] { ' ', '\t' });
        var verb = (space < 0 ? text : text[..space]).ToLowerInvariant();
        var target = space < 0 ? "" : text[(space + 1)..].Trim().Trim('"', '\'');

        if (verb is "list" or "ls")
        {
            command = new McpCommand("list");
            return target.Length == 0;
        }

        if (verb is "start" or "stop" or "restart")
        {
            if (target.Length == 0) return false;
            command = new McpCommand(verb, target);
            return true;
        }

        return false;
    }
}
