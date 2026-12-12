using Core.Enums;
using Core.Helpers;
using Core.Interfaces;
using Core.Models;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;

namespace Tools.Services;

public class SosDbService : ISosDbService
{
    private string _dbPath;

    /// <summary>这个 SQLite 有没有 FTS5；没有就只关正文搜索，元数据索引照常</summary>
    private bool _ftsOk;

    public SosDbService()
    {
        //Init("sos_db");
    }

    public bool TextIndexAvailable => _ftsOk;

    public void Init(string dbName)
    {
        // 1. 初始化 SQLite 原生依赖库
        //    ★ 2026-12-09：统一入口（Linux 上优先系统 libsqlite3，绕开 glibc 2.33 门槛）
        Core.Helpers.SqliteBootstrap.EnsureInitialized();

        _dbPath = Path.Combine(Core.Services.DataRoot.Resolve(), "SosCaches", $"{dbName}.db");

        // 2. 确保目录存在，否则创建数据库时可能会报 "unable to open database file" 错误
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();

        // 创建表结构
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
        CREATE TABLE IF NOT EXISTS Meta (
                Key TEXT PRIMARY KEY,
                Value TEXT
        );

        CREATE TABLE IF NOT EXISTS Folders (
            Path TEXT PRIMARY KEY,
            ParentPath TEXT,
            Name TEXT
        );

        CREATE TABLE IF NOT EXISTS Files (
            FileName TEXT,
            ParentPath TEXT,
            LocalVersion TEXT,
            Version TEXT,
            CheckInDate TEXT,
            LocalSyncTime TEXT,
            PRIMARY KEY(FileName, ParentPath)
        );

        CREATE INDEX IF NOT EXISTS idx_file_name ON Files(FileName);
        CREATE INDEX IF NOT EXISTS idx_file_path ON Files(ParentPath);

        -- 正文索引：Body 存原文（截片段用），FTS 表存逐字切分后的文本（检索用）
        CREATE TABLE IF NOT EXISTS SosText (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ParentPath TEXT NOT NULL,
            FileName TEXT NOT NULL,
            Version TEXT,
            CheckInDate TEXT,
            Kind TEXT,
            Size INTEGER,
            Chars INTEGER,
            Body TEXT,
            Note TEXT,
            Error TEXT,
            IndexedAt TEXT,
            ExtVer INTEGER,
            UNIQUE(FileName, ParentPath)
        );

        CREATE INDEX IF NOT EXISTS idx_sostext_path ON SosText(ParentPath);
    ";
        cmd.ExecuteNonQuery();

        // FTS5 不是所有发行版都编进去了：建不出来就降级，正文搜索不可用，别的功能不受影响
        try
        {
            using var ftsCmd = conn.CreateCommand();
            ftsCmd.CommandText =
                "CREATE VIRTUAL TABLE IF NOT EXISTS SosTextFts USING fts5(Body, tokenize='unicode61')";
            ftsCmd.ExecuteNonQuery();
            _ftsOk = true;
        }
        catch (SqliteException ex)
        {
            _ftsOk = false;
            System.Diagnostics.Debug.WriteLine($"FTS5 不可用，正文索引降级：{ex.Message}");
        }
    }
    
    
    public async Task SaveFullIndexToDbAsync111(List<SosProjectNode> folders, ConcurrentBag<CachedFile> files)
    {
        await Task.Run(() => {
            using var connection = new SqliteConnection($"Data Source={_dbPath}");
            connection.Open();


            // 【优化】：极致提升写入速度的 PRAGMA
            using (var pragmaCmd = connection.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                pragmaCmd.ExecuteNonQuery();
            }


            using var transaction = connection.BeginTransaction(); // 必须使用事务
            try
            {
                // 1. 清空旧数据
                var delCmd = connection.CreateCommand();
                delCmd.CommandText = "DELETE FROM Folders; DELETE FROM Files;";
                delCmd.ExecuteNonQuery();

                // 2. 写入文件夹
                var folderCmd = connection.CreateCommand();
                folderCmd.CommandText = "INSERT OR REPLACE INTO Folders (Path, ParentPath, Name) VALUES ($path, $ppath, $name)";
                var pPath = folderCmd.CreateParameter(); pPath.ParameterName = "$path"; folderCmd.Parameters.Add(pPath);
                var pPPath = folderCmd.CreateParameter(); pPPath.ParameterName = "$ppath"; folderCmd.Parameters.Add(pPPath);
                var pName = folderCmd.CreateParameter(); pName.ParameterName = "$name"; folderCmd.Parameters.Add(pName);

                foreach (var f in folders)
                {
                    pPath.Value = f.FullPath;
                    pPPath.Value = GetParentPath(f.FullPath); // 辅助方法截取父路径
                    pName.Value = f.Name;
                    folderCmd.ExecuteNonQuery();
                }

                // 3. 写入文件
                var fileCmd = connection.CreateCommand();
                fileCmd.CommandText = "INSERT INTO Files (FileName, ParentPath, Version, CheckInDate) VALUES ($fname, $fpath, $ver, $date)";
                var pfName = fileCmd.CreateParameter(); pfName.ParameterName = "$fname"; fileCmd.Parameters.Add(pfName);
                var pfPath = fileCmd.CreateParameter(); pfPath.ParameterName = "$fpath"; fileCmd.Parameters.Add(pfPath);
                var pfVer = fileCmd.CreateParameter(); pfVer.ParameterName = "$ver"; fileCmd.Parameters.Add(pfVer);
                var pfDate = fileCmd.CreateParameter(); pfDate.ParameterName = "$date"; fileCmd.Parameters.Add(pfDate);

                foreach (var file in files)
                {
                    pfName.Value = file.FileName;
                    pfPath.Value = file.ParentPath;
                    pfVer.Value = file.Version;
                    pfDate.Value = file.Date;
                    fileCmd.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                throw new Exception($"数据库写入失败: {ex.Message}");
            }
        });
    }

    //保留本地下载元数据（LocalVersion 和 LocalSyncTime）不被清空
    public async Task SaveFullIndexToDbAsync(List<SosProjectNode> folders, ConcurrentBag<CachedFile> files)
    {
        await Task.Run(() => {
            using var connection = new SqliteConnection($"Data Source={_dbPath}");
            connection.Open();

            using (var pragmaCmd = connection.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                pragmaCmd.ExecuteNonQuery();
            }

            using var transaction = connection.BeginTransaction();
            try
            {
                // 1. 【改动点】：只清空目录表重新建树，不清除文件表数据
                var delCmd = connection.CreateCommand();
                delCmd.CommandText = "DELETE FROM Folders;";
                delCmd.ExecuteNonQuery();

                // 2. 写入文件夹
                var folderCmd = connection.CreateCommand();
                folderCmd.CommandText = "INSERT OR REPLACE INTO Folders (Path, ParentPath, Name) VALUES ($path, $ppath, $name)";
                var pPath = folderCmd.CreateParameter(); pPath.ParameterName = "$path"; folderCmd.Parameters.Add(pPath);
                var pPPath = folderCmd.CreateParameter(); pPPath.ParameterName = "$ppath"; folderCmd.Parameters.Add(pPPath);
                var pName = folderCmd.CreateParameter(); pName.ParameterName = "$name"; folderCmd.Parameters.Add(pName);

                foreach (var f in folders)
                {
                    pPath.Value = f.FullPath;
                    pPPath.Value = GetParentPath(f.FullPath);
                    pName.Value = f.Name;
                    folderCmd.ExecuteNonQuery();
                }

                // 3. 【改动点】：写入文件（存在则更新远程版本和日期，保留本地下载版本；不存在则新增）
                var fileCmd = connection.CreateCommand();
                fileCmd.CommandText = @"
                INSERT INTO Files (FileName, ParentPath, Version, CheckInDate) 
                VALUES ($fname, $fpath, $ver, $date)
                ON CONFLICT(FileName, ParentPath) DO UPDATE SET 
                    Version = excluded.Version,
                    CheckInDate = excluded.CheckInDate;";

                var pfName = fileCmd.CreateParameter(); pfName.ParameterName = "$fname"; fileCmd.Parameters.Add(pfName);
                var pfPath = fileCmd.CreateParameter(); pfPath.ParameterName = "$fpath"; fileCmd.Parameters.Add(pfPath);
                var pfVer = fileCmd.CreateParameter(); pfVer.ParameterName = "$ver"; fileCmd.Parameters.Add(pfVer);
                var pfDate = fileCmd.CreateParameter(); pfDate.ParameterName = "$date"; fileCmd.Parameters.Add(pfDate);

                foreach (var file in files)
                {
                    pfName.Value = file.FileName;
                    pfPath.Value = file.ParentPath;
                    pfVer.Value = file.Version;
                    pfDate.Value = file.Date;
                    fileCmd.ExecuteNonQuery();
                }

                                // ★★★ 2026-12-04：删除服务端已不存在的文件与正文索引。
                //
                //   旧实现只 upsert 不删 —— 服务端删掉的文件在本地**永远留着**：
                //   ① 按文件名搜会命中"已经不在服务器上"的文件，点开是空的；
                //   ② 正文索引跟着残留（SosText.PruneText 只在建正文索引时才跑，
                //      而用户可能几个月不点它）。
                //
                //   为什么用集合差而不是 126「已删文件列表」：GetFileList 返回的是该目录
                //   **当前全部文件**，所以"本地有、服务端清单没有"就是删除 —— 零额外请求，
                //   而且能覆盖"删了又 purge"（126 只列回收站里还没清掉的那些）。
                var serverKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                    serverKeys.Add((f.ParentPath ?? "") + "\u0001" + (f.FileName ?? ""));

                var localKeys = new List<(string Dir, string Name)>();
                using (var readCmd = connection.CreateCommand())
                {
                    readCmd.Transaction = transaction;
                    readCmd.CommandText = "SELECT ParentPath, FileName FROM Files";
                    using var rd = readCmd.ExecuteReader();
                    while (rd.Read())
                        localKeys.Add((
                            rd.IsDBNull(0) ? "" : rd.GetString(0),
                            rd.IsDBNull(1) ? "" : rd.GetString(1)));
                }

                int prunedFiles = 0;
                foreach (var (dir, name) in localKeys)
                {
                    if (serverKeys.Contains(dir + "\u0001" + name)) continue;

                    using var pruneCmd = connection.CreateCommand();
                    pruneCmd.Transaction = transaction;
                    // 一条命令三件事：元数据行 + FTS 行 + 正文行（FTS 的 rowid 就是 SosText.Id）
                    pruneCmd.CommandText = @"
DELETE FROM SosTextFts WHERE rowid IN (SELECT Id FROM SosText WHERE ParentPath=$d AND FileName=$n);
DELETE FROM SosText   WHERE ParentPath=$d AND FileName=$n;
DELETE FROM Files     WHERE ParentPath=$d AND FileName=$n;";
                    var pd = pruneCmd.CreateParameter(); pd.ParameterName = "$d"; pd.Value = dir; pruneCmd.Parameters.Add(pd);
                    var pn = pruneCmd.CreateParameter(); pn.ParameterName = "$n"; pn.Value = name; pruneCmd.Parameters.Add(pn);
                    prunedFiles += pruneCmd.ExecuteNonQuery();
                }

transaction.Commit();
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                throw new Exception($"数据库写入失败: {ex.Message}");
            }
        });
    }



    // 辅助工具：从 $/A/B 得到 $/A
    public string GetParentPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "$/") return "";
        int lastSlash = path.LastIndexOf('/');
        if (lastSlash <= 1) return "$/";
        return path.Substring(0, lastSlash);
    }

    public async Task UpdateLocalVersionAsync(string path, string fileName, string localVersion)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();

        // 标准化路径：统一去掉结尾的 /
        string cleanPath = path.TrimEnd('/');

        // 逻辑：如果记录存在，只更新 LocalVersion；如果不存在，插入新记录
        cmd.CommandText = @"
        INSERT INTO Files (FileName, ParentPath, LocalVersion) 
        VALUES ($name, $path, $lver)
        ON CONFLICT(FileName, ParentPath) DO UPDATE SET LocalVersion = $lver;";

        cmd.Parameters.AddWithValue("$lver", localVersion ?? "");
        cmd.Parameters.AddWithValue("$path", cleanPath);
        cmd.Parameters.AddWithValue("$name", fileName);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string> GetLocalVersionAsync(string path, string fileName)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        string cleanPath = path.TrimEnd('/');

        cmd.CommandText = "SELECT LocalVersion FROM Files WHERE ParentPath = $path AND FileName = $name";
        cmd.Parameters.AddWithValue("$path", cleanPath);
        cmd.Parameters.AddWithValue("$name", fileName);

        var result = await cmd.ExecuteScalarAsync();
        return result?.ToString() ?? "";
    }

    public async Task<List<SosProjectNode>> GetAllFoldersAsync()
    {
        return await Task.Run(() => {
            var list = new List<SosProjectNode>();
            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();
            var cmd = conn.CreateCommand();
            //cmd.CommandText = "SELECT Path, Name FROM Folders ORDER BY Path";

            // 按照路径深度排序，确保父节点总是在子节点之前处理（可选，如果使用上面的 Dictionary 逻辑则不强求）
            cmd.CommandText = "SELECT Path, Name FROM Folders ORDER BY length(Path) ASC";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SosProjectNode
                {
                    FullPath = reader.GetString(0),
                    Name = reader.GetString(1),
                    Level = reader.GetString(0).Split('/').Length - 1
                });
            }
            return list;
        });
    }

    public async Task<List<SosFileItem>> SearchFilesAsync(string term)
    {
        return await Task.Run(() =>
        {
            var results = new List<SosFileItem>();
            try
            {
                using var connection = new SqliteConnection($"Data Source={_dbPath}");
                connection.Open();

                var cmd = connection.CreateCommand();
                // 使用 SQL 的 LIKE 进行模糊查询
                //cmd.CommandText = "SELECT FileName, ParentPath, Version, CheckInDate FROM Files WHERE FileName LIKE $term LIMIT 1000";

                // 增加排序和大小写不敏感支持
                cmd.CommandText = @"
                SELECT FileName, ParentPath, Version, CheckInDate 
                FROM Files 
                WHERE FileName LIKE $term COLLATE NOCASE 
                ORDER BY FileName ASC 
                LIMIT 500";
                cmd.Parameters.AddWithValue("$term", $"%{term}%");

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    results.Add(new SosFileItem
                    {
                        FileName = reader.GetString(0),
                        ParentPath = reader.GetString(1),
                        Version = reader.GetString(2),
                        CheckInDate = reader.GetString(3),
                        Status = SosFileStatus.Normal // 搜索结果初始化状态
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"搜索异常: {ex.Message}");
            }
            return results;
        });
    }

    public async Task SyncSingleFolderAsync(string projectPath, List<SosFileItem> files)
    {
        await Task.Run(() =>
        {
            using var connection = new SqliteConnection($"Data Source={_dbPath}");
            connection.Open();

            using var transaction = connection.BeginTransaction();
            try
            {
                // 1. 删除数据库中该文件夹下的所有旧文件记录
                var deleteCmd = connection.CreateCommand();
                deleteCmd.CommandText = "DELETE FROM Files WHERE ParentPath = $path";
                deleteCmd.Parameters.AddWithValue("$path", projectPath);
                deleteCmd.ExecuteNonQuery();

                // 2. 插入最新的文件列表
                if (files != null && files.Count > 0)
                {
                    var insertCmd = connection.CreateCommand();
                    insertCmd.CommandText = "INSERT INTO Files (FileName, ParentPath, Version, CheckInDate) VALUES ($name, $path, $ver, $date)";

                    // 预创建参数以提升性能
                    var pName = insertCmd.CreateParameter(); pName.ParameterName = "$name"; insertCmd.Parameters.Add(pName);
                    var pPath = insertCmd.CreateParameter(); pPath.ParameterName = "$path"; pPath.Value = projectPath; insertCmd.Parameters.Add(pPath);
                    var pVer = insertCmd.CreateParameter(); pVer.ParameterName = "$ver"; insertCmd.Parameters.Add(pVer);
                    var pDate = insertCmd.CreateParameter(); pDate.ParameterName = "$date"; insertCmd.Parameters.Add(pDate);

                    foreach (var file in files)
                    {
                        pName.Value = file.FileName;
                        pVer.Value = file.Version;
                        pDate.Value = file.CheckInDate;
                        insertCmd.ExecuteNonQuery();
                    }
                }

                transaction.Commit();
                System.Diagnostics.Debug.WriteLine($"局部同步成功: {projectPath} ({files?.Count ?? 0}个文件)");
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                throw new Exception($"局部同步失败: {ex.Message}");
            }
        });
    }

    public async Task<List<string>> GetFileLinksAsync(string fileName)
    {
        return await Task.Run(() =>
        {
            var paths = new List<string>();
            try
            {
                using var connection = new SqliteConnection($"Data Source={_dbPath}");
                connection.Open();

                var cmd = connection.CreateCommand();
                // 核心 SQL：查找所有同名文件的路径，并去重
                cmd.CommandText = "SELECT DISTINCT ParentPath FROM Files WHERE FileName = $name";
                cmd.Parameters.AddWithValue("$name", fileName);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    paths.Add(reader.GetString(0));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"查询 Links 失败: {ex.Message}");
            }
            return paths;
        });
    }

    // 增加保存和读取方法
    public void SetLastSyncTime(DateTime time)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('LastSync', $val)";
        cmd.Parameters.AddWithValue("$val", time.ToString("yyyy-MM-dd HH:mm:ss"));
        cmd.ExecuteNonQuery();
    }

    public DateTime? GetLastSyncTime()
    {
        if (string.IsNullOrEmpty(_dbPath)) return null;

        try
        {
            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();

            var cmd = conn.CreateCommand();
            // 增加对表是否存在的额外检查 (可选)
            cmd.CommandText = "SELECT Value FROM Meta WHERE Key = 'LastSync'";

            var result = cmd.ExecuteScalar();
            if (result != null && DateTime.TryParse(result.ToString(), out DateTime dt))
            {
                return dt;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1)
        {
            // 捕获 "no such table" 错误而不崩溃
            System.Diagnostics.Debug.WriteLine("Meta表尚不存在，可能还未进行过同步。");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"读取同步时间异常: {ex.Message}");
        }
        return null;
    }

    public async Task UpdateLocalSyncMetadataAsync(string path, string fileName, string localVersion, string diskTime)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
        INSERT INTO Files (FileName, ParentPath, LocalVersion, LocalSyncTime) 
        VALUES ($name, $path, $lver, $dtime)
        ON CONFLICT(FileName, ParentPath) DO UPDATE SET 
            LocalVersion = $lver, 
            LocalSyncTime = $dtime;";

        cmd.Parameters.AddWithValue("$name", fileName);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$lver", localVersion);
        cmd.Parameters.AddWithValue("$dtime", diskTime); // 存储下载后的磁盘时间
        await cmd.ExecuteNonQueryAsync();
    }



    // 记录今天已经弹窗提示过了
    public void SetLastPromptDate(DateTime date)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO Meta (Key, Value) VALUES ('LastPromptDate', $val)";
        cmd.Parameters.AddWithValue("$val", date.ToString("yyyy-MM-dd"));
        cmd.ExecuteNonQuery();
    }

    // 获取上次提示是哪一天
    public DateTime? GetLastPromptDate()
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Meta WHERE Key = 'LastPromptDate'";
            var result = cmd.ExecuteScalar();
            if (result != null && DateTime.TryParse(result.ToString(), out DateTime dt))
                return dt;
        }
        catch { }
        return null;
    }


    // ================= 正文索引（SosText + FTS5） =================
    //
    // 设计要点：
    // - Body 存**原文**，片段从原文截；Fts 表存**逐字切分**后的文本，只负责「哪些文件命中 + 排序」。
    //   这样做的好处是不用还原 FTS snippet() 插进去的空格（否则「会议纪要」会显示成「会 议 纪 要」）。
    // - 一个文件一个 Id，FTS 表的 rowid 就是它；重抽时先删旧 FTS 行再插新的。
    // - FTS5 建不出来时（老 SQLite）整套降级：TextIndexAvailable=false，其余功能不受影响。

    private static string StampKey(string parentPath, string fileName)
        => (parentPath ?? "").TrimEnd('/') + "\u0001" + (fileName ?? "");

    public async Task<List<SosTextCandidate>> GetTextCandidatesAsync(IEnumerable<string> extensions, int limit = 1000)
    {
        return await Task.Run(() =>
        {
            var list = new List<SosTextCandidate>();
            if (string.IsNullOrEmpty(_dbPath)) return list;

            var exts = (extensions ?? Enumerable.Empty<string>())
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.Trim().ToLowerInvariant())
                .Distinct()
                .ToList();
            if (exts.Count == 0) return list;

            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();

            var cmd = conn.CreateCommand();
            var conds = new List<string>();
            for (int i = 0; i < exts.Count; i++)
            {
                conds.Add($"lower(FileName) LIKE $e{i}");
                cmd.Parameters.AddWithValue($"$e{i}", "%" + exts[i]);
            }
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 20000));
            cmd.CommandText = $@"SELECT ParentPath, FileName, Version, CheckInDate FROM Files
                                 WHERE {string.Join(" OR ", conds)}
                                 ORDER BY FileName ASC
                                 LIMIT $lim";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SosTextCandidate
                {
                    ParentPath = reader.IsDBNull(0) ? "" : reader.GetString(0),
                    FileName = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    Version = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    CheckInDate = reader.IsDBNull(3) ? "" : reader.GetString(3),
                });
            }
            return list;
        });
    }

    public async Task<Dictionary<string, SosTextStamp>> GetTextStampsAsync()
    {
        return await Task.Run(() =>
        {
            var map = new Dictionary<string, SosTextStamp>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(_dbPath)) return map;

            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ParentPath, FileName, Version, CheckInDate, ExtVer FROM SosText";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                map[StampKey(reader.GetString(0), reader.GetString(1))] = new SosTextStamp
                {
                    Version = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    CheckInDate = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    ExtVer = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                };
            }
            return map;
        });
    }

    public async Task<SosTextPutResult> PutTextRowsAsync(List<SosTextRow> rows)
    {
        if (rows == null || rows.Count == 0 || string.IsNullOrEmpty(_dbPath) || !_ftsOk)
            return new SosTextPutResult();

        return await Task.Run(() =>
        {
            int put = 0;
            long chars = 0;

            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();
            using var tx = conn.BeginTransaction();

            try
            {
                string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                var selCmd = conn.CreateCommand();
                selCmd.Transaction = tx;
                selCmd.CommandText = "SELECT Id FROM SosText WHERE FileName=$n AND ParentPath=$p";
                selCmd.Parameters.AddWithValue("$n", "");
                selCmd.Parameters.AddWithValue("$p", "");

                var upCmd = conn.CreateCommand();
                upCmd.Transaction = tx;
                upCmd.CommandText = @"UPDATE SosText SET Version=$v, CheckInDate=$d, Kind=$k,
                                      Size=$s, Chars=$c, Body=$b, Note=$note, Error=$err,
                                      IndexedAt=$at, ExtVer=$ev WHERE Id=$id";
                foreach (var k in new[] { "$v", "$d", "$k", "$s", "$c", "$b", "$note", "$err", "$at", "$ev", "$id" })
                    upCmd.Parameters.AddWithValue(k, "");

                var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = @"INSERT INTO SosText
                        (ParentPath, FileName, Version, CheckInDate, Kind, Size, Chars, Body, Note, Error, IndexedAt, ExtVer)
                        VALUES ($p,$n,$v,$d,$k,$s,$c,$b,$note,$err,$at,$ev)
                        RETURNING Id";
                foreach (var k in new[] { "$p", "$n", "$v", "$d", "$k", "$s", "$c", "$b", "$note", "$err", "$at", "$ev" })
                    insCmd.Parameters.AddWithValue(k, "");

                var delFtsCmd = conn.CreateCommand();
                delFtsCmd.Transaction = tx;
                delFtsCmd.CommandText = "DELETE FROM SosTextFts WHERE rowid=$id";
                delFtsCmd.Parameters.AddWithValue("$id", 0L);

                var insFtsCmd = conn.CreateCommand();
                insFtsCmd.Transaction = tx;
                insFtsCmd.CommandText = "INSERT INTO SosTextFts(rowid, Body) VALUES($id, $b)";
                insFtsCmd.Parameters.AddWithValue("$id", 0L);
                insFtsCmd.Parameters.AddWithValue("$b", "");

                foreach (var r in rows)
                {
                    string parent = (r.ParentPath ?? "").TrimEnd('/');

                    selCmd.Parameters["$n"].Value = r.FileName ?? "";
                    selCmd.Parameters["$p"].Value = parent;
                    object? old = selCmd.ExecuteScalar();

                    long id;
                    string ftsBody = SqliteFts.IndexText(r.Body);

                    if (old != null && old != DBNull.Value)
                    {
                        id = Convert.ToInt64(old);

                        upCmd.Parameters["$v"].Value = r.Version ?? "";
                        upCmd.Parameters["$d"].Value = r.CheckInDate ?? "";
                        upCmd.Parameters["$k"].Value = r.Kind ?? "";
                        upCmd.Parameters["$s"].Value = r.Size;
                        upCmd.Parameters["$c"].Value = r.Chars;
                        upCmd.Parameters["$b"].Value = r.Body ?? "";
                        upCmd.Parameters["$note"].Value = r.Note ?? "";
                        upCmd.Parameters["$err"].Value = r.Error ?? "";
                        upCmd.Parameters["$at"].Value = now;
                        upCmd.Parameters["$ev"].Value = r.ExtVer;
                        upCmd.Parameters["$id"].Value = id;
                        upCmd.ExecuteNonQuery();

                        delFtsCmd.Parameters["$id"].Value = id;
                        delFtsCmd.ExecuteNonQuery();
                    }
                    else
                    {
                        insCmd.Parameters["$p"].Value = parent;
                        insCmd.Parameters["$n"].Value = r.FileName ?? "";
                        insCmd.Parameters["$v"].Value = r.Version ?? "";
                        insCmd.Parameters["$d"].Value = r.CheckInDate ?? "";
                        insCmd.Parameters["$k"].Value = r.Kind ?? "";
                        insCmd.Parameters["$s"].Value = r.Size;
                        insCmd.Parameters["$c"].Value = r.Chars;
                        insCmd.Parameters["$b"].Value = r.Body ?? "";
                        insCmd.Parameters["$note"].Value = r.Note ?? "";
                        insCmd.Parameters["$err"].Value = r.Error ?? "";
                        insCmd.Parameters["$at"].Value = now;
                        insCmd.Parameters["$ev"].Value = r.ExtVer;
                        id = Convert.ToInt64(insCmd.ExecuteScalar());
                    }

                    insFtsCmd.Parameters["$id"].Value = id;
                    insFtsCmd.Parameters["$b"].Value = ftsBody;
                    insFtsCmd.ExecuteNonQuery();

                    put++;
                    chars += r.Chars;
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }

            return new SosTextPutResult { Put = put, Chars = chars };
        });
    }

    public async Task<int> PruneTextAsync()
    {
        return await Task.Run(() =>
        {
            if (string.IsNullOrEmpty(_dbPath)) return 0;

            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();

            var ids = new List<long>();
            var findCmd = conn.CreateCommand();
            findCmd.CommandText = @"SELECT t.Id FROM SosText t WHERE NOT EXISTS(
                    SELECT 1 FROM Files f
                    WHERE f.FileName = t.FileName AND f.ParentPath = t.ParentPath)";
            using (var reader = findCmd.ExecuteReader())
                while (reader.Read())
                    ids.Add(reader.GetInt64(0));

            if (ids.Count == 0) return 0;

            using var tx = conn.BeginTransaction();
            try
            {
                foreach (long id in ids)
                {
                    if (_ftsOk)
                    {
                        var delFts = conn.CreateCommand();
                        delFts.Transaction = tx;
                        delFts.CommandText = "DELETE FROM SosTextFts WHERE rowid=$id";
                        delFts.Parameters.AddWithValue("$id", id);
                        delFts.ExecuteNonQuery();
                    }

                    var delRow = conn.CreateCommand();
                    delRow.Transaction = tx;
                    delRow.CommandText = "DELETE FROM SosText WHERE Id=$id";
                    delRow.Parameters.AddWithValue("$id", id);
                    delRow.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }

            return ids.Count;
        });
    }

    public async Task<SosTextSearchResult> SearchTextAsync(string query, string project = "", int limit = 50)
    {
        var result = new SosTextSearchResult { FtsReady = _ftsOk };
        if (string.IsNullOrEmpty(_dbPath)) return result;

        // ★ 2026-12-04（调研报告 ⑥）：把「上周 / 上个月 / 最近 7 天」这类时间词解析成范围，
        //   从检索串里**剥掉**再用 CheckInDate 过滤。
        //   不剥的话，时间词会变成「上」「周」这些单字 token —— 既挤掉真正想搜的词，
        //   又引入一堆把整库都匹配上的假阳性。
        var (range, rest) = Core.Helpers.ChineseTimeRange.Parse(query);

        string match = SqliteFts.Query(rest);
        if (match.Length == 0 && range is null) return result;

        result = new SosTextSearchResult
        {
            FtsReady = _ftsOk,
            TimeFilter = range is { } r ? $"{r.From:yyyy-MM-dd} ~ {r.To:yyyy-MM-dd}" : "",
        };

        return await Task.Run(() =>
        {
            var hits = new List<SosTextHit>();

            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();

            // 先报一下索引规模：上层据此区分「搜不到」和「根本没建过索引」
            var cntCmd = conn.CreateCommand();
            cntCmd.CommandText = "SELECT COUNT(*) FROM SosText";
            int indexed = Convert.ToInt32(cntCmd.ExecuteScalar() ?? 0);

            if (!_ftsOk || indexed == 0)
                return new SosTextSearchResult { Hits = hits, FtsReady = _ftsOk, IndexedFiles = indexed };

            var cmd = conn.CreateCommand();
            var sql = new System.Text.StringBuilder(@"
                SELECT t.ParentPath, t.FileName, t.Version, t.CheckInDate, t.Kind, t.Chars, t.Body,
                       bm25(SosTextFts) AS score
                FROM SosTextFts JOIN SosText t ON t.Id = SosTextFts.rowid");

            // 纯时间查询（「上周都有哪些文件」）没有内容词，此时不能 MATCH（空表达式会报错）
            if (match.Length > 0)
            {
                sql.Append(" WHERE SosTextFts MATCH $q");
                cmd.Parameters.AddWithValue("$q", match);
            }
            else
            {
                sql.Append(" WHERE 1=1");
            }

            if (!string.IsNullOrWhiteSpace(project))
            {
                string p = project.TrimEnd('/');
                sql.Append(" AND (t.ParentPath = $p OR t.ParentPath LIKE $pp)");
                cmd.Parameters.AddWithValue("$p", p);
                cmd.Parameters.AddWithValue("$pp", p + "/%");
            }

            // CheckInDate 是 "MM/dd/yyyy HH:mm" 字符串，SQLite 里没法直接比大小 ⇒ 内存筛；
            // 因此有时间窗时多取候选，否则筛完可能不够 limit 条。
            int fetch = range is null ? Math.Clamp(limit, 1, 500)
                                      : Math.Clamp(limit * 5, 1, 2000);

            sql.Append(" ORDER BY score LIMIT $lim");
            cmd.Parameters.AddWithValue("$lim", fetch);
            cmd.CommandText = sql.ToString();

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string parent = reader.IsDBNull(0) ? "" : reader.GetString(0);
                string name = reader.IsDBNull(1) ? "" : reader.GetString(1);
                string body = reader.IsDBNull(6) ? "" : reader.GetString(6);

                string checkIn = reader.IsDBNull(3) ? "" : reader.GetString(3);

                // 时间窗过滤。日期解析不出来时**保留**（宁可多给，不要误删 ——
                // SOS 的 CheckInDate 存在 MM/dd/yyyy 与 yyyy-MM-dd 两种写法）。
                if (range is { } win && TryParseSosDate(checkIn) is { } stamp && !win.Contains(stamp))
                    continue;

                hits.Add(new SosTextHit
                {
                    ParentPath = parent,
                    FileName = name,
                    Path = parent.TrimEnd('/') + "/" + name,
                    Version = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    CheckInDate = checkIn,
                    Kind = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    Chars = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    // 片段按**剥掉时间词后**的串定位：否则"上周的登录超时"会去找「上周」
                    Snippet = SqliteFts.Snippet(body, rest),
                    Score = reader.IsDBNull(7) ? 0 : reader.GetDouble(7),
                });

                if (hits.Count >= Math.Clamp(limit, 1, 500)) break;
            }

            return new SosTextSearchResult
            {
                Hits = hits,
                FtsReady = _ftsOk,
                IndexedFiles = indexed,
                TimeFilter = range is { } rr ? $"{rr.From:yyyy-MM-dd} ~ {rr.To:yyyy-MM-dd}" : "",
            };
        });
    }

    /// <summary>SOS 的签入日期：兼容 <c>MM/dd/yyyy HH:mm</c>（实测格式）与 ISO 写法。</summary>
    private static DateTime? TryParseSosDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        string[] formats = ["MM/dd/yyyy HH:mm", "MM/dd/yyyy", "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "yyyy/MM/dd"];
        return DateTime.TryParseExact(text.Trim(), formats,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }

    public async Task<SosTextStats> GetTextStatsAsync()
    {
        return await Task.Run(() =>
        {
            if (string.IsNullOrEmpty(_dbPath)) return new SosTextStats { FtsReady = _ftsOk };

            using var conn = new SqliteConnection($"Data Source={_dbPath}");
            conn.Open();

            var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT COUNT(*), SUM(Chars),
                                       SUM(CASE WHEN Error<>'' THEN 1 ELSE 0 END),
                                       MAX(IndexedAt)
                                FROM SosText";

            int files = 0;
            long chars = 0;
            int failed = 0;
            string last = "";

            using (var reader = cmd.ExecuteReader())
            {
                if (reader.Read())
                {
                    files = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    chars = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                    failed = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    last = reader.IsDBNull(3) ? "" : reader.GetString(3);
                }
            }

            var kinds = new Dictionary<string, int>();
            var kindCmd = conn.CreateCommand();
            kindCmd.CommandText = "SELECT Kind, COUNT(*) FROM SosText GROUP BY Kind";
            using (var reader = kindCmd.ExecuteReader())
                while (reader.Read())
                    kinds[reader.IsDBNull(0) ? "?" : reader.GetString(0)] = reader.GetInt32(1);

            return new SosTextStats
            {
                Files = files,
                Chars = chars,
                Failed = failed,
                LastIndexed = last,
                Kinds = kinds,
                FtsReady = _ftsOk,
            };
        });
    }

}
