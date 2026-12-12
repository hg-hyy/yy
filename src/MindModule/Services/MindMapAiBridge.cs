namespace MindModule.Services;

/// <summary>
/// 脑图工作台里的「AI 生成」按钮与 Agent 生成工具之间的桥接点。
///
/// 为什么要一个静态委托：真正调 AI 的能力在 Agent 模块（<c>IGenerateService.GenerateMindmap</c>），
/// 而 MindModule 不应该直接依赖 Agent 的生成流程。App 启动时把实现注入进来，
/// 与既有的 <c>BuiltinTools.TestMindGenerator</c> 是同一套做法。
///
/// 约定：返回一段给用户看的中文结果说明；未注入时 <see cref="Runner"/> 为 null。
/// </summary>
public static class MindMapAiBridge
{
    /// <summary>
    /// 用当前上下文里选中的「测试方案文档」跑一次 AI 生成，返回结果说明。
    /// 由 App 启动时注入。
    /// </summary>
    public static Func<Task<string>>? Runner { get; set; }

    public static bool IsAvailable => Runner != null;
}
