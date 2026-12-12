using System.IO;
using Core.Enums;
using Core.Models;
using Newtonsoft.Json;

namespace RunSutSuite;

/// <summary>命令行参数 + 环境变量。</summary>
internal sealed class Options
{
    public string Url { get; private set; } = "https://192.168.18.149/login";
    public string User { get; private set; } = "";
    public string Pass { get; private set; } = "";
    public string CasesDir { get; private set; } = "cases";
    public string OutFile { get; private set; } = "report/sut-report.md";
    public string ProductName { get; private set; } = "数采网关SUT";
    public string Version { get; private set; } = "1.0";
    /// <summary>采集实机取证基线并保存到该路径（用产品自带的 PlaywrightTools 走一遍菜单）。</summary>
    public string CollectEvidencePath { get; private set; } = "";

    /// <summary>
    /// 被测系统版本串（运行时**自动**从「系统概览」页抓取，抓不到留空）。
    ///
    /// <para><b>为什么必须有</b>（2026-11-18）：报告只写 URL 时，"这批结论对应哪台机器、哪个版本"
    /// 无从判断。实测踩过：文档基线是 <c>192.168.18.149 / V3.4.250124</c>，而用例实际跑在
    /// <c>192.168.18.136 / V3.0.260612</c> 上；更糟的是 <c>.149</c> 后来直接下线，
    /// 那批"实机校订"再也无法复现。没有版本指纹，跨批次比较（51/55 → 49/55）就是在比两个未知数。</para>
    /// </summary>
    public string SutVersion { get; set; } = "";

    /// <summary>实际执行引擎（运行时探测 <c>/json/version</c> 的 <c>Moli-Version</c> 得出）。
    /// ★ 不读配置声明：可能复用了别人起的引擎，配置与事实不一致。</summary>
    public string EngineLabel { get; set; } = "";

    /// <summary>
    /// 本批报告所依据的取证基线说明（运行时填）。
    /// 三种情形：本次新建 / 沿用历史版本 / 空（真没有任何基线）。
    /// <para>写进报告头的目的：报告必须能回答"结论依据的是哪一版实机快照"，
    /// 否则改天回头看，只有一个通过率数字，无法判断差异来自被测系统还是来自基线。</para>
    /// </summary>
    public string EvidenceNote { get; set; } = "";

    /// <summary>站点适配配置（json）：登录选择器 / 菜单跳转方式 / 页面承载 / 菜单缓存键。</summary>
    public string SiteProfilePath { get; private set; } = "";

    /// <summary>运行范围：全部 / 仅上次失败（断点续跑）/ 按功能模块（分片）。</summary>
    public string RunScope { get; private set; } = "全部";

    /// <summary>分片：只跑该功能模块。</summary>
    public string ModuleFilter { get; private set; } = "";

    /// <summary>
    /// 需求条目清单（一行一条，# 开头为注释）。用于算"未覆盖需求"：
    /// 用例声明的 covers 之外、清单里有但无用例覆盖的条目会进报告的缺口区。
    /// </summary>
    public string RequirementsFile { get; private set; } = "";

    /// <summary>★ A6：分片维度 module | priority | tag（默认 module）。</summary>
    public string ShardBy { get; private set; } = "";

    /// <summary>★ A6：分片取值（配合 --by），如 P0 / 报警管理 / smoke。</summary>
    public string ShardGroup { get; private set; } = "";

    public int CdpPort { get; private set; } = 9222;
    public int CdpTimeoutSec { get; private set; } = 60;
    public int CaseTimeoutSec { get; private set; } = 1800;

    public static Options Parse(string[] args)
    {
        var o = new Options();

        // 口令/账号优先取环境变量，避免出现在命令行历史与进程列表里
        o.User = Environment.GetEnvironmentVariable("SUT_USER") ?? "";
        o.Pass = Environment.GetEnvironmentVariable("SUT_PASS") ?? "";

        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--url": o.Url = Next(); break;
                case "--user": o.User = Next(); break;
                case "--pass": o.Pass = Next(); break;
                case "--cases": o.CasesDir = Next(); break;
                case "--out": o.OutFile = Next(); break;
                case "--product": o.ProductName = Next(); break;
                case "--collect-evidence": o.CollectEvidencePath = Next(); break;
                case "--site-profile": o.SiteProfilePath = Next(); break;
                case "--run-scope": o.RunScope = Next(); break;
                case "--module": o.ModuleFilter = Next(); break;
                case "--requirements": o.RequirementsFile = Next(); break;
                case "--by": o.ShardBy = Next(); break;
                case "--group": o.ShardGroup = Next(); break;
                case "--version": o.Version = Next(); break;
                case "--cdp-port": if (int.TryParse(Next(), out var p)) o.CdpPort = p; break;
                case "--cdp-timeout": if (int.TryParse(Next(), out var ct)) o.CdpTimeoutSec = ct; break;
                case "--timeout": if (int.TryParse(Next(), out var t)) o.CaseTimeoutSec = t; break;
            }
        }

        return o;
    }
}

/// <summary>把紧凑用例文件转成产品原生的 TestCaseItem（TestRunView 的队列元素）。</summary>
internal static class SuiteLoader
{
    /// <summary>一个用例文件（= 一个功能模块）装载出来的结果，导出到产品用例库时按它分组。</summary>
    internal sealed class CaseGroup
    {
        public string FilePath { get; init; } = "";
        public string Module { get; init; } = "";
        public List<TestCaseItem> Items { get; } = new();
    }

    public static List<TestCaseItem> Load(List<string> files, out List<string> skipped)
        => LoadGroups(files, out skipped).SelectMany(g => g.Items).ToList();

    /// <summary>按文件分组装载（保留「文件 → 模块 → 用例项」的归属关系）。</summary>
    public static List<CaseGroup> LoadGroups(List<string> files, out List<string> skipped)
    {
        skipped = new List<string>();
        var groups = new List<CaseGroup>();

        foreach (var file in files)
        {
            SuiteCaseFile model;
            try
            {
                model = JsonConvert.DeserializeObject<SuiteCaseFile>(File.ReadAllText(file)) ?? new SuiteCaseFile();
            }
            catch (Exception ex)
            {
                skipped.Add($"{Path.GetFileName(file)}: 解析失败 {ex.Message}");
                continue;
            }

            var group = new CaseGroup { FilePath = file, Module = model.Module ?? "" };
            groups.Add(group);

            foreach (var c in model.Cases)
            {
                var item = new TestCaseItem
                {
                    Id = string.IsNullOrWhiteSpace(c.Id) ? Guid.NewGuid().ToString() : c.Id,
                    Name = $"{c.Id} {c.Name}".Trim(),
                };

                int n = 0;
                foreach (var s in c.Steps)
                {
                    n++;
                    item.TestCaseSteps.Add(new TestCaseStep
                    {
                        StepNumber = n,
                        StepAction = s.Action,
                        ToolName = s.Tool ?? "",
                        ToolArgs = s.Args is null || s.Args.Count == 0
                            ? "{}"
                            : JsonConvert.SerializeObject(s.Args),
                        ExpectedResult = s.Expected ?? "",
                        // ★ 录制步骤：不进 AI 兜底（ExecutionMode=CodegenOnly），
                        //   失败如实上报，避免把"工具不存在"粉饰成 AI 修好了。
                        ExecutionMode = StepExecutionMode.CodegenOnly,
                        Source = StepSource.Codegen,
                        AllowAiFallback = false,
                    });
                }

                item.RawData["用例编号"] = c.Id;
                item.RawData["用例名称"] = c.Name;
                item.RawData["功能模块"] = model.Module;
                item.RawData["用例级别"] = c.Priority;
                if (c.Tags != null && c.Tags.Count > 0)
                    item.RawData["标签"] = string.Join(",", c.Tags);
                // ★ B3：把用例声明的 covers 落成「来源需求」——需求↔用例覆盖矩阵的唯一依据。
                //   没有这一列，矩阵只剩"方案缺口"，覆盖率始终是 0。
                if (!string.IsNullOrWhiteSpace(c.Covers))
                    item.RawData["来源需求"] = c.Covers;
                item.RawData["步骤描述"] = string.Join("\n", c.Steps.Select((s, i) =>
                    $"{i + 1}. [{s.Tool}|tool={s.Tool} args={JsonConvert.SerializeObject(s.Args)}] {s.Action}"));
                item.RawData["预期输出"] = string.Join("\n", c.Steps.Select(s => s.Expected));

                // ★ B4：数据驱动 —— 有参数表就展开成多条实例（Id 自动加 #1/#2 后缀）
                if (c.ParameterSets is { Count: > 0 })
                {
                    item.ParameterSets = c.ParameterSets
                        .Select(d => d.ToDictionary(kv => kv.Key, kv => kv.Value ?? ""))
                        .ToList();
                    group.Items.AddRange(item.ExpandParameters());
                }
                else
                {
                    group.Items.Add(item);
                }
            }
        }

        return groups;
    }
}
