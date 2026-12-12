using System.Text;
using Core.Enums;
using Newtonsoft.Json;

namespace Core.Reporting;

/// <summary>
/// ★ 运行断点 / 续跑记录（2026-10-29）。
///
/// 解决的问题：
///   一轮跑几十上百条用例时，前面失败的那几条往往被淹没在长日志里；而"失败即停"又会
///   让后面的用例根本没跑。现在支持三种运行范围：
///     · 全部        —— 老行为；
///     · 仅上次失败  —— 断点续跑：只重跑上一轮失败/跳过的用例；
///     · 按功能模块  —— 分片：只跑某个模块（如只跑"报警管理"）。
/// </summary>
public static class RunResumeStore
{
    public const string FileName = "last-run.json";

    /// <summary>一条用例的执行结果快照。</summary>
    public class Entry
    {
        [JsonProperty("id")]
        public string Id { get; set; } = "";

        [JsonProperty("name")]
        public string Name { get; set; } = "";

        [JsonProperty("module")]
        public string Module { get; set; } = "";

        /// <summary>★ A6：用例优先级（P0/P1…），分片与分组统计用。</summary>
        [JsonProperty("priority")]
        public string Priority { get; set; } = "";

        /// <summary>★ A6：用例标签（逗号分隔）。</summary>
        [JsonProperty("tags")]
        public string Tags { get; set; } = "";

        [JsonProperty("status")]
        public string Status { get; set; } = "";

        [JsonProperty("finishedAt")]
        public DateTime FinishedAt { get; set; } = DateTime.Now;
    }

    /// <summary>一轮运行的快照。</summary>
    public class Snapshot
    {
        [JsonProperty("runId")]
        public string RunId { get; set; } = "";

        [JsonProperty("finishedAt")]
        public DateTime FinishedAt { get; set; } = DateTime.Now;

        [JsonProperty("target")]
        public string Target { get; set; } = "";

        [JsonProperty("entries")]
        public List<Entry> Entries { get; set; } = new();

        /// <summary>失败/跳过的用例 Id（断点续跑用）。</summary>
        [JsonIgnore]
        public IEnumerable<string> FailedIds => Entries
            .Where(e => e.Status == nameof(TestCaseStatus.Failed) || e.Status == nameof(TestCaseStatus.Skipped))
            .Select(e => e.Id);

        /// <summary>本轮涉及的模块（分片用）。</summary>
        [JsonIgnore]
        public IEnumerable<string> Modules => Entries
            .Select(e => e.Module)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct();

        /// <summary>★ A6：本轮涉及的优先级（P0 在前）。</summary>
        [JsonIgnore]
        public IEnumerable<string> Priorities => Entries
            .Select(e => e.Priority)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .OrderBy(x => x);

        /// <summary>★ A6：本轮涉及的全部标签。</summary>
        [JsonIgnore]
        public IEnumerable<string> Tags => Entries
            .SelectMany(e => (e.Tags ?? "").Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries))
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Distinct();
    }

    public static string Save(string dir, Snapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, FileName);
            File.WriteAllText(file, JsonConvert.SerializeObject(snapshot, Formatting.Indented), new UTF8Encoding(false));
            return file;
        }
        catch { return ""; }
    }

    public static Snapshot? Load(string dir)
    {
        try
        {
            string file = Path.Combine(dir, FileName);
            if (!File.Exists(file)) return null;
            return JsonConvert.DeserializeObject<Snapshot>(File.ReadAllText(file));
        }
        catch { return null; }
    }
}
