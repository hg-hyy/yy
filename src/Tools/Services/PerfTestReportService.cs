using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using System.Text;
using System.Web;

namespace Tools.Services;

/// 报告服务：性能测试结果 HTML / Markdown 报告。

public class PerfTestReportService
{
    private readonly IStorageService _storage;


    public PerfTestReportService(IStorageService storage)
    {
        _storage = storage;
    }


    //  生成 HTML 报告（可直接在浏览器打开）

    public string GenerateHtml(
        TestCase? testCase,
        IEnumerable<TestCaseItem> executedItems,
        PerformanceTestResult? perfResult,
        string projectTitle = "")
    {
        var sb = new StringBuilder();
        string title = string.IsNullOrEmpty(projectTitle)
            ? testCase?.Name ?? "测试报告"
            : projectTitle;

        // ── 功能测试统计 ──
        var items = executedItems.ToList();
        int funcTotal = items.Count;
        int funcPass = items.Count(i => i.Status == TestCaseStatus.Passed);
        int funcFail = items.Count(i => i.Status == TestCaseStatus.Failed);
        int funcNotRun = items.Count(i => i.Status == TestCaseStatus.NotRun);
        double passRate = funcTotal > 0 ? funcPass * 100.0 / funcTotal : 0;

        // ── 性能测试统计 ──
        int perfTotal = perfResult?.TotalCount ?? 0;
        int perfSlow = perfResult?.SlowCount ?? 0;
        int perfError = perfResult?.ErrorCount ?? 0;
        int perfOk = perfTotal - perfError - perfSlow;
        double perfPassRate = perfTotal > 0 ? perfOk * 100.0 / perfTotal : 0;
        double avgLoad = (perfResult?.AvgLoadMs ?? 0) / 1000.0;

        sb.AppendLine(HtmlHeader(title));

        // ── 摘要卡片 ─────────────────────────────────────────────
        sb.AppendLine("""<div class="summary-grid">""");
        sb.AppendLine(SummaryCard("性能达标率", $"{perfPassRate:F1}%", perfPassRate >= 90 ? "success" : "warning", $"达标 {perfOk} / 总计 {perfTotal}"));
        sb.AppendLine(SummaryCard("性能测试", $"{perfTotal - perfSlow - perfError}/{perfTotal}",
            perfSlow == 0 && perfError == 0 ? "success" : "warning",
            $"均值 {avgLoad:F2}s"));
        sb.AppendLine(SummaryCard("慢页面", perfSlow.ToString(),
            perfSlow > 0 ? "danger" : "success", "超过阈值"));
        sb.AppendLine(SummaryCard("执行时间",
            DateTime.Now.ToString("yyyy-MM-dd HH:mm"), "info",
            perfResult != null
                ? $"耗时 {(perfResult.EndTime - perfResult.StartTime).TotalMinutes:F1} min"
                : ""));
        sb.AppendLine("</div>");

        // --- 4.85 巡检中止提示（浏览器死亡 / 内存超限）---
        if (perfResult?.AbortReason is { Length: > 0 } abortReason)
        {
            sb.AppendLine($"""
                <div class="section-header">
                    <h2>⚠ 本次巡检中途停止</h2>
                </div>
                <p class=\"error-cell\">{HttpUtility.HtmlEncode(abortReason)}</p>
                <p>下面只包含**已测到**的页面；未测的页不代表通过。</p>
                """);
        }

        // --- 4.9 Lighthouse 评分（可选导出，第 3 步）---
        if (perfResult?.Lighthouse is { } lh)
        {
            sb.AppendLine("""
                <div class="section-header">
                    <h2>Lighthouse 评分（Performance）</h2>
                </div>
                """);

            if (!lh.Ok)
            {
                sb.AppendLine($"<p class=\"error-cell\">未能产出评分：{HttpUtility.HtmlEncode(lh.Error ?? "未知原因")}</p>");
            }
            else
            {
                sb.AppendLine("<table>");
                sb.AppendLine("<thead><tr><th>项目</th><th>值</th></tr></thead><tbody>");
                sb.AppendLine($"<tr><td>性能得分</td><td><b>{lh.Score100}</b> / 100</td></tr>");
                sb.AppendLine($"<tr><td>被测地址</td><td>{HttpUtility.HtmlEncode(lh.Url)}</td></tr>");
                sb.AppendLine($"<tr><td>FCP</td><td>{lh.FcpMs:F0} ms</td></tr>");
                sb.AppendLine($"<tr><td>LCP</td><td>{lh.LcpMs:F0} ms</td></tr>");
                sb.AppendLine($"<tr><td>TBT</td><td>{lh.TbtMs:F0} ms</td></tr>");
                sb.AppendLine($"<tr><td>CLS</td><td>{lh.Cls:F3}</td></tr>");
                sb.AppendLine($"<tr><td>Speed Index</td><td>{lh.SpeedIndexMs:F0} ms</td></tr>");
                sb.AppendLine("</tbody></table>");

                // ★ 2026-11-19：降级路径必须写在报告里。
                //   独立无头浏览器评出来的分与"内置浏览器"不同口径，不注明的话
                //   "这次 92、上次 78" 会被当成产品变快了。
                if (!string.IsNullOrWhiteSpace(lh.Note))
                {
                    sb.AppendLine($"<p class=\"warn-cell\">口径说明：{HttpUtility.HtmlEncode(lh.Note)}</p>");
                }

                if (lh.Opportunities.Count == 0)
                {
                    sb.AppendLine("<p>没有可省 >50ms 的优化项（页面本身比较干净）。</p>");
                }

                if (lh.Opportunities.Count > 0)
                {
                    sb.AppendLine("<h3>最值得做的三件事</h3>");
                    sb.AppendLine("<table><thead><tr><th>机会项</th><th>预计可省</th></tr></thead><tbody>");
                    foreach (var op in lh.Opportunities)
                        sb.AppendLine($"<tr><td>{HttpUtility.HtmlEncode(op.Title)}</td><td>{op.SavingsMs:F0} ms</td></tr>");
                    sb.AppendLine("</tbody></table>");
                }
            }
        }

        // --- 5. 性能测试表格 ---
        if (perfResult?.Records.Any() == true)
        {
            sb.AppendLine("""
                <div class="section-header">
                    <h2>性能测试明细</h2>
                    <input type="text" id="perfSearch" onkeyup="filterTable('perfSearch', 'perfTable')" placeholder="搜索菜单、类型或状态...">
                </div>
                <table id="perfTable">
                    <thead>
                        <tr>
                            <th onclick="sortTable('perfTable', 0)"># ↕</th>
                            <th onclick="sortTable('perfTable', 1)">类型 ↕</th>
                            <th onclick="sortTable('perfTable', 2)">菜单名称 ↕</th>
                            <th onclick="sortTable('perfTable', 3)">耗时(s) ↕</th>
                            <th>LCP</th>
                            <th>CLS</th>
                            <th>TBT</th>
                            <th onclick="sortTable('perfTable', 7)">状态 ↕</th>
                            <th>失败原因/备注</th>
                        </tr>
                    </thead>
                    <tbody>
                """);

            int pi = 1;
            foreach (var rec in perfResult.Records)
            {
                string perfClass = rec.Status switch
                {
                    PerformanceStatus.Excellent => "badge-success",
                    PerformanceStatus.Pass => "badge-warning",
                    _ => "badge-danger"
                };
                sb.AppendLine($"""
                    <tr>
                        <td>{pi++}</td>
                        <td>{rec.FuncType}</td>
                        <td>{HttpUtility.HtmlEncode(rec.MenuName)}</td>
                        <td data-value="{rec.LoadTimeMs}">{rec.LoadTimeMs / 1000.0:F2}s</td>
                        <td>{FmtLcp(rec)}</td>
                        <td>{FmtCls(rec)}</td>
                        <td>{FmtTbt(rec)}</td>
                        <td><span class="badge {perfClass}">{rec.StatusText}</span></td>
                        <td class="error-cell">{HttpUtility.HtmlEncode(rec.Remark)}</td>
                    </tr>
                """);
            }
            sb.AppendLine("</tbody></table>");

            // 柱状图
            sb.AppendLine(BuildPerfBarChart(perfResult.Records));
        }


        sb.AppendLine(HtmlFooter());
        return sb.ToString();
    }


    //  生成 Markdown 报告（供 AI 进一步加工或保存为 .md）

    /// <summary>
    /// 指标列的统一写法。**0 = 没采到**（SPA 增量没有 FCP/LCP 候选、或采集失败），
    /// 显示 `—` 而不是 `0ms` —— 后者会让人以为"快得离谱"。
    /// </summary>
    internal static string FmtLcp(Core.Models.PerformanceRecord rec)
        => rec.Vitals is null || rec.Vitals.LcpMs <= 0 ? "—" : $"{rec.Vitals.LcpMs:F0}ms";

    internal static string FmtCls(Core.Models.PerformanceRecord rec)
        => rec.Vitals is null ? "—" : rec.Vitals.Cls.ToString("F3");

    internal static string FmtTbt(Core.Models.PerformanceRecord rec)
        => rec.Vitals is null || rec.Vitals.TbtMs <= 0 ? "—" : $"{rec.Vitals.TbtMs:F0}ms";

    public string GenerateMarkdown(
        TestCase? testCase,
        IEnumerable<TestCaseItem> executedItems,
        PerformanceTestResult? perfResult,
        string projectTitle = "")
    {
        var sb = new StringBuilder();
        var items = executedItems.ToList();
        string title = string.IsNullOrEmpty(projectTitle) ? testCase?.Name ?? "测试报告" : projectTitle;

        int funcTotal = items.Count;
        int funcPass = items.Count(i => i.Status == TestCaseStatus.Passed);
        int funcFail = items.Count(i => i.Status == TestCaseStatus.Failed);
        double passRate = funcTotal > 0 ? funcPass * 100.0 / funcTotal : 0;

        sb.AppendLine($"# {title}");
        sb.AppendLine();
        sb.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();

        sb.AppendLine("## 1. 功能测试摘要");
        sb.AppendLine();
        sb.AppendLine($"| 指标 | 值 |");
        sb.AppendLine($"| :--- | :--- |");
        sb.AppendLine($"| 总用例数 | {funcTotal} |");
        sb.AppendLine($"| 通过 | {funcPass} |");
        sb.AppendLine($"| 失败 | {funcFail} |");
        sb.AppendLine($"| 通过率 | {passRate:F1}% |");
        sb.AppendLine();

        sb.AppendLine("### 1.1 用例详情");
        sb.AppendLine();
        sb.AppendLine("| 编号 | 用例名称 | 状态 | 耗时 |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");
        foreach (var item in items)
        {
            string caseId = item.RawData.TryGetValue("用例编号", out var cid) ? cid?.ToString() ?? "-" : "-";
            string duration = item.RawData.TryGetValue("执行耗时", out var dur) ? dur?.ToString() ?? "-" : "-";
            string status = item.Status switch
            {
                TestCaseStatus.Passed => "✅ 通过",
                TestCaseStatus.Failed => "❌ 失败",
                _ => "⬜ 未运行"
            };
            sb.AppendLine($"| {caseId} | {item.Name} | {status} | {duration} |");
        }
        sb.AppendLine();

        if (perfResult?.Records.Any() == true)
        {
            int perfTotal = perfResult.TotalCount;
            int perfSlow = perfResult.SlowCount;
            double avg = perfResult.AvgLoadMs / 1000.0;

            if (perfResult.AbortReason is { Length: > 0 } abortMd)
            {
                sb.AppendLine("> ⚠ **本次巡检中途停止**：" + abortMd);
                sb.AppendLine("> 下面只包含已测到的页面；未测的页不代表通过。");
                sb.AppendLine();
            }

            sb.AppendLine("## 2. 性能测试摘要");
            sb.AppendLine();
            sb.AppendLine($"| 指标 | 值 |");
            sb.AppendLine($"| :--- | :--- |");
            sb.AppendLine($"| 测试菜单数 | {perfTotal} |");
            sb.AppendLine($"| 慢页面（>阈值） | {perfSlow} |");
            sb.AppendLine($"| 平均加载时间 | {avg:F2}s |");
            sb.AppendLine();

            if (perfResult.Lighthouse is { } lhMd)
            {
                sb.AppendLine("### 2.2 Lighthouse 评分（Performance）");
                sb.AppendLine();

                if (!lhMd.Ok)
                {
                    sb.AppendLine($"> 未能产出评分：{lhMd.Error}");
                }
                else
                {
                    sb.AppendLine("| 项目 | 值 |");
                    sb.AppendLine("| :--- | :--- |");
                    sb.AppendLine($"| 性能得分 | **{lhMd.Score100}** / 100 |");
                    sb.AppendLine($"| 被测地址 | {lhMd.Url} |");
                    sb.AppendLine($"| FCP / LCP | {lhMd.FcpMs:F0} / {lhMd.LcpMs:F0} ms |");
                    sb.AppendLine($"| TBT / CLS | {lhMd.TbtMs:F0} ms / {lhMd.Cls:F3} |");
                    sb.AppendLine($"| Speed Index | {lhMd.SpeedIndexMs:F0} ms |");
                    sb.AppendLine();
                    if (!string.IsNullOrWhiteSpace(lhMd.Note))
                    {
                        sb.AppendLine($"> 口径说明：{lhMd.Note}");
                        sb.AppendLine();
                    }

                    if (lhMd.Opportunities.Count > 0)
                    {
                        sb.AppendLine("最值得做的三件事：");
                        foreach (var op in lhMd.Opportunities)
                            sb.AppendLine($"- {op.Title}（预计可省 {op.SavingsMs:F0} ms）");
                        sb.AppendLine();
                    }
                    else
                    {
                        sb.AppendLine("没有可省 >50ms 的优化项（页面本身比较干净）。");
                        sb.AppendLine();
                    }
                }
            }

            sb.AppendLine("### 2.1 性能详情");
            sb.AppendLine();
            sb.AppendLine("| # | 类型 | 菜单/功能 | 加载(s) | LCP | CLS | TBT | 状态 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |");
            int pi = 1;
            foreach (var rec in perfResult.Records)
            {
                string statusMd = rec.Status switch
                {
                    PerformanceStatus.Excellent => "✅ 优秀",
                    PerformanceStatus.Pass => "⚠️ 警告",
                    PerformanceStatus.Slow => "❌ 不通过",
                    _ => "💥 出错"
                };
                sb.AppendLine($"| {pi++} | {rec.FuncType} | {rec.MenuName.Replace("→", " › ")} "
                            + $"| {rec.LoadTimeMs / 1000.0:F2} | {FmtLcp(rec)} | {FmtCls(rec)} | {FmtTbt(rec)} | {statusMd} |");
            }
        }

        return sb.ToString();
    }


    //  保存到本地文件

    public (string htmlPath, string mdPath) Save(
        string htmlContent, string mdContent,
        string productName, string version, string reportName)
    {
        var dir = _storage.GetFolder(productName, version, FolderCategory.TestReports);
        Directory.CreateDirectory(dir);

        string safeName = string.Join("_",
            reportName.Split(Path.GetInvalidFileNameChars()));
        string ts = DateTime.Now.ToString("yyMMdd_HHmm");

        string htmlPath = Path.Combine(dir, $"{safeName}_{ts}.html");
        string mdPath = Path.Combine(dir, $"{safeName}_{ts}.md");

        File.WriteAllText(htmlPath, htmlContent, Encoding.UTF8);
        File.WriteAllText(mdPath, mdContent, Encoding.UTF8);

        LogService.Instance.AddLog("UnifiedReport",
            $"报告已保存\n\n{htmlPath}", "success");

        return (htmlPath, mdPath);
    }


    //  SVG 性能柱状图（内嵌在 HTML 中，无外部依赖）
    private static string BuildPerfBarChart(List<PerformanceRecord> records)
    {
        if (!records.Any()) return "";

        // 1. 获取所有需要展示的记录（不再 Take 30，也不过滤 Error，除非你明确不想看错误）
        // 建议：按加载时间降序排列，这样最慢的页面在最前面
        var display = records.OrderByDescending(r => r.LoadTimeMs).ToList();

        double maxMs = display.Max(r => r.LoadTimeMs);
        if (maxMs <= 0) maxMs = 5000; // 默认最大刻度 5s

        int barW = 22;
        int gap = 8;
        int chartH = 200;
        int labelH = 80; // 增加底部标签空间，防止长文字被遮挡
        int paddingL = 50;

        // 动态计算总宽度：根据实际记录数量计算
        int totalW = paddingL + display.Count * (barW + gap) + 40;
        int svgH = chartH + labelH + 30;

        var sb = new StringBuilder();
        sb.AppendLine($"""<svg xmlns="http://www.w3.org/2000/svg" width="{totalW}" height="{svgH}" style="display:block;margin:16px 0;overflow:visible">""");

        // --- 背景辅助线与 Y 轴刻度 ---
        sb.AppendLine($"""<text x="8" y="20" font-size="10" fill="#888">{maxMs / 1000.0:F1}s</text>""");
        sb.AppendLine($"""<text x="8" y="{chartH / 2 + 10}" font-size="10" fill="#888">{maxMs / 2000.0:F1}s</text>""");
        sb.AppendLine($"""<text x="8" y="{chartH + 10}" font-size="10" fill="#888">0s</text>""");
        sb.AppendLine($"""<line x1="{paddingL}" y1="10" x2="{paddingL}" y2="{chartH + 10}" stroke="#ccc" stroke-width="0.5"/>""");
        sb.AppendLine($"""<line x1="{paddingL}" y1="{chartH + 10}" x2="{totalW}" y2="{chartH + 10}" stroke="#ccc" stroke-width="1"/>""");

        for (int i = 0; i < display.Count; i++)
        {
            var rec = display[i];
            double pct = rec.LoadTimeMs / maxMs;

            // 如果是错误，高度设为 5px 以示占位，否则按比例计算
            int barH = rec.Status == PerformanceStatus.Error ? 5 : Math.Max(2, (int)(chartH * pct));

            int x = paddingL + i * (barW + gap);
            int y = chartH + 10 - barH;

            // 颜色逻辑
            string color = rec.Status switch
            {
                PerformanceStatus.Excellent => "#22c55e", // 绿
                PerformanceStatus.Pass => "#f59e0b", // 黄
                PerformanceStatus.Slow => "#ef4444", // 红
                _ => "#000000"  // 错误/异常用黑色或更深的红
            };

            // 绘制柱状条
            sb.AppendLine($"""
                <rect x="{x}" y="{y}" width="{barW}" height="{barH}" fill="{color}" rx="3" opacity="0.85">
                <title>{rec.MenuName}: {rec.LoadTimeMs}ms </title>
                </rect> 
             """);

            // 柱顶文字（时间）
            string topText = rec.Status == PerformanceStatus.Error ? "ERR" : $"{rec.LoadTimeMs / 1000.0:F1}s";
            sb.AppendLine($"""<text x="{x + barW / 2}" y="{y - 4}" font-size="9" fill="#555" text-anchor="middle">{topText}</text>""");

            // 底部旋转菜单名
            string cleanName = System.Web.HttpUtility.HtmlEncode(rec.MenuName.Replace("→", "›"));
            string shortName = cleanName.Length > 12 ? cleanName[..10] + ".." : cleanName;

            int lx = x + barW / 2;
            int ly = chartH + 20;
            // 使用 rotate(-45) 展示长文字
            sb.AppendLine($"""<text transform="rotate(-45,{lx},{ly})" x="{lx}" y="{ly}" font-size="10" fill="#666" text-anchor="end">{shortName}</text>""");
        }

        sb.AppendLine("</svg>");

        // 包装在带滚动条的 div 中
        return $"""
            <div style="margin:28px 0;">
                <h3 style="border-left:3px solid #6366f1;padding-left:10px;margin-bottom:15px;">性能耗时分布 (共 {display.Count} 项)</h3>
                <div style="overflow-x:auto; background:#fff; border:1px solid #e2e8f0; border-radius:10px; padding:10px;">
                    {sb}
                </div>
            </div>
         """;
    }

    // ── HTML 模板
    private static string HtmlHeader(string title) => $$"""
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
        <meta charset="UTF-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{System.Web.HttpUtility.HtmlEncode(title)}}</title>
        <style>
          :root { --success:#22c55e;--warning:#f59e0b;--danger:#ef4444;--info:#3b82f6;--muted:#64748b; }
          *{box-sizing:border-box;margin:0;padding:0;}
          body{font-family:'Segoe UI',system-ui,sans-serif;font-size:14px;color:#1e293b;background:#f8fafc;padding:24px;}
          h1{font-size:22px;font-weight:500;margin-bottom:8px;}
          h2{font-size:18px;font-weight:500;margin:28px 0 12px;border-left:3px solid #6366f1;padding-left:10px;}
          h3{font-size:15px;font-weight:500;margin:16px 0 8px;color:var(--muted);}
          .summary-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:12px;margin:20px 0;}
          .card{background:#fff;border:1px solid #e2e8f0;border-radius:10px;padding:16px;}
          .card-value{font-size:28px;font-weight:500;margin-bottom:4px;}
          .card-label{font-size:12px;color:var(--muted);}
          .card-sub{font-size:11px;color:var(--muted);margin-top:4px;}
          .success{color:var(--success);} .warning{color:var(--warning);}
          .danger{color:var(--danger);} .info{color:var(--info);}
          .section-header { display: flex; justify-content: space-between; align-items: center; margin: 2rem 0 1rem; }
          table{width:100%;border-collapse:collapse;background:#fff;border-radius:10px;overflow:hidden;box-shadow:0 1px 3px rgba(0,0,0,.06);margin-bottom:20px;}
          th{background:#f1f5f9;font-weight:500;font-size:13px;padding:10px 12px;text-align:left;}
          td{padding:9px 12px;border-top:1px solid #f1f5f9;font-size:13px;vertical-align:top;}
          tr:hover td{background:#fafbff;}
          .badge{display:inline-block;padding:2px 9px;border-radius:12px;font-size:12px;font-weight:500;}
          .badge-success{background:#dcfce7;color:#166534;} .badge-warning{background:#fef9c3;color:#854d0e;}
          .badge-danger{background:#fee2e2;color:#991b1b;} .badge-secondary{background:#f1f5f9;color:#475569;}
          .error-cell{color:#dc2626;font-size:12px;max-width:280px;word-break:break-all;}
          .warn-cell{color:#854d0e;background:#fef9c3;border-left:3px solid #eab308;padding:8px 10px;font-size:12px;border-radius:4px;}
          @media print{body{background:#fff;padding:0;} .summary-grid{break-inside:avoid;}
        </style>
        </head><body>
        <h1>{{System.Web.HttpUtility.HtmlEncode(title)}}</h1>
        <p style="color:var(--muted);font-size:13px;margin-bottom:20px">生成时间：{{DateTime.Now:yyyy-MM-dd HH:mm:ss}}</p>
    """;

    private static string HtmlFooter() => """
            <script>
                // 表格过滤逻辑
                function filterTable(inputId, tableId) {
                    const input = document.getElementById(inputId);
                    const filter = input.value.toLowerCase();
                    const table = document.getElementById(tableId);
                    const trs = table.getElementsByTagName("tr");
                    for (let i = 1; i < trs.length; i++) {
                        const text = trs[i].textContent.toLowerCase();
                        trs[i].style.display = text.includes(filter) ? "" : "none";
                    }
                }

                // 表格排序逻辑
                function sortTable(tableId, colIndex) {
                    const table = document.getElementById(tableId);
                    let rows, switching, i, x, y, shouldSwitch, dir, switchcount = 0;
                    switching = true;
                    dir = "asc";
                    while (switching) {
                        switching = false;
                        rows = table.rows;
                        for (i = 1; i < (rows.length - 1); i++) {
                            shouldSwitch = false;
                            x = rows[i].getElementsByTagName("TD")[colIndex];
                            y = rows[i + 1].getElementsByTagName("TD")[colIndex];
                            
                            // 处理数值排序
                            let xVal = x.getAttribute("data-value") ? parseFloat(x.getAttribute("data-value")) : x.innerHTML.toLowerCase();
                            let yVal = y.getAttribute("data-value") ? parseFloat(y.getAttribute("data-value")) : y.innerHTML.toLowerCase();
                            
                            if (dir == "asc") {
                                if (xVal > yVal) { shouldSwitch = true; break; }
                            } else if (dir == "desc") {
                                if (xVal < yVal) { shouldSwitch = true; break; }
                            }
                        }
                        if (shouldSwitch) {
                            rows[i].parentNode.insertBefore(rows[i + 1], rows[i]);
                            switching = true;
                            switchcount++;
                        } else {
                            if (switchcount == 0 && dir == "asc") {
                                dir = "desc";
                                switching = true;
                            }
                        }
                    }
                }
            </script>
        </body>
        </html>
    """;

    private static string SummaryCard(string label, string value, string colorClass, string sub) => $"""
        <div class="card">
          <div class="card-value {colorClass}">{value}</div>
          <div class="card-label">{label}</div>
          <div class="card-sub">{sub}</div>
        </div>
    """;
}
