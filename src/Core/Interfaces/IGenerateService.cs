using Core.Enums;
using Core.Models;


namespace Core.Interfaces;

public interface IGenerateService
{
    void OnRunWorkflow(string requirement);

    // ★ ct 为可选参数（默认 None）：既有调用方无需改动，后台任务/取消按钮可以把它一路
    //   传到 AI 调用与工作流执行器，实现"点了取消就真的停"。
    Task<GenerationResult> GenerateTestPlan(ProductModel productModel, SelectionContext context, CancellationToken ct = default, TestType type = TestType.Functional);
    Task<GenerationResult> GenerateTestCase(ProductModel productModel, SelectionContext context, CancellationToken ct = default);
    Task<GenerationResult> GenerateTestReport(ProductModel productModel, SelectionContext context, CancellationToken ct = default, TestType type = TestType.Functional);

    Task<GenerationResult> GenerateMindmap(ProductModel productModel, SelectionContext context, CancellationToken ct = default);
    Task<GenerationResult> GenerateTestApi(ProductModel productModel, SelectionContext context, CancellationToken ct = default);
    Task<GenerationResult> GenerateSmokeTestCase(ProductModel productModel, SelectionContext context, CancellationToken ct = default);
    Task<GenerationResult> GenerateTestScenario(ProductModel productModel, SelectionContext context, CancellationToken ct = default);
    Task<GenerationResult> GenerateTestFlow(ProductModel productModel, SelectionContext context, CancellationToken ct = default);
    Task<GenerationResult> GenerateAutomationScript(ProductModel productModel, SelectionContext context, CancellationToken ct = default);

    Task<TestCase?> GenerateFromCodegenStepsAsync(List<ToolCallStep> steps, TestCaseTemplate? template, TestPlan? plan, string caseName, CancellationToken ct = default);

    Task<bool> AppendCodegenStepsAsync(TestCase existingCase,List<ToolCallStep> newSteps,CancellationToken ct = default);

    Task<FlowModel> GenerateFromDescriptionAsync(string description, CancellationToken ct);
    Task<FlowModel> GenerateFromGherkinAsync(string gherkin, CancellationToken ct);

     void AutoLayout(FlowModel graph);
}
