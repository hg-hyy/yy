using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

/// <summary>
/// 差异服务：按显式比较基准读取文件的两个版本内容。不决定 Monaco 的呈现，也不接触 UI。
/// 读取规则（与 <see cref="GitDiffMode"/> 对应）：
/// - HeadToIndex：左=HEAD 版本，右=暂存区版本（都是 Git 对象，按存储原文读取）。
/// - IndexToWorktree / HeadToWorktree：工作区一侧按磁盘原文读取——实测 autocrlf=true 的机器上
///   git status 会把 CRLF 工作区文件判为 Modified，Diff 必须原样呈现该差异，不擅自归一行尾。
/// - CommitToCommit：两侧都按存储原文读取；FromSha 为空表示与空树比较（首次提交整份新增）。
/// 未跟踪/新增文件：基准侧不存在，按空内容处理；已删除文件：对应侧不存在。
/// 二进制、超大文件、读取失败：不伪装成文本 Diff，通过 Notice/ErrorMessage 明确反馈。
/// </summary>
public interface IGitDiffService
{
    Task<GitOperationResult<GitDiffResult>> GetDiffAsync(GitDiffRequest request, CancellationToken cancellationToken = default);

    /// <summary>按扩展名推断 Monaco 语言 Id；无法识别时返回 plaintext。</summary>
    string GuessLanguage(string path);
}

public sealed class GitDiffService : IGitDiffService
{
    /// <summary>单侧内容超过此大小不做文本 Diff（避免把超大文件读进 WebView2）。</summary>
    private const long MaxTextBytes = 2 * 1024 * 1024;

    /// <summary>二进制判定扫描的字节数。</summary>
    private const int BinaryScanBytes = 8000;

    private readonly GitOperationRunner _runner;

    public GitDiffService(GitOperationRunner runner) => _runner = runner;

    public async Task<GitOperationResult<GitDiffResult>> GetDiffAsync(GitDiffRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
            return GitOperationResult<GitDiffResult>.Fail(GitErrorKind.InvalidArgument, "未指定要比较的文件。");

        return await _runner.RunAsync("读取差异", (repo, session, token) =>
        {
            token.ThrowIfCancellationRequested();

            var (left, right, leftLabel, rightLabel, _) = request.Mode switch
            {
                GitDiffMode.HeadToIndex => ReadHeadToIndex(repo, request),
                GitDiffMode.IndexToWorktree => ReadIndexToWorktree(repo, request),
                GitDiffMode.HeadToWorktree => ReadHeadToWorktree(repo, request),
                GitDiffMode.CommitToCommit => ReadCommitToCommit(repo, request),
                _ => throw new GitOperationException(GitErrorKind.InvalidArgument, $"不支持的比较模式：{request.Mode}")
            };

            string? notice = null;
            if (left.IsBinary || right.IsBinary)
                notice = "二进制文件，无法显示文本差异。";
            else if (left.SizeBytes > MaxTextBytes || right.SizeBytes > MaxTextBytes)
                notice = $"文件超过 {MaxTextBytes / 1024 / 1024} MB，为避免界面卡顿不加载文本差异。";

            var language = GuessLanguage(request.Path);
            return new GitDiffResult(request, left, right, language, leftLabel, rightLabel, notice, null);
        }, cancellationToken).ConfigureAwait(false);
    }

    // ───────────────────────── 四种比较基准 ─────────────────────────

    private static (GitFileContent Left, GitFileContent Right, string LeftLabel, string RightLabel, string? Notice)
        ReadHeadToIndex(Repository repo, GitDiffRequest request)
    {
        var headLabel = HeadLabel(repo);
        var headBlob = LookupHead(repo, request.OldPath ?? request.Path);
        var indexBlob = LookupIndex(repo, request.Path);
        // 暂存区里被重命名：旧路径对应 HEAD 版本。
        var left = ReadBlob(headBlob, request.OldPath ?? request.Path, headLabel);
        var right = ReadBlob(indexBlob, request.Path, "暂存区");
        return (left, right, left.Label, right.Label, null);
    }

    private static (GitFileContent Left, GitFileContent Right, string LeftLabel, string RightLabel, string? Notice)
        ReadIndexToWorktree(Repository repo, GitDiffRequest request)
    {
        // 工作区重命名：暂存区一侧读旧路径，磁盘一侧读新路径。
        var indexPath = request.OldPath ?? request.Path;
        var indexBlob = LookupIndex(repo, indexPath);
        var left = ReadBlob(indexBlob, indexPath, "暂存区");
        var right = ReadWorktree(repo, request.Path, "工作区");
        return (left, right, left.Label, right.Label, null);
    }

    private static (GitFileContent Left, GitFileContent Right, string LeftLabel, string RightLabel, string? Notice)
        ReadHeadToWorktree(Repository repo, GitDiffRequest request)
    {
        var headBlob = LookupHead(repo, request.OldPath ?? request.Path);
        var left = ReadBlob(headBlob, request.OldPath ?? request.Path, HeadLabel(repo));
        var right = ReadWorktree(repo, request.Path, "工作区");
        return (left, right, left.Label, right.Label, null);
    }

    private static (GitFileContent Left, GitFileContent Right, string LeftLabel, string RightLabel, string? Notice)
        ReadCommitToCommit(Repository repo, GitDiffRequest request)
    {
        if (string.IsNullOrEmpty(request.ToSha))
            throw new GitOperationException(GitErrorKind.InvalidArgument, "历史比较缺少目标提交。");

        var toCommit = repo.Lookup<Commit>(request.ToSha)
            ?? throw new GitOperationException(GitErrorKind.InvalidArgument, $"找不到提交：{request.ToSha}");

        var fromLabel = "空树";
        Blob? fromBlob = null;
        if (!string.IsNullOrEmpty(request.FromSha))
        {
            var fromCommit = repo.Lookup<Commit>(request.FromSha)
                ?? throw new GitOperationException(GitErrorKind.InvalidArgument, $"找不到提交：{request.FromSha}");
            fromBlob = fromCommit.Tree?[request.OldPath ?? request.Path]?.Target as Blob;
            fromLabel = $"提交 {Short(request.FromSha)}";
        }

        var toBlob = toCommit.Tree?[request.Path]?.Target as Blob;
        var left = ReadBlob(fromBlob, request.OldPath ?? request.Path, fromLabel);
        var right = ReadBlob(toBlob, request.Path, $"提交 {Short(request.ToSha)}");
        return (left, right, left.Label, right.Label, null);
    }

    // ───────────────────────── 版本读取 ─────────────────────────

    private static Blob? LookupHead(Repository repo, string path)
    {
        if (repo.Info.IsHeadUnborn) return null;
        return repo.Head.Tip?[path]?.Target as Blob;
    }

    private static Blob? LookupIndex(Repository repo, string path)
    {
        var entry = repo.Index[path];
        return entry is null ? null : repo.Lookup<Blob>(entry.Id);
    }

    private static string HeadLabel(Repository repo)
    {
        var sha = repo.Info.IsHeadUnborn ? null : repo.Head.Tip?.Sha;
        return sha is null ? "HEAD" : $"HEAD ({Short(sha)})";
    }

    private static string Short(string sha) => sha.Length > 7 ? sha.Substring(0, 7) : sha;

    /// <summary>读取 Git 对象版本。按存储原文读取（不做 autocrlf 转换，保证与 git 内部表示一致）。</summary>
    private static GitFileContent ReadBlob(Blob? blob, string path, string label)
    {
        if (blob is null) return GitFileContent.Missing with { Label = label };

        var binary = blob.IsBinary;
        string content;
        if (binary)
        {
            content = string.Empty;
        }
        else
        {
            using var stream = blob.GetContentStream();
            content = Decode(ReadAll(stream), out _);
        }

        return new GitFileContent(path, true, content, binary, blob.Size) { Label = label };
    }

    /// <summary>
    /// 读取工作区版本，按磁盘原文。与 status 的可见差异保持一致：
    /// 实测 autocrlf=true 的机器上，git status 会把 CRLF 工作区文件与 LF 存储的暂存区
    /// 判为 Modified（直到 git add 才 clean 成 LF）——Diff 必须原样呈现这个差异，
    /// 不能擅自归一行尾把用户看得见的差异藏掉。
    /// </summary>
    private static GitFileContent ReadWorktree(Repository repo, string path, string label)
    {
        var root = repo.Info.WorkingDirectory;
        var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new GitOperationException(GitErrorKind.InvalidArgument, $"路径超出仓库范围：{path}");

        if (!File.Exists(full))
            return GitFileContent.Missing with { Label = label };

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GitOperationException(GitErrorKind.IoError, $"无法读取工作区文件：{path}（{ex.Message}）");
        }

        var binary = LooksBinary(bytes);
        string content;
        if (binary)
        {
            content = string.Empty;
        }
        else
        {
            content = Decode(bytes, out _);
        }

        return new GitFileContent(path, true, content, binary, bytes.LongLength) { Label = label };
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static bool LooksBinary(byte[] bytes)
    {
        var scan = Math.Min(bytes.Length, BinaryScanBytes);
        for (var i = 0; i < scan; i++)
        {
            if (bytes[i] == 0) return true;
        }
        return false;
    }

    /// <summary>UTF-8 严格解码，失败按 Latin-1 兜底：不抛异常、不产生替换字符。</summary>
    private static string Decode(byte[] bytes, out bool utf8)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            utf8 = true;
            return text;
        }
        catch (DecoderFallbackException)
        {
            utf8 = false;
            return Encoding.Latin1.GetString(bytes);
        }
    }

    // ───────────────────────── 语言识别 ─────────────────────────

    private static readonly Dictionary<string, string> LanguageByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp",
        [".xaml"] = "xml",
        [".axml"] = "xml",
        [".xml"] = "xml",
        [".config"] = "xml",
        [".csproj"] = "xml",
        [".slnx"] = "xml",
        [".props"] = "xml",
        [".targets"] = "xml",
        [".json"] = "json",
        [".js"] = "javascript",
        [".mjs"] = "javascript",
        [".cjs"] = "javascript",
        [".ts"] = "typescript",
        [".tsx"] = "typescript",
        [".jsx"] = "javascript",
        [".html"] = "html",
        [".htm"] = "html",
        [".css"] = "css",
        [".scss"] = "scss",
        [".less"] = "less",
        [".md"] = "markdown",
        [".markdown"] = "markdown",
        [".yaml"] = "yaml",
        [".yml"] = "yaml",
        [".py"] = "python",
        [".java"] = "java",
        [".c"] = "c",
        [".h"] = "c",
        [".cpp"] = "cpp",
        [".hpp"] = "cpp",
        [".cc"] = "cpp",
        [".go"] = "go",
        [".rs"] = "rust",
        [".rb"] = "ruby",
        [".php"] = "php",
        [".sh"] = "shell",
        [".bash"] = "shell",
        [".ps1"] = "powershell",
        [".psm1"] = "powershell",
        [".bat"] = "bat",
        [".cmd"] = "bat",
        [".sql"] = "sql",
        [".toml"] = "toml",
        [".ini"] = "ini",
        [".txt"] = "plaintext",
        [".log"] = "plaintext",
        [".gitignore"] = "plaintext",
        [".gitattributes"] = "plaintext",
        [".editorconfig"] = "ini",
        [".dll"] = "plaintext",
        [".exe"] = "plaintext",
        [".png"] = "plaintext",
        [".jpg"] = "plaintext",
        [".jpeg"] = "plaintext",
        [".gif"] = "plaintext",
        [".bmp"] = "plaintext",
        [".ico"] = "plaintext",
        [".zip"] = "plaintext",
        [".7z"] = "plaintext",
        [".pdf"] = "plaintext",
        [".elecproj"] = "json",
        [".mjs2"] = "javascript",
    };

    public string GuessLanguage(string path)
    {
        if (string.IsNullOrEmpty(path)) return "plaintext";

        var fileName = Path.GetFileName(path);
        if (LanguageByExtension.TryGetValue(fileName, out var byName))
            return byName;

        var ext = Path.GetExtension(path);
        if (ext.Length > 0 && LanguageByExtension.TryGetValue(ext, out var byExt))
            return byExt;

        return "plaintext";
    }
}
