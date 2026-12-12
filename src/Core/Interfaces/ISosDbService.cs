using Core.Models;
using System.Collections.Concurrent;

namespace Core.Interfaces;

public interface ISosDbService
{
    void Init(string dbName);
    string GetParentPath(string path);
    Task UpdateLocalVersionAsync(string path, string fileName, string localVersion);

    Task SaveFullIndexToDbAsync(List<SosProjectNode> allFolders, ConcurrentBag<CachedFile> allFiles);
    Task<List<SosFileItem>> SearchFilesAsync(string term);

    Task<List<SosProjectNode>> GetAllFoldersAsync();

    Task SyncSingleFolderAsync(string projectPath, List<SosFileItem> files);
    Task<List<string>> GetFileLinksAsync(string fileName);

    void SetLastSyncTime(DateTime time);

    DateTime? GetLastSyncTime();

    Task<string> GetLocalVersionAsync(string path, string fileName);

    Task UpdateLocalSyncMetadataAsync(string path, string fileName, string localVersion, string diskTime);

    void SetLastPromptDate(DateTime date);

    DateTime? GetLastPromptDate();

    // ---------------- 正文索引（SosText + FTS5） ----------------

    /// <summary>本地 SQLite 是否支持 FTS5（不支持时只能按文件名搜，正文搜索不可用）</summary>
    bool TextIndexAvailable { get; }

    /// <summary>元数据索引里值得抽正文的候选（按后缀筛）</summary>
    Task<List<SosTextCandidate>> GetTextCandidatesAsync(IEnumerable<string> extensions, int limit = 1000);

    /// <summary>已索引正文的版本戳，键为 "ParentPath\u0001FileName"</summary>
    Task<Dictionary<string, SosTextStamp>> GetTextStampsAsync();

    /// <summary>整批写入/替换正文行（同一文件重写时先删旧 FTS 行）</summary>
    Task<SosTextPutResult> PutTextRowsAsync(List<SosTextRow> rows);

    /// <summary>清掉元数据索引里已不存在的文件的正文</summary>
    Task<int> PruneTextAsync();

    /// <summary>搜正文：FTS5 MATCH + bm25 排序，片段从原文截</summary>
    Task<SosTextSearchResult> SearchTextAsync(string query, string project = "", int limit = 50);

    Task<SosTextStats> GetTextStatsAsync();
}
