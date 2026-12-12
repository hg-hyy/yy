using Core.Interfaces;
using Core.Models;
using System.Text;

namespace Tools.Services;

public class SosCommandService : ISosCommandService
{
    public SosConfig Config { get; set; } = new();

    public SosCommandService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    #region 命令

    public Task<SosCommandResult> GetDeletedItemsAsync(string project)
    => ExecuteAsync("GetDeletedList", new() { { "-project", project } });

    public Task<SosCommandResult> RecoverAsync(string project, string fileName)
        => ExecuteAsync("Undelete", new() { { "-project", project }, { "-file", fileName } });

    public Task<SosCommandResult> PurgeAsync(string project, string fileName, string isPermanent = "true")
        // 自研路径走 128（彻底销毁）
        => ExecuteAsync("Purge", new() { { "-project", project }, { "-file", fileName }, { "-permanent", isPermanent } });

    public Task<SosCommandResult> GetDatabasesAsync()
        => ExecuteAsync("GetDatabases", new() { { "-server", Config.Server } }, skipAuth: true);

    public Task<SosCommandResult> GetProjectTreeAsync(string project)
        => ExecuteAsync("GetProjectTree", new() { { "-project", project } });

    public Task<SosCommandResult> GetFileListAsync(string project)
        => ExecuteAsync("GetFileList", new() { { "-project", project } });

    public Task<SosCommandResult> SearchFilesAsync(string project, string pattern, int maxProjects = 2000, int maxHits = 300)
        => ExecuteAsync("SearchFiles", new()
        {
            { "-project", project },
            { "-pattern", pattern },
            { "-maxprojects", maxProjects.ToString() },
            { "-maxhits", maxHits.ToString() }
        });

    // 获取文件到指定路径（不改变工作目录）
    public Task<SosCommandResult> GetFileToTempAsync(string project, string file, string tempDir, string version)
        => ExecuteAsync("GetFile", new() {
        { "-project", project }, { "-file", file },
        { "-workdir", tempDir }, { "-revision", version }
        });

    public Task<SosCommandResult> GetFileAsync(string project, string file, string workdir, string? revision = null)
        => ExecuteAsync("GetFile", new()
        {
            { "-project", project }, { "-file", file },
            { "-workdir", workdir }, { "-revision", revision }
        });

    public Task<SosCommandResult> GetProjectAsync(string project, string? workdir = null, string? label = null, bool recursive = false, bool skipWritable = false)
        => ExecuteAsync("GetProject", new()
        {
            { "-project", project }, { "-workdir", workdir },
            { "-label", label }, { "-recursive", recursive ? "true" : null },
            { "-skipwritable", skipWritable ? "true" : null }
        });

    public Task<SosCommandResult> CheckOutFileAsync(string project, string file, string workdir)
        => ExecuteAsync("CheckOutFile", new()
        {
            { "-project", project }, { "-file", file }, { "-workdir", workdir }
        });

    public Task<SosCommandResult> CheckOutProjectAsync(string project, string? workdir = null, bool recursive = false)
        => ExecuteAsync("CheckOutProject", new()
        {
            { "-project", project }, { "-workdir", workdir },
            { "-recursive", recursive ? "true" : null }
        });

    public Task<SosCommandResult> CheckInFileAsync(string project, string file, string? workdir = null, string? log = null)
        => ExecuteAsync("CheckInFile", new()
        {
            { "-project", project }, { "-file", file },
            { "-workdir", workdir }, { "-log", log }
        });

    public Task<SosCommandResult> CheckInProjectAsync(string project, string? workdir = null, bool recursive = false, string? log = null)
        => ExecuteAsync("CheckInProject", new()
        {
            { "-project", project }, { "-workdir", workdir },
            { "-recursive", recursive ? "true" : null }, { "-log", log }
        });

    public Task<SosCommandResult> UndoCheckOutAsync(string project, string file, string? workdir = null)
        => ExecuteAsync("UndoCheckOut", new()
        {
            { "-project", project }, { "-file", file }, { "-workdir", workdir }
        });

    public Task<SosCommandResult> UndoProjectCheckoutAsync(string project, string? workdir = null, bool recursive = false)
        => ExecuteAsync("UndoProjectCheckout", new()
        {
            { "-project", project }, { "-workdir", workdir },
            { "-recursive", recursive ? "true" : null }
        });

    public Task<SosCommandResult> GetFileHistoryAsync(string project, string file)
        => ExecuteAsync("GetFileHistory", new() { { "-project", project }, { "-file", file } });

    public Task<SosCommandResult> GetProjectHistoryAsync(string project)
        => ExecuteAsync("GetProjectHistory", new() { { "-project", project } });

    public Task<SosCommandResult> GetFileInfoAsync(string project, string file)
        => ExecuteAsync("GetFileInfo", new() { { "-project", project }, { "-file", file } });

    public Task<SosCommandResult> AddFileAsync(string project, string file, string? workdir = null, string? log = null)
        => ExecuteAsync("AddFile", new()
        {
            { "-project", project }, { "-file", file },
            { "-workdir", workdir }, { "-log", log }
        });

    public Task<SosCommandResult> AddFolderAsync(string project, string workdir, bool recursive = false)
        => ExecuteAsync("AddFolder", new()
        {
            { "-project", project }, { "-workdir", workdir },
            { "-recursive", recursive ? "true" : null }
        });

    public Task<SosCommandResult> CreateProjectAsync(string project, string? log = null)
        => ExecuteAsync("CreateProject", new() { { "-project", project }, { "-log", log } });

    public Task<SosCommandResult> AddLabelAsync(string project, string label, string? log = null)
        => ExecuteAsync("AddLabel", new()
        {
            { "-project", project }, { "-label", label }, { "-log", log }
        });

    public Task<SosCommandResult> DeleteAsync(string project, string? file = null, bool permanent = false)
        => ExecuteAsync("Delete", new()
        {
            { "-project", project }, { "-file", file },
            { "-permanent", permanent ? "true" : null }
        });

    public Task<SosCommandResult> RenameAsync(string fullPath, string newName)
        => ExecuteAsync("Rename", new()
        {
            { "-project", fullPath }, { "-newname", newName }
        });

    public Task<SosCommandResult> ShareFileAsync(string project, string file, string shareTo, bool branch = false, string? log = null)
        => ExecuteAsync("ShareFile", new()
        {
            { "-project", project }, { "-file", file }, { "-shareto", shareTo },
            { "-branch", branch ? "true" : null }, { "-log", log }
        });

    public Task<SosCommandResult> ShareProjectAsync(string project, string shareTo, bool branch = false, string? log = null)
        => ExecuteAsync("ShareProject", new()
        {
            { "-project", project }, { "-shareto", shareTo },
            { "-branch", branch ? "true" : null }, { "-log", log }
        });

    #endregion

    /// <summary>
    /// 所有命令的唯一出口：直接走自研线协议客户端，不起任何外部进程。
    /// skipAuth 只用于 GetDatabases —— 那时还没登录，仅读取服务器横幅里的库别名。
    /// </summary>
    private Task<SosCommandResult> ExecuteAsync(string command, Dictionary<string, string?> parameters, bool skipAuth = false)
        => Task.Run(() => SosNativeCommand.Execute(Config, command, parameters, skipAuth));
}
