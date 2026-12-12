namespace AgentHost;

/// <summary>
/// 启动时核对运行时资产（2026-11-21）。
///
/// <para><b>为什么要专门查一遍</b>：这些文件缺失**不会报错**，表现只是
/// "agent 不听话 / 一个技能都没有 / SOP 整段不生效"。发布到另一台机器时，
/// 最常漏的就是 <c>TestStudio/</c> 这个目录（它和 exe 不在同一个拷贝动作里）。</para>
///
/// <para>只告警、不阻断：缺提示词还能聊，直接退出反而更难查。</para>
/// </summary>
internal static class RuntimeAssets
{
    /// <summary>必需项（缺了就是"能不报错但不好用"那类问题）。</summary>
    public static IReadOnlyList<string> Verify(Action<string> log)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "TestStudio");
        var missing = new List<string>();

        void CheckFile(string name)
        {
            var path = Path.Combine(root, name);
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                missing.Add(path);
            }
        }

        CheckFile("AGENTS.md");   // 应用级指令：每轮现读，缺了模型就"不认身份"
        CheckFile("SOP.md");      // 应用级 SOP：缺了段落注入为空

        var skills = Path.Combine(root, "DefaultSkills");
        if (!Directory.Exists(skills) || Directory.GetFiles(skills, "*", SearchOption.AllDirectories).Length == 0)
        {
            missing.Add(skills);
        }

        var agentDefs = Path.Combine(root, "DefaultAgents");
        if (!Directory.Exists(agentDefs) || Directory.GetFiles(agentDefs, "*.md").Length == 0)
        {
            missing.Add(agentDefs);
        }

        // 前端页面：缺了访问 / 就是 404。不列入 missing（纯 API 部署是合法用法），
        // 但必须提示 —— 现象是"同事打开白页"，而日志里什么都不说。
        if (!File.Exists(Path.Combine(root, "web", "index.html")))
        {
            log("   · 未找到 web\\index.html：访问 / 会 404（纯 API 部署可忽略；要页面请先构建前端再构建宿主）");
        }

        if (missing.Count == 0) return missing;

        log($"⚠ 运行时资产不全（{missing.Count} 项）—— 提示词/技能/子 Agent 会失效，但服务仍能起");
        foreach (var path in missing)
        {
            log($"   ✘ 缺: {path}");
        }

        log("   修法: 把产品的 TestStudio\\ 目录（AGENTS.md / SOP.md / DefaultSkills / DefaultAgents）");
        log("         拷到宿主 exe 同级目录；publish 输出里应当自带，缺失说明打包时漏了。");
        return missing;
    }
}
