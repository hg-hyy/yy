using Agent.Services;
using System.ComponentModel;
using System.Text;

namespace Agent.Tools;

/// <summary>
/// 知识库（RAG 文档库）工具：让"把文档收进来"这件事变成一个动作，而不是三步手工。
///
/// <para><b>为什么不是"给个路径让它自己拷"</b>：模型不知道 <c>{bin}/TestStudio/Docs</c>
/// 在哪（工作区之外、还带中文产品名），猜错一次就写成 <c>Docs</c> 相对目录；
/// 就算拷对了，索引不重建，检索还是空的 —— 表现成"我放进去了它却说不知道"。
/// 所以入口必须同时负责**落盘 + 建索引 + 说清结果**。</para>
///
/// <para><b>token 口径</b>：四个工具共约 900 字符 schema，归在「知识库」意图组，
/// 只在用户提知识库/文档入库/RAG 时才随路由挂上，不做常驻。</para>
/// </summary>
public static class KnowledgeBaseTools
{
    private static KnowledgeBaseService? Kb => KnowledgeBaseService.Current;

    private static string NotReady => "知识库服务未初始化（Agent 还没启动完成，或本次启动失败）。";

    [Description("查看本地知识库（RAG 文档库）：目录绝对路径、收录了哪些文档、哪些还没建索引。"
        + "回答“知识库在哪”“收了什么文档”“为什么检索不到”时用。只读，不建索引。")]
    public static string GetKnowledgeBaseInfo()
    {
        var kb = Kb;
        if (kb == null) return NotReady;
        return kb.Describe();
    }

    [Description("重建知识库索引：把 Docs 目录里新增/修改的文档抽文本并向量化，之后 SearchDocs 才检索得到。"
        + "往目录里放过文档就必须调它。默认只处理变化的文件（快），force=true 才全量重跑（慢，换 embedding 模型后用）。")]
    public static async Task<string> ReindexKnowledgeBase(bool force = false)
    {
        var kb = Kb;
        if (kb == null) return NotReady;

        if (!kb.IsReady)
            return $"索引没建：知识库检索未启用（{kb.NotReadyReason ?? "RAG 未初始化"}）。\n"
                 + "文档可以继续放，但 SearchDocs 搜不到；启用 RAG（设置 → AI 模型 → RAG）后重启会全量索引一次。";

        try
        {
            var report = await kb.ReindexAsync(force);
            var sb = new StringBuilder();
            sb.AppendLine($"索引完成：{report.Summary()}");
            sb.AppendLine($"目录：{report.DocsDirectory}");
            if (report.Failed > 0)
                sb.AppendLine($"> {report.Failed} 个文件抽不出文本（多为扫描件/加密文档），已跳过；需要的话先 OCR 成可复制文本。");
            sb.AppendLine("现在可以用 `SearchDocs(query)` 检索这些文档。");
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"索引失败：{ex.Message}";
        }
    }

    [Description("把本地文件加入知识库（需审批）：支持 .md/.txt/.docx/.pdf，传目录会递归收集；同名不同内容不覆盖，"
        + "会另存为 name_2.ext。加入后默认立刻建索引。sourcePath 必须给绝对路径。")]
    public static async Task<string> AddToKnowledgeBase(string sourcePath, bool reindex = true)
    {
        var kb = Kb;
        if (kb == null) return NotReady;
        if (string.IsNullOrWhiteSpace(sourcePath)) return "错误：sourcePath 为空。";
        if (!Path.IsPathRooted(sourcePath))
            return $"错误：[{sourcePath}] 不是绝对路径。请给完整路径（如 C:\\Users\\me\\Desktop\\方案.docx）。";

        var outcomes = await kb.ImportAsync([sourcePath]);
        if (outcomes.Count == 0)
            return $"没有可加入的文件：{sourcePath}\n（只收 {string.Join('/', Agent.Rag.RagIndexer.SupportedExtensions)}）";

        var sb = new StringBuilder();
        sb.AppendLine($"知识库目录：{kb.Root}");
        foreach (var o in outcomes.Take(30))
        {
            var mark = o.Copied ? "已加入" : "跳过";
            sb.AppendLine($"- {mark}：{Path.GetFileName(o.Source)}{(o.Note.Length > 0 ? $"（{o.Note}）" : "")}");
        }
        if (outcomes.Count > 30) sb.AppendLine($"…其余 {outcomes.Count - 30} 个略");

        var copied = outcomes.Count(o => o.Copied);
        if (copied == 0)
            return sb.ToString().TrimEnd() + "\n没有新文件需要索引。";

        if (reindex)
        {
            sb.AppendLine();
            sb.AppendLine(await ReindexKnowledgeBase());
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("> 还没建索引：调 `ReindexKnowledgeBase` 之后 SearchDocs 才搜得到。");
        }

        return sb.ToString().TrimEnd();
    }

    [Description("把一份文档的要点注册成知识型技能（需审批）：正文常驻提示词、按 keywords 触发注入，"
        + "细节仍留在向量库里用 SearchDocs 查。keywords 用逗号分隔的 3~8 个触发词（如“测试方案,用例设计,覆盖范围”），"
        + "summary 写 300~800 字要点（含关键结论/数字/字段名）。同名技能会被覆盖更新。")]
    public static async Task<string> CreateKnowledgeSkill(
        string name,
        string keywords,
        string summary,
        [Description("可选：知识库 Docs 里的文件名，用于标注出处并附原文开头")] string docFile = "")
    {
        var kb = Kb;
        if (kb == null) return NotReady;

        try
        {
            return await kb.CreateSkillAsync(name, keywords, summary, docFile);
        }
        catch (Exception ex)
        {
            return $"创建知识型技能失败：{ex.Message}";
        }
    }
}
