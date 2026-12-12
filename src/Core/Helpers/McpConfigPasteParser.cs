using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Core.Helpers;

/// <summary>一条从粘贴的 JSON 里识别出的 MCP 服务器配置。</summary>
public sealed class McpPasteEntry
{
    public string Name { get; init; } = "";
    public string Transport { get; init; } = "stdio";
    public string Command { get; init; } = "";
    public string[] Args { get; init; } = Array.Empty<string>();
    public string Url { get; init; } = "";
    public Dictionary<string, string> Headers { get; init; } = new();
    public Dictionary<string, string> Env { get; init; } = new();
}

/// <summary>
/// ★ 2026-11-28：AI 配置面板「粘贴即导入」的解析层。
/// 接受 Cursor / Claude Desktop 风格的 {"mcpServers": {...}}，也接受单个服务器对象
/// （直接含 command 或 url）。只做解析和基础校验，不落盘、不记日志（避免把 Header 里的
/// token 写进日志）。
/// </summary>
public static class McpConfigPasteParser
{
    public static (bool ok, IReadOnlyList<McpPasteEntry> entries, string error) Parse(string? json)
    {
        var text = json?.Trim() ?? "";
        if (text.Length == 0)
            return (false, Array.Empty<McpPasteEntry>(), "请先粘贴 MCP 配置 JSON");

        JObject root;
        try
        {
            root = JObject.Parse(text);
        }
        catch (Exception ex)
        {
            return (false, Array.Empty<McpPasteEntry>(), $"JSON 格式错误：{ex.Message}");
        }

        var entries = new List<McpPasteEntry>();

        if (root["mcpServers"] is JObject servers)
        {
            foreach (var prop in servers.Properties())
            {
                if (prop.Value is not JObject cfg)
                    return (false, Array.Empty<McpPasteEntry>(), $"[{prop.Name}] 服务器配置必须是对象");

                var (entry, error) = ParseEntry(prop.Name, cfg);
                if (!string.IsNullOrEmpty(error))
                    return (false, Array.Empty<McpPasteEntry>(), error);
                entries.Add(entry!);
            }
        }
        else if (root["command"] != null || root["url"] != null)
        {
            var name = root["name"]?.ToString().Trim();
            if (string.IsNullOrEmpty(name)) name = "MCP 服务器";

            var (entry, error) = ParseEntry(name, root);
            if (!string.IsNullOrEmpty(error))
                return (false, Array.Empty<McpPasteEntry>(), error);
            entries.Add(entry!);
        }
        else
        {
            return (false, Array.Empty<McpPasteEntry>(),
                "未找到 mcpServers，且配置里没有 command / url");
        }

        if (entries.Count == 0)
            return (false, Array.Empty<McpPasteEntry>(), "配置里没有可导入的服务器");

        return (true, entries, "");
    }

    private static (McpPasteEntry? entry, string error) ParseEntry(string name, JObject cfg)
    {
        var url = cfg["url"]?.ToString().Trim();
        if (!string.IsNullOrEmpty(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return (null, $"[{name}] url 必须是 http/https 绝对地址");
            }

            return (new McpPasteEntry
            {
                Name = name,
                Transport = "sse",
                Url = url,
                Headers = ToStringMap(cfg["headers"])
            }, "");
        }

        var command = cfg["command"]?.ToString().Trim();
        if (string.IsNullOrEmpty(command))
            return (null, $"[{name}] 缺少 command 或 url");

        var args = cfg["args"] is JArray arr
            ? arr.Select(a => a.ToString()).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray()
            : Array.Empty<string>();

        return (new McpPasteEntry
        {
            Name = name,
            Transport = "stdio",
            Command = command,
            Args = args,
            Env = ToStringMap(cfg["env"])
        }, "");
    }

    private static Dictionary<string, string> ToStringMap(JToken? token)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (token is not JObject obj) return result;

        foreach (var prop in obj.Properties())
        {
            // Header/Env 的值应当是标量；嵌套结构不猜，避免把整个 JSON 塞进一个值
            if (prop.Value.Type is JTokenType.Object or JTokenType.Array) continue;
            result[prop.Name] = prop.Value.ToString();
        }
        return result;
    }
}
