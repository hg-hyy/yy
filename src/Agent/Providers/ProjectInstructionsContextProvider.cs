using Core.Helpers;
using Agent.Services;
using Core.Interfaces;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 把工作区里的 <c>AGENTS.md</c> 注入到模型上下文（2026-11-15）。
///
/// <para><b>为什么单独做一个 Provider，而不是塞进 <see cref="PromptContextProvider"/></b>：
/// 框架按<b>注册顺序</b>拼接 Instructions，而前缀缓存是逐字匹配的。
/// AGENTS.md 属于"一改就整段失效"的内容，放在链尾最安全——它变了只作废它自己之后的部分，
/// 不会把前面的 SOP 一起拖下水。</para>
///
/// <para><b>范围</b>：<c>&lt;bin&gt;/TestStudio/AGENTS.md</c>（全局）→
/// <c>&lt;工作区&gt;/AGENTS.md</c>（项目）→ 工作区一级子目录（如 <c>AE数据存储扩展项目/</c>）。
/// 不再往深处走：三级以下的东西是"具体文档"，让模型按需 <c>ReadFile</c> 更划算。</para>
///
/// <para><b>为什么每轮现算</b>：文件只有几 KB，读一次的成本远低于维护"版本缓存 + 增量对账"；
/// 用户改完 AGENTS.md 下一轮就生效，不需要 dsh 那套 watcher。</para>
/// </summary>
public sealed class ProjectInstructionsContextProvider : OnDemandContextProvider
{
    private readonly IStorageService _storage;
    private readonly string? _appRoot;
    private readonly string? _optionsPath;

    private ProjectInstructionOptions _options = ProjectInstructionOptions.Default;
    private DateTime _optionsStamp = DateTime.MinValue;
    private bool _optionsProbed;

    public ProjectInstructionsContextProvider(
        IStorageService storage,
        string? appRoot = null,
        string? optionsPath = null)
    {
        _storage = storage;
        _appRoot = appRoot;
        _optionsPath = optionsPath;
    }

    protected override string[][] TriggerGroups => [];
    protected override bool AlwaysInject => true;

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        try
        {
            var options = CurrentOptions();
            if (!options.Enabled) return new ValueTask<AIContext>(new AIContext());

            var appRoot = _appRoot ?? DefaultAppRoot();
            var files = ProjectInstructions.Discover(
                appRoot, _storage?.WorkspaceRoot, options.Depth, options.MaxFileChars);

            var text = ProjectInstructions.Render(files, options.MaxChars);

            // ⚠️ 必须返回非 null 的 AIContext（框架直接解引用 Instructions）
            return new ValueTask<AIContext>(string.IsNullOrWhiteSpace(text)
                ? new AIContext()
                : new AIContext { Instructions = text });
        }
        catch
        {
            // 读不到指令不该影响发消息——这一层永远是"锦上添花"
            return new ValueTask<AIContext>(new AIContext());
        }
    }

    /// <summary>产品运行目录（与 <c>SessionStore.AppDataRoot</c> 同源）。</summary>
    internal static string DefaultAppRoot()
        => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio");

    /// <summary>
    /// 配置按文件修改时间缓存：每轮一次 <c>GetLastWriteTimeUtc</c>（很便宜），
    /// 改了 <c>logs/agents-md.txt</c> 下一轮即生效，不用重启。
    /// </summary>
    private ProjectInstructionOptions CurrentOptions()
    {
        var path = _optionsPath
                   ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, ProjectInstructions.OptionsFileName);

        try
        {
            var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            if (!_optionsProbed || stamp != _optionsStamp)
            {
                _options = ProjectInstructions.LoadOptions(path);
                _optionsStamp = stamp;
                _optionsProbed = true;
            }
        }
        catch { /* 读失败沿用上次的配置 */ }

        return _options;
    }
}
