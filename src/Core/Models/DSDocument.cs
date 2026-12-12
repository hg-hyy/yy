using Core.Enums;

namespace  Core.Models;

public class DSDocument : TestBase
{
    // Id / Name / Description / FilePath / Content / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase。
    public DSDocument() : base(generateId: true) { }

    public TestType Type { get; set; } = TestType.Functional;
}
