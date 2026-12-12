// ─────────────────────────────────────────────────────────────────────────────
// TestRepo —— 单测定位「仓库根目录」的唯一实现（2026-10-29，D2）
//
// 为什么要有：
//   产品运行时会锁住 src/TestStudio/bin，整包编译必须把产物输出到仓库外
//   （`dotnet build -p:OutDir=C:/temp/xxx/`）。而测试里读 XAML / wwwroot 这类
//   **源码资产**时是从 AppContext.BaseDirectory 往上找 TestStudio.slnx ——
//   产物到了 C:/temp 就永远找不到，测试直接报"找不到仓库根目录"（假红灯）。
//
// 定位顺序（逐级兜底，任一命中即用）：
//   ① 环境变量 TESTSTUDIO_REPO_ROOT（CI/脚本最可靠）
//   ② 程序目录向上（常规 bin/Debug/... 布局）
//   ③ 当前工作目录向上（`cd` 到仓库内跑的场景）
// 判定标记：TestStudio.slnx / TestStudio.sln / （src + .git 同时存在）。
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Runtime.CompilerServices;

namespace StudioTest;

internal static class TestRepo
{
    /// <summary>仓库根目录（找不到时抛异常并给出可执行的修复建议）。</summary>
    /// <param name="callerFile">
    /// 调用方源文件路径（编译期注入）。产物被输出到仓库外时（OutDir=C:/temp/…），
    /// 程序目录与当前目录都不在仓库里 —— 但**源码路径还在**，从它向上必然能找到仓库根。
    /// </param>
    public static string Root([CallerFilePath] string callerFile = "")
    {
        var env = Environment.GetEnvironmentVariable("TESTSTUDIO_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(env) && IsRoot(env!))
            return Path.GetFullPath(env!);

        var hit = WalkUp(new DirectoryInfo(AppContext.BaseDirectory));
        if (hit != null) return hit;

        hit = WalkUp(new DirectoryInfo(Directory.GetCurrentDirectory()));
        if (hit != null) return hit;

        // ③ 源码路径兜底（最可靠：编译期常量，与产物输出位置无关）
        if (!string.IsNullOrWhiteSpace(callerFile))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(callerFile));
            if (!string.IsNullOrEmpty(dir))
            {
                hit = WalkUp(new DirectoryInfo(dir));
                if (hit != null) return hit;
            }
        }

        throw new InvalidOperationException(
            "找不到仓库根目录（已尝试：环境变量 TESTSTUDIO_REPO_ROOT → 程序目录向上 → 当前目录向上 → 源码路径向上）。"
            + $"程序目录={AppContext.BaseDirectory}。"
            + "请在仓库内运行测试，或设置 TESTSTUDIO_REPO_ROOT 指向仓库根目录。");
    }

    /// <summary>某路径是否像仓库根。</summary>
    public static bool IsRoot(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;

        return File.Exists(Path.Combine(dir, "TestStudio.slnx"))
            || File.Exists(Path.Combine(dir, "TestStudio.sln"))
            || (Directory.Exists(Path.Combine(dir, "src")) && Directory.Exists(Path.Combine(dir, ".git")));
    }

    private static string? WalkUp(DirectoryInfo? dir)
    {
        // 防御：最多向上 12 层，避免异常路径下死循环
        for (int i = 0; dir != null && i < 12; i++)
        {
            if (IsRoot(dir.FullName)) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
