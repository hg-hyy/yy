namespace Core.Models;

/// <summary>
/// 协同执行协议（2026-11-22）。
///
/// <para><b>为什么需要协议而不是直接调用</b>：执行链在桌面产品的 <c>TestRunViewModel</c> 里
/// （4907 行，与界面、失败放行、截图证据强耦合），独立宿主里没有执行器 ——
/// <c>TestBridgeProvider.SendCommandAsync</c> 发出去没人接。所以"网页上跑用例"只能是
/// **宿主把请求转给开着的桌面产品**，由它真正执行。</para>
///
/// <para>传输用命名管道（不占端口、不过防火墙），一行一个 JSON。</para>
/// </summary>
/// <param name="Id">请求 id（日志关联用）。</param>
/// <param name="Op"><c>run</c> / <c>status</c> / <c>stop</c> / <c>open</c>。</param>
/// <param name="Cases">要跑的用例集名称；空或 <c>*</c> ＝ 全部。</param>
/// <param name="Unattended">无人值守：失败直接判红继续，不弹人工面板。</param>
/// <param name="WaitSeconds">最多等多久（超时不算失败，之后用 status 查）。</param>
/// <param name="FilePath">
/// <c>open</c> 操作要打开的文件的完整物理路径。
/// ★ 2026-12-05：独立宿主（CLI）没有 WPF 界面，OpenResource 发布进程内事件没人接 ——
/// 表现是工具回「成功」但编辑器毫无反应。改为走这条管道转给桌面产品在 UI 线程真正打开。
/// 放在最后且有默认值，避免影响 run/status/stop 三处既有构造。
/// </param>
public sealed record RemoteExecRequest(
    string Id,
    string Op,
    string[]? Cases = null,
    bool Unattended = true,
    int WaitSeconds = 90,
    string? FilePath = null);

/// <summary>
/// 协同执行的响应。<see cref="Message"/> 是给模型/用户看的整句说明，
/// 其余字段是为了让调用方不必解析自然语言。
/// </summary>
public sealed record RemoteExecResponse(
    string Id,
    bool Ok,
    bool Running,
    string Message,
    int Total = 0,
    int Passed = 0,
    int Failed = 0,
    int Skipped = 0,
    int Completed = 0)
{
    public static RemoteExecResponse Fail(string id, string message)
        => new(id, false, false, message);
}

/// <summary>协同执行的管道名（两端共用同一常量，改名必须同步升级两端）。</summary>
public static class RemoteExecPipe
{
    public const string Name = "TestStudio.Exec.v1";
}
