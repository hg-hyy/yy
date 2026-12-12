namespace Tools.Services;

/// <summary>
/// 安全扫描工具的进程级登记表（2026-11-05）。
///
/// <para><b>背景</b>：`Tools/Services/SecurityScanTools.cs`（1943 行）早就实现了 38 个安全工具方法
/// （GVM 12 / AWVS 20 / AppScan 3 / Nmap / Nuclei / ClamAV / 综合报告），
/// 但 `SecurityToolsProvider` 是整段注释的草稿 —— 工具写好了，从没挂到 Agent 上。</para>
///
/// <para><b>为什么登记表而不是构造注入</b>：服务由 SecurityModule（Prism 模块）注册，
/// 而 AgentFactory 的构造签名一改，所有手工 new 它的测试/探针都会编译失败；
/// 更麻烦的是模块加载顺序 —— 没加载时 Agent 构造会直接抛。这里改成"模块初始化时绑定实例"，
/// Agent 侧只读：没绑定就当没有这些工具，产品照常启动。</para>
///
/// <para><b>只存实例不存 AIFunction</b>：Tools 项目不引用 Microsoft.Extensions.AI，
/// 工具包装（AIFunctionFactory / 审批）统一在 Agent 侧做。</para>
/// </summary>
public static class SecurityToolsRegistry
{
    /// <summary>已绑定的工具逻辑实例；null = 安全模块未加载。</summary>
    public static SecurityScanTools? Logic { get; private set; }

    public static bool IsAvailable => Logic != null;

    /// <summary>由 SecurityModule.OnInitialized 调用（那时容器里的服务实例已就绪）。</summary>
    public static void Bind(SecurityScanTools? logic) => Logic = logic;
}
