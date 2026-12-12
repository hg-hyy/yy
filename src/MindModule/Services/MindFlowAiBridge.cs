namespace MindModule.Services;

/// <summary>
/// MindFlow 工作台（X6 版）的 AI 桥接点。
///
/// 与 <see cref="MindMapAiBridge"/> 同一套路子：MindModule 不直接依赖 Agent 生成流程，
/// 静态委托由 App 启动时注入。
/// </summary>
public static class MindFlowAiBridge
{
    /// <summary>
    /// 流程图生成器：入参 = 用户上下文文本（大纲 + 附加要求），返回值 = AI 原文（mermaid 代码块或纯文本）。
    /// 由 App 启动时注入；未注入时流程图 AI 按钮不可用。
    /// </summary>
    public static Func<string, Task<string>>? FlowchartRunner { get; set; }

    public static bool IsFlowAvailable => FlowchartRunner != null;

    /// <summary>
    /// 思维导图生成器：入参 = 用户上下文文本（提示词 + 当前图内容大纲），
    /// 返回值 = AI 原文（Markdown 大纲，由前端 <c>js/4.ai.js</c> 的 <c>aiBuildMindMap</c> 渲染）。
    ///
    /// 与 <see cref="FlowchartRunner"/> 对称：让 MindFlow 的 AI 弹窗能**直接在当前画布上**
    /// 生成思维导图，而不是去项目里生成一份文档。未注入时回退到 MindMapAiBridge 的老链路。
    /// </summary>
    public static Func<string, Task<string>>? MindMapRunner { get; set; }

    public static bool IsMindAvailable => MindMapRunner != null;

    /// <summary>
    /// 思维导图生成系统提示词：约束输出为「标题层级 + 2 空格缩进列表」的 Markdown 大纲，
    /// 与前端 <c>parseOutlineLines</c> 的解析规则一一对应。
    /// </summary>
    public const string MindMapSystemPrompt = """
        你是一名测试思维导图设计师。请根据用户提供的材料，输出一张思维导图的 Markdown 大纲。

        硬性要求：
        1. 只输出 Markdown，不要任何解释文字，不要 JSON，不要代码块围栏。
        2. 层级只用两种写法：
           - 标题：`# 一级` / `## 二级` / `### 三级`（最多四级）
           - 列表：`- 内容`，每深一级**用 2 个空格缩进**
        3. 根节点（`#`）是整个导图的主题，全篇有且只有一个。
        4. 一个节点一行，文字精炼（建议不超过 18 个字），用动宾结构（如「验证跨天曲线显示完整」）。
        5. 重点覆盖：正常功能、异常/健壮性（断网、无效输入、权限不足、超时、格式错误）、边界值、UI/交互。
           **异常与边界分支要明显多于正常分支**。
        6. 不要虚构材料中不存在的业务模块；材料不足时可以按通用软件测试维度补全。

        示例：
        # 登录功能测试
        ## 正常用例
        - 输入正确的用户名密码
          - 提示登录成功并跳转首页
        ## 异常用例
        - 密码错误提示
          - 提示「用户名或密码错误」且不区分是用户名还是密码错
        ## 边界用例
        - 空用户名与空密码校验
        """;

    /// <summary>
    /// 流程图生成系统提示词：约束输出为 mermaid flowchart 语法，
    /// 节点形状与前端 <c>js/4.ai.js</c> 的解析规则一一对应。
    /// </summary>
    public const string FlowchartSystemPrompt = """
        你是一名软件流程图设计师。请根据用户提供的材料，生成一张流程图，输出严格的 mermaid flowchart 语法。

        硬性要求：
        1. 只输出一个 ```mermaid 代码块，代码块外不要写任何解释。
        2. 第一行必须是 `flowchart TD`（除非用户明确要求方向）。
        3. 节点形状约定（务必遵守）：
           - 开始 / 结束：圆角胶囊  如  S([开始])
           - 处理步骤：方括号矩形  如  A[处理数据]
           - 判断 / 分支：菱形      如  C{是否通过？}
           - 输入 / 输出：平行四边形 如  D[/读取配置/]
           - 连接点 / 转接：双圆     如  X((A))
        4. 连线语法：A --> B；带文字的连线写成 A -->|是| B。
        5. 节点文字要简洁（建议不超过 12 个字）；判断节点必须有"是/否"两条出口连线。
        6. 不要使用 subgraph、classDef、style、click 等扩展语法；不要虚构材料之外的步骤。
        """;
}
