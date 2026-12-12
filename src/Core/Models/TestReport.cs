using Core.Enums;
using System.Collections.ObjectModel;

namespace Core.Models;

public class TestReport : TestBase
{
    // Id / Name / Description / FilePath / Content / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate / ProductName / Version 均来自 TestBase。
    // Id 保持 null 默认（与 TestPlan 一致，由保存流程赋 Id）。
    public TestType Type { get; set; } = TestType.Functional;

    public DocStatus Status { get; set; } = DocStatus.Draft;
    public ObservableCollection<TestCase> TestCases { get; set; } = new();

    public string TestPlanId { get; set; } = string.Empty; // 哪个计划生成的报告
}
