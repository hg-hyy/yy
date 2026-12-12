using Core.Enums;
using Newtonsoft.Json;
using System.Collections.ObjectModel;

namespace Core.Models;

public class TestPlan : TestBase
{
    // Id 保持 null 默认（见 TestBase 设计约束 1：CombineTestPlans 依赖 Id == null 判定导入文档）
    public TestType Type { get; set; } = TestType.Functional;

    public DocStatus Status { get; set; } = DocStatus.Draft;

    public ObservableCollection<TestCase> TestCases { get; set; } = new();

    /// <summary>
    /// "尚未选中任何方案"（2026-11-22）。
    ///
    /// <para><b>为什么需要它</b>：<c>SelectionContext.TestPlan</c> 初始化为 <c>new TestPlan()</c>
    /// 而不是 null，所以 <c>context.TestPlan == null</c> 永远为 false —— 没选方案时
    /// 生成用例不会报"请先选择方案"，而是拿着**空方案**去调模型，模型就凭空编一套用例出来，
    /// 用户以为那是"按方案生成的"。这类"应该拒绝却继续跑"比抛异常危险得多。</para>
    ///
    /// <para>判据用三个字段都空：Id（选中/生成的方案都有）、Content（方案正文）、
    /// FilePath（从磁盘加载的也有）。任一有值就说明是真的方案对象。</para>
    /// </summary>
    [JsonIgnore]
    public bool IsEmpty =>
        string.IsNullOrEmpty(Id) && string.IsNullOrEmpty(Content) && string.IsNullOrEmpty(FilePath);
}

