namespace Core.Models;

/// <summary>
/// 服务端知识库的 HTTP 直连配置（见 test_daily_report/docs/Agent-HTTP直连开发指南.md）。
/// 四个工具 search → read → verify 都从这里读地址与凭据；凭据只放进请求 header。
/// </summary>
public class KbHttpConfig
{
    /// <summary>Base URL。留空 = 环境变量 KB_HTTP_BASE 或默认本机地址；实际请求会拼 /capabilities 等。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>推荐：本人签发的委托令牌 dgt_...（可撤、有效期短、审计能追到人）。</summary>
    public string DelegationToken { get; set; } = "";

    /// <summary>兼容/应急：程序密钥 agt_...，客户范围是 *，不要在多人桌面端默认使用。</summary>
    public string ApiKeyToken { get; set; } = "";

    /// <summary>单次请求预算（秒）。guide 示例是 90s；工具自身不做盲目重试。</summary>
    public int TimeoutSeconds { get; set; } = 90;
}
