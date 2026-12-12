using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Core.Models;

public class McpToolInfo
{
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("description")] public string Description { get; set; } = "";
    [JsonProperty("inputSchema")] public JObject? InputSchema { get; set; }
}
