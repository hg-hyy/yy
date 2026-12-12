// ─────────────────────────────────────────────────────────────────────────────
// verify-tool-gap —— "切测试模式没生成工具 / 打开用例 NRE / 缺工具必须问用户"
//
// 2026-11-15 同一次报障的三段链路:
//   ① Toolconfig.json 里 test 槽位是老清单(19 个基础工具),ResolveSavedTools 返回
//      hasSaved=true ⇒ LoadModeTools 直接沿用,ChatModeCatalog.DefaultTools(Test)
//      里的生成链工具(GenerateTestCases 等)永远勾不上 ⇒ Agent 手写了一个
//      非产品格式的 TestCases/*.json.
//   ② 选中该文件时 DataObject 为 null ⇒ 回退 ImportTestCaseExcel(.json) ⇒ 内部
//      catch 返回 null ⇒ imported.FilePath NRE(ExplorerPanelViewModel.cs:2489).
//   ③ 缺工具时 Agent 自己降级手写,没有先问用户.
//
// ★ 判前一律 CodeOnly():源码注释里出现的旧形状会误判命中.
// ─────────────────────────────────────────────────────────────────────────────

using Core.Helpers;
using System.Text;

namespace VerifyToolGap;

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（TestStudio.slnx）");
    }

    private static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));
    private static bool Exists(string rel) => File.Exists(Path.Combine(Root(), rel));

    private static string CodeOnly(string text)
    {
        // ★ 2026-12-12：**单遍扫描**，`//` 优先于 `/* */`。
        //   旧实现每行先剥块注释，于是 `// 见 TestCases/*.json` 里的 `/*` 被当成块注释开始，
        //   这一行被截断、后面整段代码被吞掉 —— 目标字符串明明在，门禁却报 FAIL（假红）。
        //   同一个错误模板曾被 10 套门禁复制，所以这里一次改齐。
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;   // 行注释：吃到行尾
                    sb.Append('\n');
                    continue;
                }
                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i++;                                                // 跳过收尾的 '/'
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static string Slice(string src, string from, string to)
    {
        int a = src.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = src.IndexOf(to, a + from.Length, StringComparison.Ordinal);
        return b < 0 ? src[a..] : src[a..b];
    }

    private static int Count(string src, string needle)
    {
        int n = 0, at = 0;
        while ((at = src.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    private static void Main()
    {
        Console.WriteLine("===== verify-tool-gap：工具缺口 / 用例打开 / 缺工具询问 =====");

        const string catalogRel = "src/ChatModule/ViewModels/ChatModeCatalog.cs";
        const string vmRel = "src/ChatModule/ViewModels/ChatPanelViewModel.cs";
        const string explorerRel = "src/EditorModule/ViewModels/ExplorerPanelViewModel.cs";

        var catalog = CodeOnly(Read(catalogRel));
        var vm = CodeOnly(Read(vmRel));
        var explorer = CodeOnly(Read(explorerRel));
        var config = CodeOnly(Read("src/Core/Models/ConfigModel.cs"));

        // ── ① 老配置槽位不能永久盖住模式默认工具集 ──────────────────────────
        Check("T1  ToolModel 有按模式记录默认集版本的字段",
            config.Contains("ModeDefaultToolVersions"),
            "没有版本位就无法区分「老配置缺工具」与「用户主动取消」");
        Check("T2  ChatModeCatalog 有默认集版本号与纯函数 MergeDefaults",
            catalog.Contains("DefaultToolsVersion") && catalog.Contains("MergeDefaults"),
            "版本号是迁移一次性生效的判据；MergeDefaults 要可单测");
        Check("T3  MergeDefaults 大小写不敏感且不重复添加",
            catalog.Contains("StringComparer.OrdinalIgnoreCase") && catalog.Contains("HashSet<string>"),
            "工具名大小写漂移会重复补入 / 漏补");

        var init = Slice(vm, "private async Task InitializeTools()", "private void SaveToolConfiguration()");
        var load = Slice(vm, "private void LoadModeTools(ChatMode mode)", "private void SwitchChatMode(ChatMode next)");
        Check("T4  启动期 InitializeTools 走一次性默认集迁移",
            init.Contains("ApplyModeDefaultsOnce("),
            "冷启动直接以测试模式进入时仍会用老清单");
        Check("T5  切模式 LoadModeTools 也走同一迁移（两处口径不能漂移）",
            load.Contains("ApplyModeDefaultsOnce("),
            "只在启动修、切模式不修 = 用户这次的复现路径依然坏");
        Check("T6  迁移方法确实落盘版本与合并结果",
            vm.Contains("SaveModeTools(mode, saved)") && vm.Contains("SaveToolConfig()")
            && vm.Contains("ChatModeCatalog.DefaultToolsVersion"),
            "不落盘则每次启动都补，且不尊重用户后续取消");

        // ── ② 导入器返回 null / 非 Excel 文件不得再触发 NRE ──────────────────
        var onSelect = Slice(explorer, "OnItemSelected(ExplorerItemModel item)", "private void OnItem");
        if (onSelect.Length == 0) onSelect = explorer; // 锚点缺失时退化为全文,判据仍要能红
        Check("T7  三处 Excel/模板导入调用点全部判空",
            Count(explorer, "imported is null") >= 3,
            $"当前判空 {Count(explorer, "imported is null")} 处（case 4 / 5 / 16 各一处）");
        Check("T8  非 .xlsx/.xls 文件不再喂给 Excel 导入器",
            explorer.Contains("IsSpreadsheet(") && Count(explorer, "IsSpreadsheet(") >= 3,
            ".json 不是产品 TestCase 格式时，应明确报错而不是当 Excel 读");
        Check("T9  格式不支持时给用户可见提示（不是只写日志）",
            explorer.Contains("ReportUnsupportedCaseFile(") && explorer.Contains("_ea.Notify("),
            "静默失败用户会以为产品卡死");

        // ── ③ 缺工具必须先问用户 ────────────────────────────────────────────
        const string policyRel = "src/Agent/Services/ToolGapPolicy.cs";
        bool policyExists = Exists(policyRel);
        var policy = policyExists ? Read(policyRel) : "";
        Check("T10 共用缺工具纪律文件存在且写进身份提示",
            policyExists && CodeOnly(Read("src/Agent/Services/AgentFactory.cs")).Contains("ToolGapPolicy.Text"),
            "放身份提示（代码真源）才不会被工作区旧 prompt_*.txt 副本覆盖");
        Check("T11 纪律明确要求 AskUser 询问用户",
            policy.Contains("AskUser") && policy.Contains("询问用户"),
            "缺工具必须先问，不能自己顶替");
        Check("T12 纪律明确禁止手写产物冒充工具输出",
            policy.Contains("禁止") && (policy.Contains("手写") || policy.Contains("冒充")),
            "不禁止手写，模型仍会造出打不开的伪用例");
        Check("T13 纪律允许先 RequestTools 请求加载，但请求不到仍要问",
            policy.Contains("RequestTools") && policy.Contains("降级"),
            "能自助加载就加载，加载不到不许静默降级");
        var routing = CodeOnly(Read("src/Agent/Tools/ToolRoutingCatalog.cs"));
        Check("T14 AskUser / RequestTools 常驻（否则「先问用户」执行不了）",
            routing.Contains("\"AskUser\"") && routing.Contains("\"RequestTools\""),
            "常驻核心缺一个，纪律就是空话");

        foreach (var sop in new[] { "role", "chat", "control" })
        {
            var text = Read($"src/Agent/Resources/Prompts/{sop}.md");
            Check($"T15 {sop}.md 全局约束指向缺工具询问", text.Contains("AskUser"),
                "内置 SOP 副本也要写明，新工作区首次落盘即带该纪律");
        }

        var all = Read("src/ChatModule/tools/verify-all.sh");
        var core = Slice(all, "CORE=(", ")");
        Check("T16 本套件在 verify-all.sh 的 CORE 默认门禁里", core.Contains("verify-tool-gap"),
            "没进总入口，改完没人看得住");

        // ── ★★★ 2026-11-17:RequestTools 的三态回答 / 未启用可见 / 默认集指纹 ──────
        //
        // 事故复盘:用户要"生成测试方案",模型先 RequestTools("资源选择") 与 ("子Agent"),
        // 两次都拿回"没有匹配到类别"X".可用类别:… X …"——同一条消息既说没有,又把 X
        // 列进可用清单.模型据此断定"没有这个功能",最终回复用户"没有测试方案生成工具".
        // 真实原因:GenerateTestPlan 在默认集里,但保存的工具清单缺它(v1 之后默认集变过而
        // 版本号没 +1),于是它根本没被构造 ⇒ 池里没有 ⇒ RequestTools 取不到.
        // ★ 2026-12-12：RequestTools 的"三类事实"文案已抽到 RequestToolsReply.cs，
        //   断言还盯着 AgentFactoryTools.cs —— 行为对了、检查看错了文件（假红）。
        //   两处一起读：措辞在哪都算，别让重构把门禁变成考古题。
        var factoryTools = CodeOnly(Read("src/Agent/Tools/AgentFactoryTools.cs")
            + Read("src/Agent/Tools/RequestToolsReply.cs"));
        Check("T17 RequestTools 把「类别不存在」与「工具未启用」分开回答",
            factoryTools.Contains("这个类别") && factoryTools.Contains("本次没有启用")
            && !factoryTools.Contains("没有匹配到类别"),
            "一句「没有匹配到类别」会把「面板没勾选」伪装成「能力不存在」，模型只能如实告诉用户没有");
        Check("T18 「工具未启用」的回答指名要用户去勾选，并明说不是不存在",
            factoryTools.Contains("不是不存在") && factoryTools.Contains("工具") && factoryTools.Contains("面板"),
            "模型需要一条可执行的出路（让用户勾选），而不是自己找替代或手写脚本");
        Check("T19 「已全部挂载」不再被当成失败（会诱导模型反复请求）",
            factoryTools.Contains("已经在挂载中"),
            "已挂载 ⇒ 直接调用；返回失败会让模型持续重试到预算烧完");

        var builtin = CodeOnly(Read("src/Agent/Tools/BuiltinTools.cs"));
        Check("T20 能力清单把「存在但未启用」也列出来",
            builtin.Contains("存在但未启用"),
            "只列已启用 ⇒ 模型无法区分「没有」和「没开」，这条事故就是没法自救");

        var catalogV2 = CodeOnly(Read("src/ChatModule/ViewModels/ChatModeCatalog.cs"));
        Check("T21 默认集有内容指纹（版本号靠人手 +1，实测漏过）",
            catalogV2.Contains("DefaultToolsSignature") && catalogV2.Contains("DefaultToolsVersion"),
            "少了指纹，下次再往默认集加工具又会永久缺能力，且没有任何提示");
        Check("T22 指纹用稳定哈希（不能用 string.GetHashCode）",
            !catalogV2.Contains("GetHashCode()") && catalogV2.Contains("1099511628211"),
            "GetHashCode 每进程不同 ⇒ 存盘必失效，每次启动都重补一遍");
        Check("T23 启动迁移用指纹兜住「版本没 +1」",
            vm.Contains("DefaultToolsSignature") && vm.Contains("ModeDefaultToolSignatures"),
            "只有版本判断时，这起事故无法自愈");

        // ── ⑧ Temp(临时文件)必须内置到资源树(2026-11-17)──────────
        var versionCats = Slice(explorer, "var versionCats = new[]", "BuildCategoriesParallel(productModel, versionCats)");
        Check("T24 Temp 分类列进了资源树",
            versionCats.Contains("FolderCategory.Temp"),
            "分类枚举里有 Temp、树里没有 ⇒ Agent 写到 Temp 再 OpenResource：工具回「成功」而界面毫无反应");

        Check("T25 .txt/.log 有打开分支，且无专属视图的分类有纯文本兜底",
            explorer.Contains("case \".txt\"") && explorer.Contains("case \".log\"")
            && explorer.Contains("该分类没有专属视图"),
            "没分支 ⇒ 落到「按分类找视图」→ Temp 没有视图 → 静默什么都不发生");

        Check("T24b 任务账进了资源树（只读列示，独立根节点）",
            explorer.Contains("BuildTasksRoot()")
            && explorer.Contains("TaskStateStore.ListRecent(")
            && explorer.Contains("ProjectTree.Add(tasksRoot)")
            // 任务不是版本资源：塞进 versionCats 会为每个版本建一个空 Tasks 目录
            && !versionCats.Contains("FolderCategory.Tasks"),
            "任务账只在文件里 ⇒ 用户问「那个任务跑完没」只能去问模型；" +
            "塞进 versionCats 更糟：每个版本建一个空目录，而任务文件根本不在那儿");

        Check("T24c Tasks 不是资源读写分类（模型不许往 <版本>/Tasks 写）",
            CodeOnly(Read("src/Agent/Tools/BuiltinTools.cs")).Contains("c != FolderCategory.Tasks"),
            "列进 AllCategoryNames ⇒ 模型把产物写进一个树里不列的目录，写了也看不见");

        // ── ⑨ 文本规范化 + 资源树定位(2026-11-17)────────────
        var builtinSrc = CodeOnly(Read("src/Agent/Tools/BuiltinTools.cs"));
        Check("T26 读写两侧都走 TextNormalizer（Word 导出的 CR/BEL 不能流进模型与文件）",
            builtinSrc.Contains("TextNormalizer.Normalize") && builtinSrc.Contains("TextNormalizer.NeedsNormalize")
            && builtinSrc.Contains("encoderShouldEmitUTF8Identifier: false"),
            "实测：另存为文本产物带 CR 换行 + BEL，用户看到「一整行 + 方块乱码」");

        Check("T27 AI 打开文件后要展开祖先并滚动到节点",
            explorer.Contains("ExpandAncestors(") && explorer.Contains("RevealTreeItemEvent")
            && Read("src/EditorModule/Views/ExplorerPanel.xaml.cs").Contains("BringIntoView"),
            "只设 IsSelected：分类默认折叠 ⇒ 节点在看不见的地方，用户以为「没定位」");

        // ── ⑨ 运行日志读取链（2026-11-17）────────────────────────────────────
        var routingAll = CodeOnly(Read("src/Agent/Tools/ToolRoutingCatalog.cs"));
        var panelVm = CodeOnly(Read("src/ChatModule/ViewModels/ChatPanelViewModel.cs"));
        var modeCatalogAll = CodeOnly(Read("src/ChatModule/ViewModels/ChatModeCatalog.cs"));

        Check("T28 read_file 能读运行日志：logs 别名 + .jsonl + tail",
            builtinSrc.Contains("IsLogsAlias(") && builtinSrc.Contains("TryResolveLogsFile(")
            && builtinSrc.Contains(".jsonl") && builtinSrc.Contains("tailLines"),
            "根级 TestStudio.log 与会话 sessions/*.jsonl 是最该能读的两个文件："
            + "此前一个回「无法解析目录分类」、一个被扩展名白名单挡掉");

        Check("T29 ListLogs 四处都登记了（默认集 / 路由 / 核心锁定 / 构造）",
            modeCatalogAll.Contains("\"ListLogs\"") && routingAll.Contains("\"ListLogs\"")
            && panelVm.Contains("nameof(BuiltinTools.ListLogs)")
            && factoryTools.Contains("BuiltinTools.ListLogs"),
            "漏任一处 ⇒ 面板里没有它 ⇒ 报了障模型也只能说「我看不到日志」");

        // ── ⑩ 远程主机（SSH）通道（2026-11-17）──────────────────────────────
        // ★ 2026-11-17 定版：规矩 = 结构化执行 + 终端镜像 + **工具内按风险审批**。
        Check("T30 远程主机三件套在默认集，执行/传输在工具内部按风险审批（外层不再包一层）",
            modeCatalogAll.Contains("\"RemoteHostExec\"") && modeCatalogAll.Contains("\"RemoteHostCopy\"")
            && factoryTools.Contains("AIFunctionFactory.Create(RemoteHostTools.RemoteHostExec)")
            && !factoryTools.Contains("ApprovalRequiredAIFunction(AIFunctionFactory.Create(RemoteHostTools.RemoteHostExec))"),
            "外层审批先于分类器触发 ⇒ 只读命令也弹窗，弹窗疲劳后用户闭眼点同意");

        Check("T31 远程执行复用同一套主机密钥校验（不许再写一份 CreateSshClient）",
            Read("src/Tools/Services/HostShellService.cs").Contains("HostDeployService.CreateSshClient")
            && Read("src/Tools/Services/HostDeployService.cs").Contains("internal static SshClient CreateSshClient"),
            "复制一份客户端工厂 = known_hosts 校验分叉成两套，其中一套迟早被绕过");

        Check("T32 主机运维 SOP 写明「一次性用 RemoteHostExec（镜像到终端），交互才用终端会话」",
            Read("src/Agent/Providers/WorkflowHintsProvider.cs").Contains("镜像到终端面板")
            && Read("src/Agent/Providers/WorkflowHintsProvider.cs").Contains("RemoteHostExec(host, command)"),
            "SOP 与规矩不一致 ⇒ 模型两种都试，行为无法预期");

        Check("T40 role.md 的运维规矩 = 结构化执行 + 终端镜像（不是「必须只用终端」）",
            Read("src/Agent/Resources/Prompts/role.md").Contains("镜像进内置终端面板")
            && Read("src/Agent/Resources/Prompts/role.md").Contains("RemoteHostExec")
            && Read("src/Agent/Resources/Prompts/role.md").Contains("ConnectHost"),
            "role.md 与 SOP 必须同口径；只改一处 = 模型按哪份走看运气");

        Check("T42 远程命令三档策略 + 按主机只读授权 + 禁止清单都在",
            Exists("src/Agent/Tools/RemoteCommandPolicy.cs") && Exists("src/Agent/Tools/RemoteHostGrantStore.cs")
            && Read("src/Agent/Tools/RemoteHostTools.cs").Contains("RemoteHostGrantStore.Grant")
            && Read("src/Agent/Tools/RemoteHostTools.cs").Contains("RemoteCommandClass.Prohibited"),
            "只有审批没有分类 ⇒ 要么每条都弹（疲劳），要么放行一切（危险）");

        Check("T41 远程执行会把命令与输出镜像进终端面板（可见性由代码保证，不靠模型自律）",
            Read("src/Agent/Tools/RemoteHostTools.cs").Contains("AppendTerminalTextEvent")
            && Read("src/Agent/Tools/RemoteHostTools.cs").Contains("BuildMirrorText")
            && Read("src/LogModule/ViewModels/TerminalViewModel.cs").Contains("AppendTerminalTextEvent"),
            "没有镜像 ⇒ 回到「用户完全看不见远程命令」，那就该继续禁用它");

        // ── ⑪ 私钥 / 免密登录（2026-11-17）────────────────────────────────
        var authSrc = Read("src/Tools/Services/SshAuthMethods.cs");
        Check("T33 认证装配只有一条路：私钥优先，密码兜底",
            Read("src/Tools/Services/HostDeployService.cs").Contains("SshAuthMethods.Build(host")
            && !Read("src/Tools/Services/HostDeployService.cs").Contains("new PasswordAuthenticationMethod(host.User, host.Password)"),
            "还留着写死的密码认证 ⇒ 配好免密的主机永远连不上，且报错指向不了真因");

        Check("T34 自动发现认这几个私钥，且顺序固定（新格式优先）",
            new[] { "id_ed25519", "id_ecdsa", "id_rsa", "id_dsa" }.All(authSrc.Contains)
            && authSrc.IndexOf("id_ed25519", StringComparison.Ordinal) < authSrc.IndexOf("id_rsa", StringComparison.Ordinal),
            "顺序反了会先拿老 rsa 去试，某些加固机器上直接被拒");

        Check("T35 主机列表要显示认证方式（否则看不出免密有没有生效）",
            Read("src/Agent/Tools/RemoteHostTools.cs").Contains("SshAuthMethods.DescribeAuth"),
            "列表不显示认证方式 ⇒ 用户只能靠「连不上」来猜");

        Check("T36 新增主机对话框能填私钥，且保存时真的带进 HostTarget",
            Read("src/DeployModule/Views/HostView.xaml").Contains("PrivateKeyPath")
            && Read("src/DeployModule/ViewModels/HostViewModel.cs").Contains("PrivateKeyPath = PrivateKeyPath"),
            "模型加了字段、对话框不认 ⇒ 用户只能手改配置文件，等于没做");

        // ── ⑫ 主机档案打通 + 监控历史落盘（2026-11-17）──────────────────────
        var monitorSvc = Read("src/Tools/Services/HostMonitorService.cs");
        var monitorVm = Read("src/DeployModule/ViewModels/MonitorViewModel.cs");

        Check("T37 监控历史既落盘也能读回（重启后趋势不丢）",
            monitorSvc.Contains("MonitorHistoryStore.Append") && monitorSvc.Contains("MonitorHistoryStore.Load"),
            "只写内存 ⇒ 重启后「过去 24 小时」永远空白，而数据其实采过");

        Check("T38 监控服务走 DI 单例，不再 new 第二份",
            !monitorVm.Contains("new HostMonitorService()") && monitorVm.Contains("IHostMonitor monitor"),
            "两个实例 = 两份历史 + 两套事件订阅，谁再注入单例就拿到空历史");

        Check("T39 两个入口互相打通（部署页派生监控 / 监控页关联部署档案）",
            Read("src/DeployModule/ViewModels/DeployViewModel.cs").Contains("HostLinkService.EnsureMonitorEntry")
            && monitorVm.Contains("HostLinkService.FindTarget")
            && monitorVm.Contains("HostLinkService.StableId"),
            "不打通 ⇒ 同一台机器配两遍，配了监控 agent 仍说没有主机；随机 Id 还会让历史断掉");

        Check("T43 终端远程执行：会话边界 + 同一套策略 + 超时可调",
            builtinSrc.Contains("当前不在远端 SSH 会话中")
            && builtinSrc.Contains("RemoteCommandPolicy.Classify")
            && builtinSrc.Contains("int timeoutSec = 60")
            && builtinSrc.Contains("[远端 {ip}]"),
            "会话边界只写不读 ⇒ ssh 退出后命令落在本机；无策略 ⇒ 终端成了绕过审批的后门");

        Check("T44 远程主机用「名称」标识：列表名称优先 + 占位符参数被点明",
            Read("src/Agent/Tools/RemoteHostTools.cs").Contains("LooksLikeRedactedPlaceholder")
            && Read("src/Agent/Tools/RemoteHostTools.cs").Contains("名称：")
            && Read("src/Agent/Tools/BuiltinTools.cs").Contains("LooksLikeRedactedPlaceholder")
            && Read("src/Agent/Providers/WorkflowHintsProvider.cs").Contains("host 参数用「名称」"),
            "外发脱敏把 IP 换成 [IP_1]：列表不给名称、参数不认占位符 ⇒ 模型只能反复猜");

        Check("T45 主机列表能编辑全部字段（复用新增弹窗，就地改原对象）",
            Read("src/DeployModule/Views/DeployView.xaml").Contains("EditHostCommand")
            && Read("src/DeployModule/Views/DeployView.xaml").Contains("ToggleMonitorCommand")
            && Read("src/DeployModule/ViewModels/DeployViewModel.cs").Contains("OnEditHost")
            && Read("src/DeployModule/ViewModels/DeployViewModel.cs").Contains("OnToggleMonitor")
            && Read("src/DeployModule/ViewModels/HostViewModel.cs").Contains("BeginEdit")
            && Read("src/DeployModule/ViewModels/HostViewModel.cs").Contains("BuildTargetFromForm"),
            "用户名/密码/私钥在列表里改不了 ⇒ 用户只能删了重加（历史与状态全丢）");

        Check("T46 监控页切回来能看到部署页新加的主机（导航时增量同步，不清采集状态）",
            Read("src/DeployModule/ViewModels/MonitorViewModel.cs").Contains("INavigationAware")
            && Read("src/DeployModule/ViewModels/MonitorViewModel.cs").Contains("SyncHostsFromConfig")
            && Read("src/DeployModule/ViewModels/MonitorViewModel.cs").Contains("OnNavigatedTo"),
            "只在构造时 LoadConfig 一次 ⇒ 部署页点了「加入监控」，切过去还是空列表");

        Check("T47 性能测试能读数：等待结果 + 上次结果查询 + 结果摘要格式",
            Read("src/Agent/Tools/BuiltinTools.cs").Contains("PerfRunBridge.RequestAsync")
            && Read("src/Agent/Tools/BuiltinTools.cs").Contains("GetPerformanceResult")
            && Read("src/Agent/Tools/BuiltinTools.cs").Contains("FormatPerfSummary")
            && Read("src/Agent/Tools/AgentFactoryTools.cs").Contains("GetPerformanceResult")
            && Read("src/Agent/Tools/ToolRoutingCatalog.cs").Contains("GetPerformanceResult")
            && Read("src/TestModule/ViewModels/PerformanceViewModel.cs").Contains("PerfRunBridge.Report"),
            "只发导航事件就返回 ⇒ 模型不知道测了几页、几页超阈值（性能是唯一只能按开关的能力）");

        Check("T48 性能第 2 步：Web Vitals 采集 + 网络档 + 基线回归都在",
            Read("src/Agent/Services/PerfVitalsCollector.cs").Contains("buffered: true")
            && Read("src/Agent/Services/PerfVitalsCollector.cs").Contains("timeOrigin")
            && Read("src/Agent/Services/PerfTestService.cs").Contains("CaptureBaselineAsync")
            && Read("src/Agent/Services/PerfTestService.cs").Contains("rec.Vitals = vitals")
            && Read("src/Agent/Services/PerfNetworkThrottle.cs").Contains("emulateNetworkConditions")
            && Read("src/TestModule/ViewModels/PerformanceViewModel.cs").Contains("PerfBaselineStore.Compare")
            && Read("src/TestModule/ViewModels/PerformanceViewModel.cs").Contains("PerfNetworkThrottle.AcquireAsync"),
            "采集没有下界 ⇒ 把应用启动的 LCP 算到最后一个菜单；限速不还原 ⇒ 后面所有功能测试一起变慢");

        Check("T49 「回归」判据必须同时看比例与绝对增量，且出错页不进基线",
            Read("src/Core/Services/PerfBaselineStore.cs").Contains("RegressionRatio = 1.10")
            && Read("src/Core/Services/PerfBaselineStore.cs").Contains("MinDeltaMs = 50")
            && Read("src/Core/Services/PerfBaselineStore.cs").Contains("PerformanceStatus.Error) continue"),
            "只看比例 ⇒ 60→66ms 天天报警；出错页进基线 ⇒ 下次「变快」是假象");

        // ── T50 浏览器工具重名（2026-11-29 实测装配期日志）────────────────────────
        // 现象：`[工具重名] BrowserOpen×2、BrowserScreenshot×2、BrowserType×2`。
        // 根因：内置池 `BuiltinTools.Browser*` 与协同池 `BrowserCoDriveTools` 各有一套同名方法。
        // 框架按工具名(Ordinal)去重，**两个不同实例的同名工具**会让它在首次对话时抛
        // InvalidOperationException —— 而那离根因（谁加了重名）非常远。
        // 契约：协同模式开启时从源头摘掉内置同名（以协同版为准：它操作"用户正在看的窗口"）。
        Check("T50 协同浏览器工具与内置同名工具不再共存",
            Read("src/Agent/Tools/AgentFactoryTools.cs").Contains("BuiltinTools.BrowserOpen")
            && Read("src/Agent/Tools/BrowserCoDriveTools.cs").Contains("nameof(BrowserOpen)")
            && Read("src/Agent/Services/AgentFactory.cs").Contains("coDriveNames")
            && Read("src/Agent/Services/AgentFactory.cs").Contains("tools.RemoveAll(f => coDriveNames.Contains(f.Name))"),
            "两批同名不同实例 ⇒ 首次对话抛 InvalidOperationException；装配末尾的通用去重保留的是内置版，与协同语义相反");

        Console.WriteLine($"汇总: {_pass} PASS / {_fail} FAIL");
        Environment.ExitCode = _fail == 0 ? 0 : 1;
    }
}
