using Agent.Tools;
using Core.Enums;
using Core.Interfaces;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// ★ 2026-10-19：把「技能库」信息注入 Agent 上下文——
/// 旧实现里 Agent 既不知道技能库在哪，也不知道已装了什么、怎么装，
/// 用户问"你的技能放哪"只能瞎猜。本 Provider 每轮（技能集有变化时）注入：
///   ① 技能库绝对路径；② 已安装文件型技能清单（name + description）；
///   ③ 安装/卸载入口（InstallSkill/CreateSkill/UninstallSkill 工具）。
/// ★ 2026-10-23：模式过滤（ChatMode）。自控模式只列电气/自控类技能，
///   测试模式排除它们——两边都按模式收窄，避免跨模式上下文污染并压减 token。
/// </summary>
public class SkillLibraryContextProvider : AIContextProvider
{
    private readonly IStorageService _storage;
    private readonly ChatMode _mode;

    public SkillLibraryContextProvider(IStorageService storage, ChatMode mode = ChatMode.Test)
    {
        _storage = storage;
        _mode = mode;
    }

    /// <summary>电气/自控类技能判定。关键词表只在 Core.Services.SkillPaths 里写一份。</summary>
    public static bool IsControlDomainSkill(SkillLibrary.InstalledSkill skill)
        => skill != null && Core.Services.SkillPaths.IsControlDomain(skill.Name, skill.Description);

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var roots = SkillLibrary.ResolveRoots(_storage).Where(Directory.Exists).ToList();
        if (roots.Count == 0)
            return ValueTask.FromResult(new AIContext());

        var all = SkillLibrary.ScanInstalled(_storage);
        var skills = _mode == ChatMode.Control
            ? all.Where(IsControlDomainSkill).ToList()
            : all.Where(s => !IsControlDomainSkill(s)).ToList();

        // ★ 2026-10-31：**不再做"技能集不变就跳过"的指纹去重**。
        //   原因：这里返回的是 AIContext.Instructions —— 它只作用于**本次请求**，
        //   不会进入对话历史（AgentFactory 里也写着"Instructions 每轮随请求发送、
        //   不落历史"）。所以"跳过注入"不等于"省下重复内容"，而是**模型从第 2 轮
        //   起根本看不到技能清单与安装入口**：切了个模式、或说了"帮我装个技能"，
        //   模型却像失忆。省的那点 token 换来的是行为退化，不划算。
        //   技能清单本身很小（每项一行），每轮带上更稳。
        // ★ 2026-12-11：把名单交给调用前校验（SkillCallGuard），
        //   模型编名字时在执行前就拦掉，不必弹审批再失败。
        Agent.Middlewares.SkillCallGuard.Publish(skills.Select(s => s.Name));

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[技能库] " + string.Join("  →  ", roots) + "（前者为用户覆盖层，同名时生效；内置那棵只读引用，不复制进工作区）");
        if (skills.Count > 0)
        {
            sb.AppendLine($"[可用技能] 共 {skills.Count} 个：");
            foreach (var s in skills)
            {
                var tag = s.Source switch
                {
                    SkillLibrary.Origin.Builtin => "内置",
                    SkillLibrary.Origin.User => "个人",
                    _ => "本地",
                };
                var extra = s.ShadowsBuiltin ? "，压住同名内置版本" : "";
                sb.AppendLine($"  - {s.Name}{(string.IsNullOrEmpty(s.Version) ? "" : $" v{s.Version}")}（{tag}{extra}）：{s.Description}" +
                              (s.HasScripts ? "（含 scripts/ 可执行脚本）" : ""));
            }
        }
        else
        {
            sb.AppendLine(_mode == ChatMode.Control
                ? "[可用技能] 暂无（自控模式只显示电气/自控类技能）。"
                : "[可用技能] 暂无。");
        }
        sb.AppendLine("[技能管理] 用户要求安装/卸载技能时：InstallSkill(从目录装载，需审批)、CreateSkill(按用户给的 SKILL.md 内容创建)、UninstallSkill(删除本地副本，需审批)。" +
                      "内置技能不复制进工作区，直接只读引用；卸载同名本地副本即回落到内置版本。" +
                      "本地副本只要与内置内容不同就一直按本地生效（分不清是用户改过还是停留在旧版，系统不自动覆盖），" +
                      "用户说\"技能怎么没升级到新版\"就按这条解释并给 UninstallSkill 这个动作。" +
                      "安装后自动重建 Agent 生效。");

        // ★ 2026-12-11：**禁止用占位符调 run_skill_script**。
        //   实测：模型想"跑个脚本写文件"却不知道技能名，直接编了个 dummy/none，
        //   报错只说 Skill not found、不给可选值，于是它原样又试了 3 次 ——
        //   每次都要用户点一次审批，纯浪费。这里把"先看清单、不许猜"写成硬规则。
        sb.AppendLine("[技能调用规则] run_skill_script 的 skillName 必须来自上面 [可用技能] 里的名字，scriptName 必须是该技能 scripts/ 下的文件名。"
                      + "不确定就先 load_skill 看清单；"
                      + "**严禁使用 dummy / xxx / example / placeholder 这类占位符**（调用必失败，还会让用户白点审批）。"
                      + "同一个技能名失败一次后就不要再试同名调用，换技能或如实说明做不到。");

        return ValueTask.FromResult(new AIContext { Instructions = sb.ToString() });
    }

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct)
        => ValueTask.CompletedTask;
}
