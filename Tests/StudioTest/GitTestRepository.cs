using LibGit2Sharp;
using System;
using System.IO;

namespace StudioTest;

/// <summary>
/// 临时 Git 仓库测试辅助：在系统临时目录下创建可重复初始化的真实仓库，
/// 用完即销毁。所有 Git 测试都基于真实仓库状态，不 mock LibGit2Sharp。
/// </summary>
public sealed class GitTestRepository : IDisposable
{
    public const string TestUserName = "Git Module Tester";
    public const string TestUserEmail = "git-module-test@example.com";

    public string Root { get; }

    private GitTestRepository(string root) => Root = root;

    /// <summary>创建带初始提交的新仓库（一个 a.txt = "hello\n"）。</summary>
    public static GitTestRepository CreateWithInitialCommit(bool configureIdentity = true)
    {
        var repo = Create(configureIdentity);
        repo.WriteFile("a.txt", "hello\n");
        repo.StageAll();
        repo.Commit("initial commit");
        return repo;
    }

    public static GitTestRepository Create(bool configureIdentity = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "gitmodule-tests-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        Repository.Init(root);

        var repository = new GitTestRepository(root);
        if (configureIdentity)
            repository.ConfigureIdentity(TestUserName, TestUserEmail);
        return repository;
    }

    /// <summary>
    /// 创建带 <paramref name="changeCount"/> 个未暂存改动文件的仓库（性能基线用）：
    /// 每个文件分布在不同子目录，避免全部落在同一层。
    /// </summary>
    public static GitTestRepository CreateWithManyChanges(int changeCount, bool configureIdentity = true)
    {
        var repo = CreateWithInitialCommit(configureIdentity);

        var paths = new System.Collections.Generic.List<string>(changeCount);
        for (var i = 0; i < changeCount; i++)
        {
            var dir = "dir" + (i % 20).ToString("D2");
            paths.Add($"{dir}/file{i:D4}.txt");
        }

        using (var opened = repo.Open())
        {
            var signature = new Signature(TestUserName, TestUserEmail, DateTimeOffset.Now);
            foreach (var path in paths)
            {
                var full = Path.Combine(repo.Root, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "content " + path + "\n");
                Commands.Stage(opened, path);
            }

            opened.Commit("bulk commit", signature, signature, new CommitOptions { PrettifyMessage = false });

            // 全部再改一遍，制造"已提交 + 未暂存修改"的混合状态
            foreach (var path in paths)
            {
                var full = Path.Combine(repo.Root, path.Replace('/', Path.DirectorySeparatorChar));
                File.WriteAllText(full, "modified " + path + "\n");
            }
        }

        return repo;
    }

    /// <summary>克隆一个已有仓库（用于模拟"另一台机器"）。</summary>
    public static GitTestRepository Clone(string sourcePath, bool configureIdentity = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "gitmodule-clone-" + Guid.NewGuid().ToString("n"));
        Repository.Clone(sourcePath, root);

        var repository = new GitTestRepository(root);
        if (configureIdentity)
            repository.ConfigureIdentity(TestUserName, TestUserEmail);
        return repository;
    }

    public Repository Open() => new(Root);

    public void ConfigureIdentity(string name, string email)
    {
        using var repo = Open();
        repo.Config.Set("user.name", name);
        repo.Config.Set("user.email", email);
    }

    /// <summary>把作者身份配置成无效值（本地配置覆盖全局配置）。</summary>
    public void ConfigureInvalidIdentity()
    {
        ConfigureIdentity("Bad<Name>", "not-an-email");
    }

    public string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    public void WriteFile(string relative, string content)
    {
        var full = PathOf(relative);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
    }

    public string ReadFile(string relative) => File.ReadAllText(PathOf(relative));

    public bool FileExists(string relative) => File.Exists(PathOf(relative));

    public void DeleteFile(string relative) => File.Delete(PathOf(relative));

    public void StageAll()
    {
        using var repo = Open();
        Commands.Stage(repo, "*");
    }

    public void Stage(params string[] relatives)
    {
        using var repo = Open();
        foreach (var relative in relatives)
            Commands.Stage(repo, relative);
    }

    public Commit Commit(string message)
    {
        using var repo = Open();
        var signature = new Signature(TestUserName, TestUserEmail, DateTimeOffset.Now);
        return repo.Commit(message, signature, signature, new CommitOptions { PrettifyMessage = false });
    }

    /// <summary>当前 HEAD 的 SHA；尚无提交时返回 null。</summary>
    public string? HeadSha()
    {
        using var repo = Open();
        return repo.Info.IsHeadUnborn ? null : repo.Head.Tip?.Sha;
    }

    /// <summary>当前分支名（游离 HEAD 时为空）。</summary>
    public string CurrentBranchName()
    {
        using var repo = Open();
        return repo.Info.IsHeadDetached ? string.Empty : repo.Head.FriendlyName;
    }

    /// <summary>提交次数。</summary>
    public int CommitCount()
    {
        using var repo = Open();
        return repo.Commits.Count();
    }

    /// <summary>添加远程。</summary>
    public void AddRemote(string name, string url)
    {
        using var repo = Open();
        repo.Network.Remotes.Add(name, url);
    }

    public void Dispose()
    {
        try
        {
            // 只删自己创建的临时目录（Path.GetTempPath 下、本类创建的子目录）。
            if (Directory.Exists(Root))
            {
                foreach (var file in Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (Exception)
        {
            // 清理失败不影响测试结论。
        }
    }
}

/// <summary>裸仓库远程（模拟 origin）。用本地路径当远程，避免测试依赖网络。</summary>
public sealed class GitTestRemote : IDisposable
{
    public string Path { get; }

    private GitTestRemote(string path) => Path = path;

    public static GitTestRemote Create()
    {
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "gitmodule-remote-" + Guid.NewGuid().ToString("n") + ".git");
        Repository.Init(path, isBare: true);
        return new GitTestRemote(path);
    }

    /// <summary>把裸仓库的 HEAD 指向指定分支，使 clone 出来就是该分支（避免默认分支差异）。</summary>
    public void SetHeadTo(string branchName)
    {
        using var repo = new Repository(Path);
        repo.Refs.UpdateTarget("HEAD", "refs/heads/" + branchName);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
