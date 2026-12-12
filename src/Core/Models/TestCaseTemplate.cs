using Core.Enums;

namespace Core.Models;

public class TestCaseTemplate : TestBase
{
    // Id / Name / Description / FilePath / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase。
    public TestCaseTemplate() : base(generateId: true)
    {
        // 用例模板只有"导入"来源，保持旧的字段默认值。
        Origin = DocOrigin.Import;
    }

    public List<string> ColumnNames { get; set; } = new(); // 存储 Excel 的真实列名
}
