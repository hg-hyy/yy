using Core.Enums;
using Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Core.Services;

/// <summary>
/// 内置默认用例的解析器（2026-11-18）。
///
/// <para><b>为什么单独抽成纯函数</b>：同一份 JSON 既被跑批工具（<c>run-sut-suite</c>）读，
/// 又要在产品启动时播种进用例库。两边各写一份解析必然走样（字段名、步骤编号、默认值各改各的），
/// 所以这里只做「JSON → TestCase」的纯映射，播种与跑批都调它。</para>
///
/// <para><b>Id 是幂等的唯一依据</b>：<c>DEF-&lt;文件名&gt;</c>。
/// 播种靠它判断"已经导过"，因此**不能随机生成**——换个随机 Id 每启动一次就多一份副本。
/// 用户改过的默认用例不会被覆盖（播种只补缺失，见 <c>StorageService.SeedDefaultCases</c>）。</para>
/// </summary>
public static class DefaultCaseParser
{
    /// <summary>默认用例挂在固定产品名下，避免落进"未指定产品"而在按产品过滤的视图里消失。</summary>
    public const string DefaultProductName = "内置默认用例";

    /// <summary>默认用例的版本号（与产品版本无关，仅用于分组）。</summary>
    public const string DefaultVersion = "1.0";

    /// <summary>Id 前缀：让默认用例一眼可辨，也便于日后整体清理。</summary>
    public const string IdPrefix = "DEF-";

    /// <summary>
    /// 解析一份默认用例文件。格式：
    /// <code>{ "module": "...", "cases": [ { "id","name","priority","covers","steps":[ {"action","tool","args","expected"} ] } ] }</code>
    /// </summary>
    /// <param name="json">文件全文</param>
    /// <param name="fileStem">文件名（不含扩展名），用于生成稳定 Id 与兜底 Name</param>
    /// <returns>解析失败或没有用例时返回 null（调用方按"跳过"处理，不要当成异常）</returns>
    public static TestCase? Parse(string json, string fileStem)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        JObject root;
        try
        {
            root = JObject.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root["cases"] is not JArray cases || cases.Count == 0) return null;

        var module = (string?)root["module"];
        if (string.IsNullOrWhiteSpace(module)) module = fileStem;

        var tc = new TestCase
        {
            Id = IdPrefix + fileStem,
            Name = module.Trim(),
            Description = $"内置默认用例（{module.Trim()}）。随产品发行，可直接执行；"
                        + "如需修改请另存为新用例——同名默认用例不会被后续发行覆盖。",
            ProductName = DefaultProductName,
            Version = DefaultVersion,
            Type = TestType.Functional,
            // 默认用例是发行资产，不需要再走人工审核；否则导入后每条都挂"待评审"，反而挡住直接执行
            IsReview = false,
        };

        foreach (var c in cases)
        {
            var item = new TestCaseItem
            {
                Id = ((string?)c["id"] ?? "").Trim(),
                Name = ((string?)c["name"] ?? "").Trim(),
            };

            int n = 0;
            foreach (var s in (c["steps"] as JArray) ?? new JArray())
            {
                n++;
                item.TestCaseSteps.Add(new TestCaseStep
                {
                    StepNumber = n,
                    StepAction = ((string?)s["action"] ?? "").Trim(),
                    ToolName = ((string?)s["tool"] ?? "").Trim(),
                    // args 原样存成 JSON 文本：执行链按 ToolArgs 反序列化，格式与跑批工具一致
                    ToolArgs = s["args"]?.ToString(Formatting.None) ?? "{}",
                    ExpectedResult = ((string?)s["expected"] ?? "").Trim(),
                });
            }

            // ★★★ 2026-11-18：**数据驱动的参数组必须一起带进来**。
            //   漏这一步的后果不是报错，而是"断言去页面里找一个永远不存在的字符串"：
            //   NAV-01 的步骤是「断言「{{菜单}}」页含 {{期望文案}}」，
            //   没有参数组 ⇒ 不展开 ⇒ assert 的 expected 就是字面量 "{{期望文案}}"
            //   ⇒ 每一条都失败，而失败信息看起来像 SUT 缺内容（实测踩到）。
            //   跑批工具与这里读的是同一份 JSON，两边口径必须一致。
            if (c["parameterSets"] is JArray sets)
            {
                foreach (var set in sets.OfType<JObject>())
                {
                    var row = new Dictionary<string, string>();
                    foreach (var prop in set.Properties())
                        row[prop.Name] = prop.Value?.ToString() ?? "";
                    if (row.Count > 0) item.ParameterSets.Add(row);
                }
            }

            // 一个步骤都没有的用例项会被执行链当成"空跑即通过"，直接丢掉更安全
            if (item.TestCaseSteps.Count == 0) continue;

            tc.TestCaseItemList.Add(item);
        }

        if (tc.TestCaseItemList.Count == 0) return null;

        // 同步「步骤描述/预期输出」派生列（RawData），否则用例表格里看不到步骤
        tc.SyncStepsToTestCaseList();
        return tc;
    }
}
