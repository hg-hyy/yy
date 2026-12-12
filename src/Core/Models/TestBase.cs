using Core.Enums;

namespace Core.Models;

/// <summary>
/// 测试域所有业务文档的统一基类（TestCase / TestBug / TestPlan / TestScript /
/// TestCaseTemplate / TestReportTemplate / TestReport / TestPlanTemplate /
/// ApiRequestModel / PRDocument / DSDocument / ScenarioModel）。
///
/// 设计约束（改动前请先读）：
/// 1) <b>Id 默认必须为 null</b>。GenerateService.CombineTestPlans 用 `testPlan.Id == null`
///    判定"尚未落盘的导入方案"，从而回落到读文件；若基类给 Id 一个 Guid 默认值，
///    该分支永久失效 → 导入的测试方案内容会变成空字符串（静默失败）。
///    需要自动 Id 的派生类用 `: base(generateId: true)` 显式声明。
/// 2) <b>Type / Status 不进基类</b>：TestReportTemplate 用 TestReportType、
///    TestPlanTemplate 用 TestPlanType、TestBug 用 BugStatus、ApiRequestModel 用 ApiStatus，
///    枚举类型各不相同，放进基类会迫使派生类用 new 隐藏成员，Json.NET 序列化结果随之分叉。
/// 3) 所有成员走 SetProperty（INPC）：WPF 绑定只认属性，旧代码里 Origin/Name 是公有字段，
///    绑定不刷新；统一到基类后顺带修掉这个隐患。
/// </summary>
public abstract class TestBase : BindableBase, ITestBase, IProductResource
{
    /// <param name="generateId">
    /// true 时在构造阶段生成 Guid 作为 Id（等价于旧代码里 `Id { get; set; } = Guid.NewGuid().ToString()`）。
    /// 默认 false，保持 Id 为 null 的旧语义。
    /// </param>
    protected TestBase(bool generateId = false)
    {
        if (generateId) _id = Guid.NewGuid().ToString();
    }

    private string _id;
    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    private string _description = string.Empty;
    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value);
    }

    private string _filePath = string.Empty;
    public string FilePath
    {
        get => _filePath;
        set => SetProperty(ref _filePath, value);
    }

    private string _content = string.Empty;
    public string Content
    {
        get => _content;
        set => SetProperty(ref _content, value);
    }

    private DocOrigin _origin = DocOrigin.Generate;
    public DocOrigin Origin
    {
        get => _origin;
        set => SetProperty(ref _origin, value);
    }

    private string _createBy = "AI";
    public string CreateBy
    {
        get => _createBy;
        set => SetProperty(ref _createBy, value);
    }

    private string _importOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public string ImportOrCreatedDate
    {
        get => _importOrCreatedDate;
        set => SetProperty(ref _importOrCreatedDate, value);
    }

    private DateTime _lastModifiedDate;
    public DateTime LastModifiedDate
    {
        get => _lastModifiedDate;
        set => SetProperty(ref _lastModifiedDate, value);
    }

    private string _productName = string.Empty;
    public string ProductName
    {
        get => _productName;
        set => SetProperty(ref _productName, value);
    }

    private string _version = string.Empty;
    public string Version
    {
        get => _version;
        set => SetProperty(ref _version, value);
    }

    /// <summary>派生类构造阶段需要新 Id 时调用（等价于旧的字段初始化器）。</summary>
    protected void AssignNewId() => Id = Guid.NewGuid().ToString();

    /// <summary>落盘前统一刷新修改时间，避免各保存路径各写一套。</summary>
    public void Touch() => LastModifiedDate = DateTime.Now;
}
