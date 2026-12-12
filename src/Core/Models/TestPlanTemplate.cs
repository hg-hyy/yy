using Core.Enums;

namespace Core.Models;

public enum TestPlanType
{
    Functional,
    Performance,
    Stability,
    Safety,
    API
}

public class TestPlanTemplate : TestBase
{
    // Id / Name / Description / Content / FilePath / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase。
    // Type 是 TestPlanType（与 TestReportType 不同），所以留在派生类。
    public TestPlanTemplate() : base(generateId: true)
    {
        // 方案模板只有"导入"来源，保持旧的字段默认值。
        Origin = DocOrigin.Import;
    }

    public TestPlanType Type { get; set; } = TestPlanType.Functional;
}
