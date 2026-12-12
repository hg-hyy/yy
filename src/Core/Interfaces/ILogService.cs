using Core.Models;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;


namespace Core.Interfaces;

public interface ILogService
{
    ObservableCollection<LogModel> Logs { get; }
    ObservableCollection<LogModel> Issues { get; }

    bool IsDevelopmentMode { get; }
    int ErrorCount { get; }
    int WarningCount { get; }
    int InfoCount { get; }

    // 基础日志
    void AddLog(string step, string message, string type = "info",
        LogSource source= LogSource.System,
        [CallerMemberName] string memberName = "",
        [CallerFilePath] string sourceFilePath = "",
        [CallerLineNumber] int sourceLineNumber = 0);

    // 进度日志
    LogModel AddProgressLog(string step, string message);

    // 操作
    void Clear();
    void SaveLogsToFile(IEnumerable<LogModel> logsToSave, string filePath);
}

