using Core.Enums;

namespace Core.Models;


public class ScriptLanguageOption
{
    public string Name { get; set; }
    public string Extension { get; set; }
    public ScriptLanguage LanguageEnum { get; set; } // 对应模型层的枚举
}


public class TestScript : TestBase
{
    // Id / Name / Description / Content / FilePath / Origin / CreateBy /
    // ImportOrCreatedDate / LastModifiedDate 均来自 TestBase（均为 INPC，绑定照旧刷新）。
    public TestScript() : base(generateId: true) { }

    public TestType Type { get; set; } = TestType.Functional;

    public DocStatus Status { get; set; } = DocStatus.Draft;
    public ScriptLanguage Language { get; set; }

    public string Extension => Language switch
    {
        ScriptLanguage.Python => ".py",
        ScriptLanguage.JavaScript => ".js",
        _ => ".txt"
    };

    public string RelatedDocName { get; set; } // 关联的需求文档名称

    // UI 显示逻辑
    public string DisplayInfo => $"[{Language}] {Name}";
}