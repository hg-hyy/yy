using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Core.Models;

/// <summary>
/// OpenVAS 报告翻译器（`openvas_report_cn`）的运行配置（2026-11-19）。
///
/// <para><b>为什么做成配置而不是写死路径</b>：它是外部的 Python 包 + 一个本地模型服务，
/// 位置与人有关（可能装在 D 盘、也可能在虚拟环境里）。写死一处路径，换台机器就整块能力消失，
/// 而"消失"的表现是模型答"做不到" —— 没人会去查是因为路径不对。</para>
///
/// <para>配置文件：`logs/security/report-translator.txt`，一行一个 `key=value`：
/// <code>
/// dir=D:\model-tools          # 装 openvas_report_cn 的**父**目录（python -m 需要它在 sys.path）
/// python=python               # 解释器；虚拟环境填全路径
/// base-url=http://127.0.0.1:8800/v1
/// model=qwen3-14b
/// timeout=900                 # 整份报告的超时（秒）
/// </code>
/// 文件不存在时用默认值（会在常见位置探测 `model-tools`）。</para>
/// </summary>
public sealed class ReportTranslatorOptions
{
    /// <summary>包所在父目录（含 `openvas_report_cn/` 的那一层）。</summary>
    public string Dir { get; set; } = "";

    /// <summary>Python 解释器（或全路径）。</summary>
    public string Python { get; set; } = "python";

    public string BaseUrl { get; set; } = "http://127.0.0.1:8800/v1";

    public string Model { get; set; } = "qwen3-14b";

    public string ApiKey { get; set; } = "sk-local";

    /// <summary>整份报告翻译的超时（秒）。大报告 + 本地小模型可能要十几分钟。</summary>
    public int TimeoutSeconds { get; set; } = 900;

    /// <summary>并发请求数（本地模型建议 1~2，显存小设 1）。</summary>
    public int Concurrency { get; set; } = 2;

    public static string ConfigPath => Path.Combine(
        Core.Services.DataRoot.Resolve(), "logs", "security", "report-translator.txt");

    /// <summary>读配置；文件不存在或读失败一律用默认值（不让翻译能力因为一个坏文件整体消失）。</summary>
    public static ReportTranslatorOptions Load()
    {
        var opt = new ReportTranslatorOptions();

        try
        {
            if (File.Exists(ConfigPath))
                foreach (var raw in File.ReadAllLines(ConfigPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line[..eq].Trim().ToLowerInvariant();
                    string val = line[(eq + 1)..].Trim();
                    if (val.Length == 0) continue;

                    switch (key)
                    {
                        case "dir": opt.Dir = val; break;
                        case "python": opt.Python = val; break;
                        case "base-url": case "baseurl": opt.BaseUrl = val; break;
                        case "model": opt.Model = val; break;
                        case "api-key": case "apikey": opt.ApiKey = val; break;
                        case "timeout": if (int.TryParse(val, out int t) && t > 0) opt.TimeoutSeconds = t; break;
                        case "concurrency": if (int.TryParse(val, out int c) && c > 0) opt.Concurrency = Math.Min(c, 8); break;
                    }
                }
        }
        catch { /* 配置坏了用默认值，由探测兜底 */ }

        if (opt.Dir.Length == 0) opt.Dir = ProbePackageDir() ?? "";
        return opt;
    }

    /// <summary>
    /// 探测 `openvas_report_cn` 的父目录。**只探测，不猜运行参数**。
    /// <para>顺序：环境变量 → 常见相邻位置（桌面 model-tools / 产品目录旁 / 数据目录下）。
    /// 一个都没找到就返回 null，由调用方给出"怎么配"的一句话。</para>
    /// </summary>
    public static string? ProbePackageDir()
    {
        var candidates = new List<string>();

        string? env = Environment.GetEnvironmentVariable("OPENVAS_REPORT_CN_DIR");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add(Path.Combine(home, "Desktop", "model-tools"));
        candidates.Add(Path.Combine(home, "model-tools"));
        candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "model-tools"));
        candidates.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio", "model-tools"));

        return candidates.FirstOrDefault(c =>
            !string.IsNullOrWhiteSpace(c) && Directory.Exists(Path.Combine(c, "openvas_report_cn")));
    }

    /// <summary>这份配置能不能真的跑起来；返回 null 表示可以，否则返回缺什么（可直接回给用户）。</summary>
    public string? DescribeMissing()
    {
        if (Dir.Length == 0 || !Directory.Exists(Path.Combine(Dir, "openvas_report_cn")))
            return $"找不到 openvas_report_cn 包目录（当前 dir=\"{Dir}\"）。\n"
                 + "在 logs/security/report-translator.txt 里写一行 `dir=<含 openvas_report_cn 的父目录>`，"
                 + "或用环境变量 OPENVAS_REPORT_CN_DIR 指定。";

        return null;
    }
}
