namespace Core.Models;

public class GenerationResult
{
    public bool IsSuccess { get; set; }
    public string Message { get; set; } = "";
    public string? FilePath { get; set; }
    public string? FileName { get; set; }
    public long FileSize { get; set; }
    public string? Summary { get; set; } // 内容摘要，例如：“包含 15 条用例”

    /// <summary>
    /// 本次运行使用的 checkpoint 会话 id（为空＝没启用 checkpoint）。
    ///
    /// <para>调用方把它记进任务账，重启后就能用 <c>ResumeAsync(同 id)</c> 接着跑——
    /// 这是"进程被杀 / 挂着审批时重启"后唯一能还原现场的依据。</para>
    /// </summary>
    public string? CheckpointSessionId { get; set; }
}
