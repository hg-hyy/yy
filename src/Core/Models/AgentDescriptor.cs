using Core.Enums;

namespace Core.Models;

/// <summary>子 Agent 能拿到哪种 shell。默认 <see cref="None"/>——不给 shell 才是常态。</summary>
public enum AgentShellMode
{
    /// <summary>没有 run_shell。一次性命令走 RunScript（若它在 tools 里显式声明了）。</summary>
    None,
    /// <summary>共享<b>父 Agent 已有</b>的持久 shell 实例。铁律：子 Agent 一律不得自己 new。</summary>
    Persistent,
    /// <summary>每次命令起一个进程（无状态残留）。v1 未实现，枚举先占位以免语义漂移。</summary>
    Ephemeral,
}

/// <summary>子 Agent 定义的来源根。</summary>
public enum AgentOrigin
{
    /// <summary>工作区 overlay（<c>Templates/AgentTemplates</c>）：用户自建或本地改过，同名时压住发行库。</summary>
    Overlay,
    /// <summary>发行库（<c>{BaseDirectory}/TestStudio/DefaultAgents</c>）：只读引用。</summary>
    Release,
}

/// <summary>
/// 一个子 Agent 的完整定义 = <c>&lt;key&gt;.md</c> 的 YAML frontmatter + 正文（正文即 system instructions）。
///
/// <para><b>tools 必须显式声明</b>：缺失或为空 → <c>AgentRegistry</c> 拒绝加载并点名文件与字段，
/// <b>绝不回退「最小可用集」</b>。静默给一套工具等于静默授权，出事后查不到是谁给的权限。
/// 解析失败的后果不落在本对象上（它压根不会存在），而是由注册表收集成 <c>LoadIssues</c> 供 UI/日志展示。</para>
/// </summary>
public sealed class AgentDescriptor
{
    /// <summary>委派用的稳定键（= 文件名去扩展名，kebab-case）。<c>RunSubAgent</c> 认它。</summary>
    public string Key { get; init; } = "";

    /// <summary>人类可读名（frontmatter <c>name</c>，缺省同 <see cref="Key"/>）。</summary>
    public string Name { get; init; } = "";

    /// <summary><b>委派触发依据</b>：主 Agent 的目录里就靠这一句决定该不该派活。含糊 = 派不准。</summary>
    public string Description { get; init; } = "";

    /// <summary>别名：<c>RunSubAgent</c> 可以用别名命中（如中文习惯叫法）。</summary>
    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 工具白名单（<b>必填</b>）。名字 = <c>AIFunction.Name</c>，与主 Agent 的 <c>_alltools</c> 同一命名空间；
    /// 黑板工具是 <c>ReadWorkspace</c> / <c>PostWorkspace</c>（见 <c>SharedWorkspaceTools.AsFunctions</c>）。
    /// </summary>
    public IReadOnlyList<string> Tools { get; init; } = Array.Empty<string>();

    /// <summary><c>inherit</c> = 跟主 Agent 用同一个模型；其它值按模型名解析。</summary>
    public string Model { get; init; } = "inherit";

    /// <summary>
    /// 用哪个 <see cref="AiTaskType"/> 槽解析模型（端点和 Key 跟着槽走）。
    /// <para><c>null</c>（定义里写 <c>inherit</c> 或留空）= 跟主 Agent，实际落到 <c>Chat</c> ——
    /// 委派只由 ChatAgent 发起。写 <c>generate</c> 就能让生成型 Worker 用到生成槽的模型/端点。</para>
    /// <para>★ 2026-11-19：此前 <c>CreateSubAgent</c> 写死 <c>AiTaskType.Chat</c>，
    /// 定义里的 <c>model:</c> 只能改**模型名**，端点和 Key 仍跟 Chat ⇒
    /// <c>artifact-builder</c> 一类生成长文的 Worker 用不到 Generate 槽。</para>
    /// </summary>
    public AiTaskType? TaskType { get; init; }

    /// <summary>子 Agent 单轮任务最多走几步（防止它自己绕圈把 token 烧光）。</summary>
    public int MaxTurns { get; init; } = 12;

    /// <summary>整个委派的最长耗时；超时后返回「未完成 + 已写黑板」而不是无限等。</summary>
    public int TimeoutMins { get; init; } = 10;

    /// <summary>shell 归属（默认不给，见 <see cref="AgentShellMode"/>）。</summary>
    public AgentShellMode Shell { get; init; } = AgentShellMode.None;

    /// <summary>该 Agent 可用的技能名（空 = 不额外放行技能）。</summary>
    public IReadOnlyList<string> Skills { get; init; } = Array.Empty<string>();

    /// <summary>frontmatter 之后的正文 = 子 Agent 的 system instructions。</summary>
    public string Instructions { get; init; } = "";

    /// <summary>定义文件绝对路径（排错用：日志/UI 直接点名是哪个文件）。</summary>
    public string SourcePath { get; init; } = "";

    /// <summary>定义文件所在目录。</summary>
    public string SourceDir { get; init; } = "";

    public AgentOrigin Origin { get; init; } = AgentOrigin.Overlay;

    /// <summary>overlay 副本压住了发行库同名定义（卸载本地副本即可回落内置）。</summary>
    public bool ShadowsRelease { get; init; }

    /// <summary>是否落在发行库里（只读，任何写操作要拒绝）。</summary>
    public bool IsInReleaseRoot => Origin == AgentOrigin.Release;
}
