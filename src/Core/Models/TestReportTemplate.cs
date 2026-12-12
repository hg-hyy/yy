using Core.Enums;

namespace Core.Models;

public enum TestReportType
{
    Functional,
    Performance,
    Stability,
    Safety,
    API
}

public class TestReportTemplate : TestBase
{
    // Id / Name / Description / Content / FilePath / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase。
    // Type 是 TestReportType（与 TestPlanType/TestType 不同的特化枚举），所以留在派生类。
    public TestReportTemplate() : base(generateId: true) { }

    public TestReportType Type { get; set; } = TestReportType.Functional;
}
