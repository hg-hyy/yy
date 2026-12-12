using Core.Services;
using Core.Helpers;

namespace Core.Helpers;

/// <summary>
/// ★ 2026-10-20：跨层诊断日志（Agent → UI 链路排错用）。
/// in-app 的 LogService 面板用户不一定开着/找得到，文件日志可以直接读。
/// 输出：<程序目录>\TestStudio\logs\teststudio-agent-debug.log（按天轮转，跨天归档）。
/// </summary>
public static class AgentDebugLog
{
    private const string FileName = "teststudio-agent-debug.log";

    public static void Write(string category, string message)
    {
        AppLogFiles.AppendLine(FileName, $"{DateTime.Now:HH:mm:ss.fff} [{category}] {message}");
    }
}
