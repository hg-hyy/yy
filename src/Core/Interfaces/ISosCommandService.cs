using Core.Models;

namespace Core.Interfaces;

public interface ISosCommandService
{
    SosConfig Config { get; set; }

    Task<SosCommandResult> GetDatabasesAsync();
    Task<SosCommandResult> GetProjectTreeAsync(string project);
    Task<SosCommandResult> GetFileListAsync(string project);

    /// <summary>
    /// 按文件名在指定项目（含全部子项目）下搜索。pattern 支持 * ? 通配符或正则。
    /// 结果在 <see cref="SosCommandResult.Data"/> 里是 <c>SosSearchOutcome</c>。
    /// </summary>
    Task<SosCommandResult> SearchFilesAsync(string project, string pattern, int maxProjects = 2000, int maxHits = 300);
    Task<SosCommandResult> GetFileAsync(string project, string file, string workdir, string? revision = null);
    Task<SosCommandResult> GetProjectAsync(string project, string? workdir = null, string? label = null, bool recursive = false, bool skipWritable = false);
    Task<SosCommandResult> CheckOutFileAsync(string project, string file, string workdir);
    Task<SosCommandResult> CheckOutProjectAsync(string project, string? workdir = null, bool recursive = false);
    Task<SosCommandResult> CheckInFileAsync(string project, string file, string? workdir = null, string? log = null);
    Task<SosCommandResult> CheckInProjectAsync(string project, string? workdir = null, bool recursive = false, string? log = null);
    Task<SosCommandResult> UndoCheckOutAsync(string project, string file, string? workdir = null);
    Task<SosCommandResult> UndoProjectCheckoutAsync(string project, string? workdir = null, bool recursive = false);
    Task<SosCommandResult> GetFileHistoryAsync(string project, string file);

    /// <summary>117 项目级历史。体是「项目 / 用户 / 日期」三行一块，没有版本号和备注。</summary>
    Task<SosCommandResult> GetProjectHistoryAsync(string project);
    Task<SosCommandResult> GetFileInfoAsync(string project, string file);
    Task<SosCommandResult> AddFileAsync(string project, string file, string? workdir = null, string? log = null);
    Task<SosCommandResult> AddFolderAsync(string project, string workdir, bool recursive = false);
    Task<SosCommandResult> CreateProjectAsync(string project, string? log = null);
    Task<SosCommandResult> AddLabelAsync(string project, string label, string? log = null);
    Task<SosCommandResult> DeleteAsync(string project, string? file = null, bool permanent = false);
    Task<SosCommandResult> RenameAsync(string fullPath, string newName);
    Task<SosCommandResult> ShareFileAsync(string project, string file, string shareTo, bool branch = false, string? log = null);
    Task<SosCommandResult> ShareProjectAsync(string project, string shareTo, bool branch = false, string? log = null);

    // 获取已删除列表 (VSS 的回收站)
    Task<SosCommandResult> GetDeletedItemsAsync(string project);
    
    // 恢复文件
    Task<SosCommandResult> RecoverAsync(string project, string fileName);
    
    // 彻底销毁 (Purge)
    Task<SosCommandResult> PurgeAsync(string project, string fileName,string isPermanent = "true");

    Task<SosCommandResult> GetFileToTempAsync(string project, string file, string tempDir, string version);
}

