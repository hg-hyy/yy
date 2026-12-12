using System;
using System.IO;

namespace Tools.Services;

/// <summary>
/// 终端工作目录的选择规则：优先落在当前 Git 仓库根目录（这样可以直接执行 git 命令），
/// 其次产品的脚本目录，最后退回应用目录。抽成纯函数便于单元测试。
/// </summary>
public static class TerminalWorkingDirectory
{
    public static string Resolve(string? repositoryRoot, string? productFolder, string? fallback = null)
    {
        if (!string.IsNullOrWhiteSpace(repositoryRoot) && Directory.Exists(repositoryRoot))
            return repositoryRoot!;

        if (!string.IsNullOrWhiteSpace(productFolder) && Directory.Exists(productFolder))
            return productFolder!;

        return string.IsNullOrWhiteSpace(fallback) ? AppDomain.CurrentDomain.BaseDirectory : fallback!;
    }
}
