using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Core.Enums;
using Core.Interfaces;
using Core.Models;

namespace Core.Services;

/// <summary>一批缺陷草稿的处理结果.<c>Describe()</c> 直接进工具返回/日志.</summary>
public sealed record DefectDraftResult(
    int Created,
    int SkippedExisting,
    int SkippedNotWorth,
    IReadOnlyList<TestBug> Drafts,
    string? Error = null)
{
    public string Describe()
    {
        if (Error is not null) return "缺陷草稿：生成失败（" + Error + "）";

        var parts = new List<string>
        {
            $"新建草稿 {Created} 条",
            $"已存在跳过 {SkippedExisting} 条",
        };

        if (SkippedNotWorth > 0)
            parts.Add($"不该建单 {SkippedNotWorth} 条（环境/未验证/用例缺陷）");

        return "缺陷草稿：" + string.Join("｜", parts) + "。";
    }
}

/// <summary>
/// 失败用例 → 缺陷**草稿**(2026-11-18,L2 第 4 项下半).
///
/// <para><b>为什么是草稿而不是正式单</b>:自动建单的价值是"别让失败只躺在日志里",
/// 但它判不准"这是产品缺陷还是用例写错了"(实测 16 条文档/实机差异里有 5 条直接让断言不成立).
/// 直接进正式缺陷池的后果是池子被污染,人开始不信缺陷列表——比不建更糟.
/// 所以:自动建,显式标 <see cref="TestBug.IsDraft"/>,报告里单列,统计里排除,等人确认.</para>
///
/// <para><b>幂等</b>:Id 由"执行批次 + 用例项"决定(不是时间戳),并按
/// "RunId + TestCaseItemId"查重.同一批失败跑十遍,报告生成五次,都只有一条草稿.
/// 这是它敢在"执行时"和"报告时"两个入口都调用的前提.</para>
///
/// <para><b>不建的情况</b>:环境问题(登录/浏览器/超时),人工跳过,熔断,缺预期内容
/// ——判据复用 <see cref="FailureTriage.WorthFiling"/>,与执行期完全一致.</para>
/// </summary>
public static class DefectDraftService
{
    private const string DefaultModule = "自动化测试模块";

    /// <summary>
    /// 为一个失败的用例项构建草稿;不该建单时返回 null(调用方据此计数).
    /// <para>纯函数:不读写存储,便于单测与"先看再决定".Id 是确定性的,同样输入必得同样 Id.</para>
    /// </summary>
    public static TestBug? Build(
        TestCase result,
        TestCaseItem item,
        string productName,
        string version,
        string? createdBy = null,
        DateTime? now = null)
    {
        if (result is null || item is null) return null;
        if (item.Status != TestCaseStatus.Failed) return null;

        var code = ResolveFailureCode(item);
        if (!FailureTriage.WorthFiling(code)) return null;

        var at = now ?? DateTime.Now;
        var runId = result.Id ?? "";
        var itemId = item.Id ?? "";

        var actual = FirstNonEmpty(item.ActualResult, item.ErrorMessage, "测试用例执行失败（未记录原因）");
        var expected = RawText(item, "预期输出") ?? RawText(item, "预期结果") ?? "系统按预期正常工作。";
        var steps = RawText(item, "步骤描述") ?? BuildSteps(item);

        var bug = new TestBug
        {
            Id = DraftId(runId, itemId),
            Name = $"[草稿] {item.DisplayName ?? item.Name ?? "(未命名用例)"}",

            ActualResult = actual,
            ExpectedResult = expected,
            StepsToReproduce = steps,
            StackTrace = item.ErrorMessage ?? "",
            ScreenshotPath = item.ScreenshotPath ?? "",

            // 结构化失败信息:缺陷池可按分类/来源统计(草稿也保留,方便确认时直接用)
            FailureCategory = FailureTriage.CategoryName(code),
            FailureCode = code.ToString(),
            SuspectSource = FailureTriage.SuspectSource(code),
            IsRetryable = item.TestCaseSteps?.Any(s => s.Status == TestStepStatus.Blocked && s.IsRetryableFailure) == true,

            Product = productName,
            Module = DefaultModule,
            ProductName = productName,
            Version = version,
            DiscoveredInVersion = version,
            FixedInVersion = string.Empty,

            TestCaseId = FirstNonEmpty(result.SourceTestCaseId, result.Id, ""),
            TestCaseItemId = itemId,
            TestCaseItemName = item.DisplayName ?? item.Name ?? "",
            TestPlanId = result.TestPlanId ?? "",
            RunId = runId,

            // 草稿不预设"严重":断言失败通常更值得看,元素定位常常只是 UI 变了
            Severity = code == TestFailureCode.ElementNotFound ? BugSeverity.Medium : BugSeverity.High,
            Priority = 2,
            Status = BugStatus.Active,
            IsDraft = true,

            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? "AI_Agent" : createdBy,
            ImportOrCreatedDate = at.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = at,
        };

        bug.History.Add(new BugHistoryItem
        {
            Index = 1,
            Date = bug.ImportOrCreatedDate,
            User = bug.CreatedBy,
            Action = "由失败用例自动生成（草稿，待人工确认后转正式缺陷）。",
        });

        return bug;
    }

    /// <summary>
    /// 为一批执行结果补建草稿(幂等).执行结束时与报告生成前各调一次是安全的.
    /// </summary>
    public static DefectDraftResult EnsureDrafts(
        IStorageService storage,
        string productName,
        string version,
        IEnumerable<TestCase> results,
        string? createdBy = null,
        DateTime? now = null)
    {
        if (storage is null || results is null)
            return new DefectDraftResult(0, 0, 0, [], "没有存储或执行结果");

        // 已有草稿(含正式单):按 RunId + TestCaseItemId 去重.
        // 读失败也要继续建(宁可多一条待确认),但把原因带回去,不静默.
        List<TestBug> existing = [];
        string? error = null;
        try
        {
            existing = storage.GetAll<TestBug>(FolderCategory.Bugs, productName, version) ?? [];
        }
        catch (Exception ex)
        {
            error = "读取已有缺陷失败：" + ex.Message;
        }

        return EnsureCore(existing, results, productName, version, createdBy, now,
            save: bug => storage.SaveBug(bug), readError: error);
    }

    /// <summary>
    /// 幂等补建的核心(纯逻辑 + 注入落盘):单测/无存储场景直接用这个重载,不必造一个完整 IStorageService.
    /// </summary>
    public static DefectDraftResult EnsureCore(
        IReadOnlyList<TestBug> existing,
        IEnumerable<TestCase> results,
        string productName,
        string version,
        string? createdBy,
        DateTime? now,
        Action<TestBug> save,
        string? readError = null)
    {
        var created = new List<TestBug>();
        int skippedExisting = 0, skippedNotWorth = 0;
        string? error = readError;

        if (results is null) return new DefectDraftResult(0, 0, 0, created, error);

        var knownKeys = (existing ?? [])
            .Where(b => b is not null)
            .Select(Key)
            .Where(k => k.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var at = now ?? DateTime.Now;

        foreach (var result in results)
        {
            if (result?.TestCaseItemList is null) continue;

            foreach (var item in result.TestCaseItemList)
            {
                var draft = Build(result, item, productName, version, createdBy, at);

                if (draft is null)
                {
                    // 只需要区分"失败但不该建单"与"本来就没失败"
                    if (item?.Status == TestCaseStatus.Failed) skippedNotWorth++;
                    continue;
                }

                if (!knownKeys.Add(Key(draft)))
                {
                    skippedExisting++;
                    continue;
                }

                try
                {
                    save(draft);
                    created.Add(draft);
                }
                catch (Exception ex)
                {
                    error ??= "保存草稿失败：" + ex.Message;
                }
            }
        }

        return new DefectDraftResult(created.Count, skippedExisting, skippedNotWorth, created, error);
    }

    /// <summary>确定性 Id(同一批次 + 同一用例项 ⇒ 同一文件).只保留字母数字,避免非法文件名字符.</summary>
    public static string DraftId(string? runId, string? itemId)
    {
        var run = Sanitize(runId, 8);
        var item = Sanitize(itemId, 8);
        return $"BUG-DRAFT-{run}-{item}".TrimEnd('-');
    }

    private static string Sanitize(string? raw, int take)
    {
        var chars = (raw ?? "").Where(char.IsLetterOrDigit).ToArray();
        var text = new string(chars);
        return text.Length <= take ? text : text[..take];
    }

    private static string Key(TestBug bug)
        => $"{bug.RunId}|{bug.TestCaseItemId}";

    private static TestFailureCode ResolveFailureCode(TestCaseItem item)
    {
        // 执行期已经把分类写在失败步骤上:优先用它,避免两套判据给出不同结论
        var fromStep = item.TestCaseSteps?
            .FirstOrDefault(s => s.Status == TestStepStatus.Blocked && s.FailureCode != TestFailureCode.None)
            ?.FailureCode;

        if (fromStep is { } code && code != TestFailureCode.None) return code;

        return FailureTriage.Classify(FirstNonEmpty(item.ErrorMessage, item.ActualResult, null));
    }

    private static string BuildSteps(TestCaseItem item)
    {
        if (item.TestCaseSteps is null || item.TestCaseSteps.Count == 0) return "";

        var sb = new StringBuilder();
        foreach (var step in item.TestCaseSteps.OrderBy(s => s.StepNumber))
            sb.AppendLine($"{step.StepNumber}. {step.EditableStepAction}");

        return sb.ToString().TrimEnd();
    }

    private static string? RawText(TestCaseItem item, string key)
    {
        try
        {
            return item.RawData is not null && item.RawData.TryGetValue(key, out var v)
                ? v?.ToString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
}
