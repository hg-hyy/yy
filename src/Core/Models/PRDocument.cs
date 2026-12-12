using Core.Enums;

namespace Core.Models;

public class PRDocument : TestBase
{
    // Id / Name / Description / FilePath / Content / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase。
    public PRDocument() : base(generateId: true) { }

    public TestType Type { get; set; } = TestType.Functional;
}
