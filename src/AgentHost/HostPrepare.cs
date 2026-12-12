using Agent.Web;
using Core.Enums;
using Tools.Services;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace AgentHost;

/// <summary>
/// 一次「准备好但还没开门」的宿主（2026-12-05）。
///
/// <para>拆出来的原因：<c>--cli</c> 批处理模式需要和常驻宿主用**同一段初始化**
/// （数据根解析、旧数据迁移、资产校验、配置播种、容器构建、模型激活、MCP/RAG 初始化），
/// 只是最后一步不同——一个起 HTTP，一个跑一轮对话就退出。抄一份必然漂移，
/// 而漂移的症状是"CLI 用的工作区/模型和宿主不一样"，极难排查。</para>
///
/// <para>释放顺序固定：先容器、再同步上下文（与原来的 using 嵌套顺序一致）。</para>
/// </summary>
internal sealed class PreparedHost : IAsyncDisposable
{
    public HostComposition? Composition { get; init; }
    public HostSynchronizationContext? UiContext { get; init; }

    /// <summary>非 null 表示初始化阶段已决定退出码，调用方直接返回它。</summary>
    public int? ExitCode { get; init; }

    /// <summary>
    /// 解析出来的会话产品/版本（2026-12-05）。CliRunner 要用它在整轮对话期间立作用域，
    /// 否则工具侧 ScopedProduct.Current 为空，仍会回落到进程级默认而出错。
    /// </summary>
    public (string Workspace, string Product, string Version)? ActiveContext { get; init; }

    public async ValueTask DisposeAsync()
    {
        if (Composition is not null) await Composition.DisposeAsync();
        UiContext?.Dispose();
    }
}

/// <summary>PrepareAsync 的返回值：ExitCode 非空表示没能准备好，Host 为 null。</summary>
internal sealed record PrepareResult(PreparedHost? Host, int? ExitCode);

internal static class HostPreparation
{
    /// <summary>
    /// 把宿主初始化到「Agent 可用」为止：数据根 → 迁移 → 资产校验 → 容器 → 模型激活 → InitializeAsync。
    ///
    /// <para>任何一步失败都只记日志并返回退出码，不抛异常——调用方是入口（控制台/服务/CLI），
    /// 抛出去只会在不同宿主里得到不一致的输出。</para>
    /// </summary>
    public static async Task<PrepareResult> PrepareAsync(HostOptions options, CancellationToken shutdown)
    {
        Action<string> log = HostLog.Write;

        try
        {
            StorageService.DataRootOverride = options.DataRoot;
            log($"数据根: {options.ResolvedDataRoot}");

            // 服务身份（LocalSystem）下 %USERPROFILE% 是 systemprofile，数据会落到一个
            // 谁都找不到的地方。这里只提醒不拦：现场确实有"服务独占一套数据"的需求。
            if (options.RunAsService && string.IsNullOrWhiteSpace(options.DataRoot))
            {
                log("⚠ 服务模式未指定 --data-root：数据将落在当前服务账户的用户目录下。"
                + "建议在安装时显式传 --data-root D:\\TSData，否则桌面端与 Web 端会看到两套配置。");
            }

            // 目录要在**建容器之前**就有：StorageService 构造时就会读 config.json，
            // 而 SQLite / 日志写入都不会替你建父目录。
            try { Directory.CreateDirectory(options.ResolvedDataRoot); }
            catch (Exception ex) { log($"⚠ 无法创建数据根目录：{ex.Message}"); }

            // 旧位置（<exe>\TestStudio）的用户数据一次性搬过来。与桌面端同一套规则：
            // 只复制、不删旧、目标已有数据即跳过；失败不影响启动。
            var migration = Core.Services.DataRootMigration.TryMigrate();
            if (migration.Migrated || migration.Failures.Count > 0)
                log("数据根迁移：" + migration.Summary);

            // ★ 2026-12-08（G9 强化）：启动时清理文件历史，防止长跑的无人值守宿主
            //   把数据根慢慢撑大。Prune 绝不抛；只在真的删了东西时记一行。
            try
            {
                var removed = Core.Helpers.FileHistory.Prune();
                if (removed > 0) log($"文件历史清理：删除 {removed} 个过期版本。");
            }
            catch { /* 清理失败不影响启动 */ }

            // 成本诊断：把每轮实际发送内容 dump 出来（默认关闭，里面有工作区内容与用户问题）
            if (options.DumpPrompt)
            {
                Agent.Providers.PromptDumpProvider.Directory = Path.Combine(options.ResolvedDataRoot, "logs", "prompt-dump");
                log($"prompt dump: {Agent.Providers.PromptDumpProvider.Directory}");
            }


            Banner(options);

            // ★ 2026-11-22（协同执行）：本宿主没有执行器 —— 执行链在桌面产品的 TestRunViewModel 里。
            //   跑用例时转给开着的那台产品（命名管道）；没开就明确回"桌面没开"，而不是静默超时。
            Core.Interfaces.RemoteExec.Current = new Agent.Web.PipeExecBackend(log);
            log("协同执行: 已启用（跑用例需要桌面 TestStudio 产品开着）");

            // 资产先行：缺 AGENTS.md/Skills 时先喊出来，别等用户发现"agent 不听话"
            RuntimeAssets.Verify(log);

            // 配置播种：独立进程的 AppDataRoot 是它自己的 exe 目录，
            // 想让宿主用产品那份模型/工具配置，就把 config.json 拷过来（只补缺，不覆盖）。
            SeedConfig(options, log);

            // ★ 必须在建容器之前装上下文：Prism 的 EventAggregator 在**构造时**抓当前
            //   SynchronizationContext 当 UI 线程，之后 ThreadOption.UIThread 的订阅都会检查它。
            var hostUi = new HostSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(hostUi);

            var composition = HostComposition.Build(log);

                var storage = composition.Services.GetRequiredService<IStorageService>();
                var factory = composition.Services.GetRequiredService<IAgentFactory>();
                var hosted = composition.Services.GetRequiredService<IHostedAgentService>();

                // ★★★ 2026-11-22：根目录必须自己建。
                //   产品里是 App.xaml.cs 调 EnsureAppRootDirectories()，宿主**从来没调过** ——
                //   实测没炸只是因为数据根恰好已存在。全新机器 + 新 --data-root 时，
                //   配置/工作区/日志目录全缺，SQLite 报 "unable to open database file"（看不出是目录没建）。
                storage.EnsureAppRootDirectories();

                // 会话实例上限：超了按 LRU 淘汰空闲实例（正在跑一轮的跳过）。
                // 不设上限时的老行为是"只增不减" —— 30 人每天开几个新会话就会 OOM。
                if (hosted is Agent.Services.HostedAgentService concreteHosted)
                concreteHosted.MaxSessions = options.MaxSessions;

                log($"配置目录: {storage.AppDataRoot}");
                log($"工作区: {storage.ConfigModel.CurrentWorkspaceName ?? "(未设置)"}  |  模型: {storage.ConfigModel.LastModelName ?? "(未选择)"}");

                if (storage.ConfigModel.AiModels.Count == 0)
                {
                log("✘ 没有配置任何 AI 模型：请把产品的 config.json 拷进来，或用 --config 指定");
                log($"   可用模型键: （空）");
                return new PrepareResult(new PreparedHost { Composition = composition, UiContext = hostUi, ExitCode = 2 }, 2);
                }

                log("可用模型: " + string.Join("、", storage.ConfigModel.AiModels.Keys));

                if (!string.IsNullOrWhiteSpace(options.Workspace))
                {
                storage.ConfigModel.CurrentWorkspaceName = options.Workspace;
                log($"已切到工作区: {options.Workspace}");
                }

                // ★ 2026-12-05：把"当前产品/版本"装配进 StudioContext。
                //   没有 UI 的 CLI 不会自己点产品，缺了这步 PromptContextProvider 会把
                //   产品名拼成 Unknown、版本拼成 v1，提示词里的项目根指向不存在的目录；
                //   工具侧 OpenResource 也会因为 path3 为 null 直接抛异常。
                var activeContext = ActivateProduct(storage, options, log);

                if (!string.IsNullOrWhiteSpace(options.Model))
                {
                if (storage.ConfigModel.AiModels.ContainsKey(options.Model))
                {
                    AiModelResolver.Activate(storage.ConfigModel.AiModels, options.Model, AiTaskType.Chat);
                    log($"已激活模型: {options.Model}");
                }
                else
                {
                    log($"✘ 找不到模型 [{options.Model}]，继续用配置里的默认模型");
                }
                }

                // ── 初始化 AgentFactory（MCP / RAG / 技能都在这里加载）─────────
                log("正在初始化 Agent（MCP/RAG/技能加载可能需要一会儿）...");
                var init = factory.InitializeAsync();

                // ★★★ 2026-11-29(P2-21)：旧实现用 `Task.WhenAny(init, Task.Delay(超时, shutdown))`
                //   分不清"超时"和"被停机取消"——用户在初始化期间按 Ctrl+C / SCM 停服务，
                //   日志却写"初始化 N 分钟未完成"，而且随后还会继续起 HTTP 入口；
                //   超时之后 init 继续跑，它的异常**没人观察**（UnobservedTaskException）。
                //   现在：独立 CTS（超时 + 停机联动）、结果三分支、失败/超时后持续观察 init。
                using var initCts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                initCts.CancelAfter(TimeSpan.FromMinutes(options.InitTimeoutMinutes));

                // 超时/停机后 init 仍在跑：异常必须有人观察，否则线程池静默吞掉
                _ = init.ContinueWith(t =>
                {
                var ex = t.Exception?.GetBaseException();
                log($"⚠ 后台初始化最终失败：{ex?.Message ?? "未知错误"}");
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

                try
                {
                await init.WaitAsync(initCts.Token);
                log($"Agent 初始化{(factory.IsInitialized ? "完成" : "未就绪（配置不完整？）")}");
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                log("收到停止请求：已放弃启动（初始化被中断）");
                return new PrepareResult(null, 0);
                }
                catch (OperationCanceledException)
                {
                log($"⚠ 初始化 {options.InitTimeoutMinutes} 分钟未完成，先起服务（/v1/chat 会返回 503 直到就绪）");
                }
                catch (Exception ex)
                {
                // 初始化失败不该让整个宿主起不来：配置缺项/网络不通时仍应能起服务并回 503
                log($"✘ 初始化失败：{ex.Message}（服务照常启动，/v1/chat 会返回 503 直到就绪）");
                }
            return new PrepareResult(new PreparedHost
            {
                Composition = composition,
                UiContext = hostUi,
                ActiveContext = activeContext
            }, null);
        }
        catch (Exception ex)
        {
            log("✘ 启动失败：" + ex);
            return new PrepareResult(null, 1);
        }
    }

    /// <summary>
    /// 按 --product/--version 或配置里的当前工作区选中产品，并写进 StudioContext。
    ///
    /// <para>为什么要在 CLI 里显式做：桌面端由用户点选产品，App.xaml.cs 调 SetActiveProduct；
    /// CLI 没有人点，StudioContext.CurrentProductModel 一直是 null。于是
    /// PromptContextProvider 把 {productName}/{versionNumber} 拼成 Unknown/v1，
    /// 提示词里给 agent 的项目根就成了磁盘上不存在的路径——agent 只能自己瞎找。</para>
    ///
    /// <para>选不中（工作区/产品/版本缺任一）时返回 null 并只记日志，不拦启动：
    /// 让宿主照常就绪，agent 至少能回答"当前没选产品"，比起不来强。</para>
    /// </summary>
    internal static (string Workspace, string Product, string Version)? ActivateProduct(
        IStorageService storage, HostOptions options, Action<string> log)
    {
        var workspace = storage.CurrentWorkspace;
        if (workspace is null)
        {
            log("⚠ 没有可用工作区，产品上下文未设置（提示词里的产品名会是 Unknown）");
            return null;
        }

        // 显式参数优先；否则用配置里"桌面端最后打开的那个"，最贴近用户此刻看到的状态。
        var productName = options.Product ?? workspace.LastProductName;
        if (string.IsNullOrWhiteSpace(productName) ||
            !workspace.ProductModels.TryGetValue(productName, out var product))
        {
            log($"⚠ 工作区 [{workspace.Name}] 里找不到产品 [{productName ?? "(未设置)"}]，产品上下文未设置");
            return null;
        }

        var versionNumber = options.Version ?? product.LastActiveVersion;
        var version = product.ProductVersions.FirstOrDefault(v =>
            v.VersionNumber.Equals(versionNumber, StringComparison.OrdinalIgnoreCase));
        if (version is null && !string.IsNullOrWhiteSpace(versionNumber))
        {
            log($"⚠ 产品 [{productName}] 里找不到版本 [{versionNumber}]，产品上下文未设置");
            return null;
        }

        // 写进全局 StudioContext：AppContextProvider / PromptContextProvider 的默认来源。
        // ActiveVersionModel 必须显式设——提示词取的是 prod.ActiveVersionModel.VersionNumber。
        if (version is not null) product.ActiveVersionModel = version;
        StudioContext.Instance.SetActiveProduct(product, version);
        log($"产品上下文: {workspace.Name} / {productName} {version?.VersionNumber ?? "(未选版本)"}");

        return (workspace.Name, productName, version?.VersionNumber ?? string.Empty);
    }

    internal static void Banner(HostOptions options)
    {
        HostLog.Write("==================================================");
        HostLog.Write($" TestStudio Agent Host{(options.RunAsService ? "（服务模式）" : "")}");
        HostLog.Write($" 地址: {options.Urls}");
        if (!string.IsNullOrWhiteSpace(options.GrpcUrl))
            HostLog.Write($" A2A gRPC: {options.GrpcUrl}（明文 HTTP/2，独立端口）");
        HostLog.Write($" 鉴权: {(options.Token is null ? "未启用" : "已启用")}");
        HostLog.Write("==================================================");
    }

    /// <summary>
    /// 把 <c>--config</c> 指向的配置补进宿主自己的 TestStudio 目录。
    /// <para>只补缺、不覆盖：宿主的会话/工具选择改动不该被下一次启动冲掉。</para>
    /// </summary>
    internal static void SeedConfig(HostOptions options, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(options.ConfigPath)) return;

        if (!File.Exists(options.ConfigPath))
        {
            log($"⚠ --config 指定的文件不存在: {options.ConfigPath}");
            return;
        }

        var target = Path.Combine(options.ResolvedDataRoot, "config.json");
        if (File.Exists(target))
        {
            log($"已有配置，跳过播种: {target}");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(options.ConfigPath, target);
        log($"已从 {options.ConfigPath} 播种配置 → {target}");
    }
}
