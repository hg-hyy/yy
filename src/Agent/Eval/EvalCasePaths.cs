using System.IO;

namespace Agent.Eval;

/// <summary>
/// 评测用例目录（<c>eval/cases/*.json</c>）的定位（2026-12-02）。
///
/// <para><b>为什么要单独一处</b>：用例在**仓库根**（`eval/cases`），构建产物在
/// <c>&lt;exe&gt;\TestStudio\eval\cases</c>，用户也可能自己往数据根下放一批。
/// 三处各写一次 <c>Path.Combine</c>，迟早出现"门禁能跑、控制台说没有"。</para>
///
/// <para><b>顺序</b>：数据根（用户自己的）→ 发行库（随产品拷进来的）→ 从 exe 往上找仓库
/// （开发机）。都不存在时返回**发行库那个路径**，让调用方把"该放哪儿"原样打出来。</para>
/// </summary>
public static class EvalCasePaths
{
    /// <summary>测试用：直接指定目录。</summary>
    public static string? Override { get; set; }

    /// <summary>产品随包发布的用例目录（与 DefaultSkills 同一条路径铁律：<c>&lt;exe&gt;\TestStudio\…</c>）。</summary>
    public static string ReleaseDir =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", "eval", "cases");

    /// <summary>用户自备的用例目录（数据根下，不受重装影响）。</summary>
    public static string UserDir =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "eval", "cases");

    /// <summary>仓库里的用例目录（开发机；找不到返回 null）。</summary>
    public static string? RepoDir
    {
        get
        {
            try
            {
                var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                while (dir is not null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx")))
                    {
                        var cases = Path.Combine(dir.FullName, "eval", "cases");
                        return Directory.Exists(cases) ? cases : null;
                    }
                    dir = dir.Parent;
                }
            }
            catch { /* 权限/IO 异常：当作没找到 */ }

            return null;
        }
    }

    /// <summary>实际用哪个目录（存在性优先；都不存在时给发行库路径作为"该放这里"的提示）。</summary>
    public static string Resolve()
    {
        if (!string.IsNullOrWhiteSpace(Override)) return Override!;
        if (Directory.Exists(UserDir)) return UserDir;
        if (Directory.Exists(ReleaseDir)) return ReleaseDir;

        return RepoDir ?? ReleaseDir;
    }

    /// <summary>人话版的"没找到用例时该往哪放"。</summary>
    public static string Hint =>
        $"没找到评测用例目录。\n"
        + $"  · 用户自备：{UserDir}\n"
        + $"  · 随产品发布：{ReleaseDir}\n"
        + "用例格式见仓库 eval/cases/core.json（id / prompt / must_call 等）。";
}
