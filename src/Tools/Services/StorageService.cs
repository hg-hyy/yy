using ClosedXML.Excel;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tools.Services;

public class StorageService : IStorageService
{
    #region 配置

    private readonly object _configLock = new object();

    /// <summary>工具配置（审批模式/勾选）单独的锁：与 AppConfig 是不同文件，各锁各的更精确。</summary>
    private readonly object _toolConfigLock = new object();

    // >0 表示正在做覆盖式重载:期间禁止自动落盘,避免写出“清空到一半”的配置.
    private int _suppressAutoSave;

    // 内存中的单例配置对象
    public ConfigModel ConfigModel { get; private set; } = new();
    public TreeModel TreeModel { get; private set; }
    public PromptModel PromptModel { get; private set; }
    public ToolModel ToolModel { get; private set; }

    // 基础根路径
    /// <summary>
    /// 数据根覆盖（2026-11-21）。宿主用 <c>--data-root</c> 指向用户能直接打开的目录
    /// （否则产物埋在 <c>bin\Debug\...</c> 下面，谁都找不到）；**产品不设就还是
    /// <c>&lt;exe&gt;\TestStudio</c>，默认行为一个字不变**。
    /// <para>2026-11-22：转发到 <see cref="DataRoot.Override"/> —— 历史库等
    /// <c>AgentService.AppDataRoot</c> 也必须跟同一个根，两处各算一次会分裂。</para>
    /// </summary>
    public static string? DataRootOverride
    {
        get => DataRoot.Override;
        set => DataRoot.Override = value;
    }

    public string AppDataRoot => DataRoot.Resolve();

    public string WorkspacesRoot => Path.Combine(AppDataRoot, "Workspaces");

    /// <summary>会话级工作区优先（<see cref="ScopedWorkspace"/>）；无作用域时回落全局配置。</summary>
    public string? WorkspaceRoot
    {
        get
        {
            var name = ScopedWorkspace.Current ?? ConfigModel.CurrentWorkspaceName;
            return string.IsNullOrEmpty(name) ? null : Path.Combine(WorkspacesRoot, name);
        }
    }

    public string StoryAnalysisDir => Path.Combine(AppDataRoot, "story_analysis");
    public string StoryCacheFile => Path.Combine(StoryAnalysisDir, "story_analysis_cache.json");
    public object _lock = new();

    public string AppConfig => Path.Combine(AppDataRoot, "config.json");

    public string TreeConfig => Path.Combine(AppDataRoot, "Treeconfig.json");

    public string ToolConfig => Path.Combine(AppDataRoot, "Toolconfig.json");

    public string PromoptConfig => Path.Combine(AppDataRoot, "Promoptconfig.json");

    public string? McpServerPath => WorkspaceRoot == null ? null : Path.Combine(WorkspaceRoot, "McpServer");
    public string? TemplatesPath => WorkspaceRoot == null ? null : Path.Combine(WorkspaceRoot, "Templates");

    public string SosCachesPath => Path.Combine(AppDataRoot, "SosCaches");

    public void ReloadConfigs()
    {
        lock (_configLock)
        {
            // 重新调用现有的加载逻辑
            LoadAppConfig(AppConfig);
            LoadPromoptConfig(PromoptConfig);
            LoadTreeConfig(TreeConfig);
            LoadToolConfig(ToolConfig);

            // 建议:重载后顺便执行一次磁盘扫描,确保物理文件夹和配置也是同步的
            ScanWorkspacesFromDisk();
        }
        LogService.Instance.AddLog("StorageService", "所有配置文件已手动重载", "notice");
    }

    /// 加载 config
    private void LoadAppConfig(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);

                if (ConfigModel == null)
                {
                    ConfigModel = JsonConvert.DeserializeObject<ConfigModel>(json) ?? new ConfigModel();
                }
                else
                {
                    // 使用 PopulateObject 而不是直接 = 赋值
                    // 这样可以保持 ConfigModel 的引用不变,UI 绑定不会失效
                    lock (_configLock)
                    {
                        // ★ PopulateObject 对集合是“追加”语义(不是替换):
                        //   不清空已有集合,每重载一次 HostTargets / ProductVersions 等就翻一倍,
                        //   写回 config.json 后就是大量重复配置.
                        //   这里只清空“本次 JSON 里确实有内容”的集合(保留集合实例,UI 绑定仍有效),
                        //   再填充;先反序列化一次做校验,避免清空到一半才发现 JSON 非法.
                        var fresh = JsonConvert.DeserializeObject<ConfigModel>(json);
                        if (fresh != null)
                        {
                            _suppressAutoSave++;
                            try
                            {
                                ClearCollectionsPresentInJson(ConfigModel, JToken.Parse(json), CreateConfigContractResolver());
                                JsonConvert.PopulateObject(json, ConfigModel, CreatePopulateSettings());
                            }
                            finally
                            {
                                _suppressAutoSave--;
                            }
                        }
                    }
                }
            }

            // ★★★ 2026-11-18(凭据卫生 P0):把历史版本硬编码的默认口令当成"未填写"清掉.
            //   只清"仍然是旧默认值"的那几项,用户自己填过的口令一律不动;
            //   清完落盘一次(幂等:下一次加载不会再命中,所以不会反复写盘).
            //   为什么不在这里顺手加密:DPAPI 绑定"用户+机器",会打破便携分发,且迁移风险高于收益
            //   (见 docs/agent-audit-framework-2026-11-17.md §6.14 的判断).
            if (ConfigModel != null && Core.Models.LegacyCredentialDefaults.Scrub(ConfigModel) is var cleared && cleared > 0)
            {
                LogService.Instance.AddLog("StorageService",
                    $"已把 {cleared} 处历史默认口令视为未填写并清空（请重新填写，或改用免密私钥）", "warn");
                SaveAppConfig("清除历史默认口令");
            }

            // 历史上“追加式合并”已经在 config.json 里留下了重复项(实测 menuRules 192 条只有 4 条不同),
            // 加载后做一次幂等清理并落盘,避免重复项继续被 UI 展示/参与匹配.
            if (ConfigModel != null && RemoveDuplicateConfigEntries())
            {
                LogService.Instance.AddLog("StorageService",
                    "已清理配置中的重复项（历史追加式合并遗留）", "notice");
                SaveAppConfig("清理重复配置");
            }

            // ★★★ 2026-11-30（数据根搬迁审计）：ProductPath 是**绝对路径**。迁移只复制文件、
            //   不改文件内容 ⇒ 搬到 %USERPROFILE%\TestStudio 之后，config.json 里的产品路径
            //   仍指向旧数据根（bin\...\TestStudio\Workspaces\...）。旧目录又没删（迁移不删），
            //   于是产品继续读写旧份：用户看到的"新数据根"和实际用的不是同一份，且旧目录
            //   一被 Rebuild/清理就整份丢失。这里按当前 Workspaces 根重定位一次（幂等）。
            if (ConfigModel != null && RebaseProductPaths())
            {
                LogService.Instance.AddLog("StorageService",
                    "配置里的产品路径已按当前数据根重定位（原值指向其他位置，且新位置存在同结构目录）", "notice");
                SaveAppConfig("重定位产品路径");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"加载配置失败: {ex.Message}", "error");
        }
        finally
        {
            // ★ 2026-10-29 二次定版:执行策略跟随用户配置,但**判据已改成"失败性质 + 预算"**.
            //   范围:off(全关)/ locator(仅定位类,默认)/ all(旧行为).
            //   放在 finally 里是为了"配置读失败"时也回到安全默认,而不是沿用上一轮状态.
            var uc = ConfigModel?.UserConfig;

            // 一次性迁移:v0 配置里的 AllowAiSelfHealing=false 是"全关时代"的默认值,
            // 新默认是"仅定位类".不迁移的话老用户升级后仍会觉得"自愈消失了".
            if (uc != null && uc.ConfigVersion < 1)
            {
                uc.AllowAiSelfHealing = true;    // 打开,但只作用于定位类
                uc.AiSelfHealAllTypes = false;
                uc.ConfigVersion = 1;
                try { SaveAppConfig(AppConfig); } catch { /* 迁移落盘失败不影响本次策略 */ }
            }

            Core.Models.ExecutionPolicy.SelfHealScope = uc == null
                ? Core.Models.AiSelfHealScope.LocatorOnly
                : !uc.AllowAiSelfHealing
                    ? Core.Models.AiSelfHealScope.Off
                    : uc.AiSelfHealAllTypes
                        ? Core.Models.AiSelfHealScope.All
                        : Core.Models.AiSelfHealScope.LocatorOnly;

            Core.Models.ExecutionPolicy.AllowAiOnlySteps = uc?.AllowAiOnlySteps ?? false;
        }
    }

    /// 保存 config
    public void SaveAppConfig(string configName)
    {
        lock (_configLock) // 增加线程锁
        {
            // 覆盖式重载/合并期间,清空集合会触发 CollectionChanged(如 DeployViewModel 的自动保存),
            // 此时 ConfigModel 只填了一半,落盘会写出空配置.等合并完成后再由调用方保存.
            if (_suppressAutoSave > 0) return;

            try
            {
                string filePath = AppConfig;
                string tempPath = filePath + ".tmp";

                string json = JsonConvert.SerializeObject(ConfigModel, Formatting.Indented);

                // 1. 先写临时文件
                File.WriteAllText(tempPath, json);

                // 2. 一次性原子替换。
                //    ★ 2026-11-29：旧实现是 `File.Delete(filePath)` 再 `File.Move(tempPath, filePath)`，
                //      两步之间进程被杀 ⇒ 目标文件已经删了、新文件还没就位 ⇒ **配置凭空消失**
                //      （tmp 还在，但启动时读的是 filePath）。Move(overwrite) 是单次原子替换。
                File.Move(tempPath, filePath, overwrite: true);

                LogService.Instance.AddLog("StorageService", $"{configName} 配置已保存", "notice");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("StorageService", $"保存失败: {ex.Message}", "error");
            }
        }
    }

    public void UpdateConfigFromJson(string json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            lock (_configLock)
            {
                // 先校验再清空:JSON 非法时不能动内存里的配置
                var fresh = JsonConvert.DeserializeObject<ConfigModel>(json);
                if (fresh == null) return;

                // ★ 同 LoadAppConfig:PopulateObject 会往已有集合里“追加”,
                //   不清空的话每保存一次(编辑器失焦即触发)配置就翻倍.
                //   只清空 JSON 中实际出现的集合,避免把未包含在本次 JSON 里的配置清掉
                //   (设置页允许用同一个编辑器打开 Toolconfig.json 等其它文件).
                _suppressAutoSave++;
                try
                {
                    ClearCollectionsPresentInJson(ConfigModel, JToken.Parse(json), CreateConfigContractResolver());

                    // 这样只会更新 json 中存在的字段
                    JsonConvert.PopulateObject(json, this.ConfigModel, CreatePopulateSettings());
                }
                finally
                {
                    _suppressAutoSave--;
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"JSON 解析失败，放弃自动保存: {ex.Message}", "warning");
            throw; // 抛出异常让 UI 层知道解析出错了
        }
    }

    // PopulateObject 统一用 Reuse:集合实例保持原引用(UI 绑定不失效).
    // 集合的“追加”问题由 ClearCollectionsPresentInJson 先行清空解决.
    // 其它设置继承全局 DefaultSettings(camelCase,日期格式,枚举转换器),避免保存/重载行为不一致.
    private static JsonSerializerSettings CreatePopulateSettings()
    {
        var settings = JsonConvert.DefaultSettings?.Invoke() ?? new JsonSerializerSettings();
        settings.ObjectCreationHandling = ObjectCreationHandling.Reuse;
        return settings;
    }

    private static IContractResolver CreateConfigContractResolver() =>
        JsonConvert.DefaultSettings?.Invoke()?.ContractResolver ?? new DefaultContractResolver();

    /// <summary>
    /// PopulateObject 复用已有对象时,集合成员是“往尾部追加”而不是替换.
    /// 这里按本次 JSON 的契约(含 camelCase 映射)只清空 JSON 中确实出现的集合,
    /// 既消除重复累积,又不会误删 JSON 里没写的配置.
    /// 集合实例本身保留,因此绑定到 HostTargets / ProductVersions 的 UI 不受影响.
    /// </summary>
    private static void ClearCollectionsPresentInJson(object? node, JToken json,
        IContractResolver resolver, HashSet<object>? visited = null)
    {
        if (node == null || json is not JObject jsonObject) return;

        visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!visited.Add(node)) return;

        var type = node.GetType();
        var contract = resolver.ResolveContract(type) as JsonObjectContract;
        if (contract == null) return;

        foreach (var jsonProperty in contract.Properties)
        {
            if (jsonProperty.Ignored) continue;

            var token = jsonObject[jsonProperty.PropertyName];
            if (token == null)
            {
                token = jsonObject.Properties()
                    .FirstOrDefault(p => string.Equals(p.Name, jsonProperty.PropertyName,
                                                      StringComparison.OrdinalIgnoreCase))?.Value;
            }
            if (token == null || token.Type == JTokenType.Null) continue;

            var value = GetMemberValue(type, jsonProperty.UnderlyingName, node);
            if (value == null) continue;

            if (value is System.Collections.IDictionary dictionary)
            {
                // 清空后所有键都按“新增”处理,不会复用旧元素(旧元素里的集合也就不会追加)
                dictionary.Clear();
            }
            else if (value is System.Collections.IList list)
            {
                list.Clear();
            }
            else if (token is JObject childObject)
            {
                // 嵌套配置对象会被复用,继续往下清它里面 JSON 覆盖到的集合
                ClearCollectionsPresentInJson(value, childObject, resolver, visited);
            }
        }
    }

    private static object? GetMemberValue(Type type, string? memberName, object instance)
    {
        if (string.IsNullOrEmpty(memberName)) return null;

        var prop = type.GetProperty(memberName, BindingFlags.Public | BindingFlags.Instance);
        if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0)
        {
            try { return prop.GetValue(instance); } catch { return null; }
        }

        var field = type.GetField(memberName, BindingFlags.Public | BindingFlags.Instance);
        if (field != null)
        {
            try { return field.GetValue(instance); } catch { return null; }
        }

        return null;
    }

    /// <summary>
    /// 清理历史追加式合并留下的重复项.只删除“内容完全一致”的重复项,
    /// 以及同一产品下重复的版本号,不触碰其它业务数据;返回是否有改动.
    /// </summary>
    private bool RemoveDuplicateConfigEntries()
    {
        bool changed = false;

        changed |= RemoveExactDuplicates(ConfigModel.HostTargets);
        changed |= RemoveExactDuplicates(ConfigModel.HostConfig);

        var perf = ConfigModel.PerformanceTestConfig;
        if (perf != null)
        {
            changed |= RemoveExactDuplicates(perf.MenuRules);
            changed |= RemoveExactDuplicates(perf.CustomFunctions);
            changed |= RemoveExactDuplicates(perf.ExcludeKeywords);
        }

        // 同一产品下版本号不应重复(扫描/同步逻辑都按版本号判重)
        foreach (var workspace in ConfigModel.Workspaces.Values)
        {
            foreach (var product in workspace.ProductModels.Values)
            {
                if (product.ProductVersions == null) continue;

                var seenVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var duplicated = product.ProductVersions
                    .Where(v => !string.IsNullOrWhiteSpace(v.VersionNumber) && !seenVersions.Add(v.VersionNumber))
                    .ToList();

                foreach (var version in duplicated)
                {
                    product.ProductVersions.Remove(version);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool RemoveExactDuplicates(System.Collections.IList? list)
    {
        if (list == null) return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new List<object?>();

        foreach (var item in list)
        {
            string key = item switch
            {
                null => "<null>",
                string s => s,
                _ => JsonConvert.SerializeObject(item)
            };

            if (!seen.Add(key)) duplicates.Add(item);
        }

        foreach (var item in duplicates)
            list.Remove(item);

        return duplicates.Count > 0;
    }

    private void LoadPromoptConfig(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                string json = File.ReadAllText(path);
                PromptModel = JsonConvert.DeserializeObject<PromptModel>(json);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"加载配置失败: {ex.Message}", "error");

        }

        // 兜底:如果加载失败,初始化空对象防止空指针
        PromptModel ??= new PromptModel();
    }

    public string InferStepTypeHint(string stepDescription)
    {
        if (string.IsNullOrWhiteSpace(stepDescription)) return string.Empty;

        var desc = stepDescription.ToLower();

        // 1. 优先判定是否为菜单切换 (优先级最高)
        bool isTopMenu = PromptModel.TopMenus.Any(m => stepDescription.Contains(m));
        bool isSubMenu = PromptModel.SubMenus.Any(m => stepDescription.Contains(m));

        if (isTopMenu || isSubMenu)
        {
            string tpl = PromptModel.Templates.GetValueOrDefault("Menu", "未配置菜单模板");
            string subStep = isSubMenu ? "  3. click 二级菜单（左侧导航）\n" : "";
            return tpl.Replace("{SUBMENU_STEP}", subStep);
        }

        // 2. 根据 Rules 匹配具体业务动作
        foreach (var rule in PromptModel.Rules)
        {
            if (rule.Keywords.Any(k => desc.Contains(k.ToLower())))
            {
                return PromptModel.Templates.GetValueOrDefault(rule.TemplateKey, $"未找到模板: {rule.TemplateKey}");
            }
        }

        // 3. 兜底返回验证模板
        return PromptModel.Templates.GetValueOrDefault("Default_Verify", "【步骤类型: 未知】\n请根据页面实际情况操作。");
    }

    private void LoadTreeConfig(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                string json = File.ReadAllText(path);
                TreeModel = JsonConvert.DeserializeObject<TreeModel>(json);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"加载配置失败: {ex.Message}", "error");

        }

        // 兜底:如果加载失败,初始化空对象防止空指针
        TreeModel ??= new TreeModel();
    }

    public void SaveTreeConfig()
    {
        try
        {
            string filePath = TreeConfig;
            string directory = Path.GetDirectoryName(filePath);

            // 确保 Config 文件夹存在
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonConvert.SerializeObject(TreeModel);
            File.WriteAllText(filePath, json);

            //LogService.Instance.AddLog("StorageService", "配置已保存", "notice");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"保存配置失败: {ex.Message}", "error");
        }
    }

    private void LoadToolConfig(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                string json = File.ReadAllText(path);
                ToolModel = JsonConvert.DeserializeObject<ToolModel>(json);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"加载配置失败: {ex.Message}", "error");

        }

        // 兜底:如果加载失败,初始化空对象防止空指针
        ToolModel ??= new ToolModel();
    }

    public void SaveToolConfig()
    {
        // ★ 2026-11-29：原来这里是裸 File.WriteAllText + 无锁。
        //   并发保存（自动保存 / 命令保存 / 后台任务）会让两个线程写同一个文件、内容交错，
        //   进程中途被杀则留下半截 JSON —— 下次启动解析失败、静默回默认值，
        //   用户只会看到"我配的东西全没了"。改走 AtomicFile（按路径加锁 + tmp + 原子替换）。
        lock (_toolConfigLock)
        {
            try
            {
                Core.Helpers.AtomicFile.WriteAllText(ToolConfig, JsonConvert.SerializeObject(ToolModel));
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("StorageService", $"保存配置失败: {ex.Message}", "error");
            }
        }
    }

    #endregion

    #region ctor

    private Lazy<IDocumentService> _documentService;

    private readonly IEventAggregator _ea;
    public StorageService(Lazy<IDocumentService> documentService, IEventAggregator ea)
    {

        _documentService = documentService;

        _ea = ea;

        // 启动时加载配置
        LoadAppConfig(AppConfig);

        LoadPromoptConfig(PromoptConfig);

        LoadTreeConfig(TreeConfig);

        LoadToolConfig(ToolConfig);

        LoadActivityConfig(ActivityConfig);
    }

    #endregion

    #region 工作空间

    public (string ws, string product, string version)? ParseManagedPath(string path)
    {
        try
        {
            var dir = new DirectoryInfo(path);

            // 假设选中的是 V3.0 (version)
            string version = dir.Name;

            // 父目录是产品名 (应用开发平台)
            var productDir = dir.Parent;
            if (productDir == null) return null;
            string productName = productDir.Name;

            // 再上一级是工作空间 (hyy)
            var workspaceDir = productDir.Parent;
            if (workspaceDir == null) return null;
            string workspaceName = workspaceDir.Name;

            // 再上一级必须是 "Workspaces" 锚点
            var rootDir = workspaceDir.Parent;
            if (rootDir == null || !string.Equals(rootDir.Name, "Workspaces", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return (workspaceName, productName, version);
        }
        catch { return null; }
    }

    public void SyncConfigEnvironment(string wsName, string productName, string versionName)
    {
        var config = ConfigModel;

        // 1. 确保工作空间存在
        if (!config.Workspaces.TryGetValue(wsName, out var workspace))
        {
            workspace = new WorkspaceModel { Name = wsName, Description = "自动识别并关联的工作空间" };
            config.Workspaces.Add(wsName, workspace);
        }

        // 2. 切换当前活跃工作空间
        config.CurrentWorkspaceName = wsName;

        // 3. 确保产品存在于该空间
        if (!workspace.ProductModels.TryGetValue(productName, out var product))
        {
            product = new ProductModel { ProductName = productName };
            workspace.ProductModels.Add(productName, product);
        }

        // 4. 确保版本存在
        var version = product.ProductVersions.FirstOrDefault(v =>
            string.Equals(v.VersionNumber, versionName, StringComparison.OrdinalIgnoreCase));

        if (version == null)
        {
            version = new VersionModel { VersionNumber = versionName, CreatedDate = DateTime.Now };
            product.ProductVersions.Add(version);
        }

        // 5. 设置为当前活跃
        product.ActiveVersionModel = version;
        workspace.LastProductName = productName;

        // 6. 保存配置到磁盘
        SaveAppConfig("同步物理目录结构到配置");

        // ★ 2026-11-04:切环境后立即补齐工作区目录 + 播种默认模板.
        //   此前 EnsureWorkspaceDirectories 全仓无调用点(死代码),于是新工作区/新机器上
        //   模板目录恒为空,只能靠人工拷文件;而且拷错类别(单复数目录)就静默失效.
        EnsureWorkspaceDirectories();
    }

    public void ScanWorkspacesFromDisk()
    {
        string workspacesRoot = WorkspacesRoot;
        if (!Directory.Exists(workspacesRoot)) return;

        var excludedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "McpServer", "Templates", "SosCaches"
        };

        bool changed = false;

        foreach (var workspaceDir in Directory.GetDirectories(workspacesRoot))
        {
            string workspaceName = Path.GetFileName(workspaceDir);
            if (excludedFolders.Contains(workspaceName) || IsHiddenScanDir(workspaceName)) continue;


            if (!ConfigModel.Workspaces.TryGetValue(workspaceName, out var workspace))
            {
                workspace = new WorkspaceModel { Name = workspaceName, Description = "磁盘同步" };
                ConfigModel.Workspaces[workspaceName] = workspace;
                changed = true;
            }

            foreach (var productDir in Directory.GetDirectories(workspaceDir))
            {
                string productName = Path.GetFileName(productDir);
                // ★ 排除隐藏目录(.git/.vs/.vscode 等):GitModule 会在工作空间根目录
                // git init,不排除就会把 .git 扫成"产品"(用户实测现象).
                if (excludedFolders.Contains(productName) || IsHiddenScanDir(productName)) continue;

                if (!workspace.ProductModels.TryGetValue(productName, out var product))
                {
                    product = new ProductModel { ProductName = productName };
                    workspace.ProductModels[productName] = product;
                    changed = true;
                }

                foreach (var versionDir in Directory.GetDirectories(productDir))
                {
                    string versionName = Path.GetFileName(versionDir);
                    if (excludedFolders.Contains(versionName) || !IsVersionLike(versionName)) continue;

                    // 这里的 Any 也要忽略大小写
                    if (!product.ProductVersions.Any(v => v.VersionNumber.Equals(versionName, StringComparison.OrdinalIgnoreCase)))
                    {
                        product.ProductVersions.Add(new VersionModel
                        {
                            VersionNumber = versionName,
                            CreatedDate = Directory.GetCreationTime(versionDir)
                        });
                        changed = true;
                    }
                }
            }
        }

        // 清理历史污染:早期版本会把 .git 等隐藏目录识别成产品/工作空间
        changed |= RemoveHiddenDirEntries();

        // 只有当当前没有选中的工作空间,或者选中的空间已经被删除了,才重新赋值
        if (string.IsNullOrEmpty(ConfigModel.CurrentWorkspaceName) ||
            !ConfigModel.Workspaces.ContainsKey(ConfigModel.CurrentWorkspaceName))
        {
            ConfigModel.CurrentWorkspaceName = ConfigModel.Workspaces.Keys.FirstOrDefault();
        }

        if (changed) SaveAppConfig("扫描发现新文件夹");
    }

    /// <summary>
    /// 隐藏目录(.git/.vs/.vscode 等)既不是工作空间也不是产品.
    /// 注意 Windows 大小写不敏感,这里只按名字前缀判断,不碰磁盘.
    /// </summary>
    private static bool IsHiddenScanDir(string name) =>
        !string.IsNullOrEmpty(name) && name.StartsWith(".", StringComparison.Ordinal);

    /// <summary>
    /// 把已被误识别为工作空间/产品的隐藏目录项从配置里移除(一次性清理).
    /// </summary>
    private bool RemoveHiddenDirEntries()
    {
        bool changed = false;

        var junkWorkspaces = ConfigModel.Workspaces.Keys
            .Where(IsHiddenScanDir)
            .ToList();
        foreach (var name in junkWorkspaces)
        {
            ConfigModel.Workspaces.Remove(name);
            changed = true;
            LogService.Instance.AddLog("StorageService",
                $"已移除被误识别为工作空间的隐藏目录: {name}", "notice");
        }

        foreach (var workspace in ConfigModel.Workspaces.Values)
        {
            var junkProducts = workspace.ProductModels.Keys
                .Where(IsHiddenScanDir)
                .ToList();
            foreach (var key in junkProducts)
            {
                workspace.ProductModels.Remove(key);
                changed = true;
                LogService.Instance.AddLog("StorageService",
                    $"已移除被误识别为产品的隐藏目录: {workspace.Name}/{key}", "notice");
            }
        }

        return changed;
    }

    public WorkspaceModel? CurrentWorkspace
    {
        get
        {
            // 会话级工作区优先：团队共赢一个宿主时，A 切工作区不能影响 B 的产物落点
            var scoped = ScopedWorkspace.Current;
            if (!string.IsNullOrEmpty(scoped) && ConfigModel.Workspaces.TryGetValue(scoped, out var picked))
                return picked;

            if (!string.IsNullOrEmpty(ConfigModel.CurrentWorkspaceName) &&
                ConfigModel.Workspaces.TryGetValue(ConfigModel.CurrentWorkspaceName, out var workspace))
                return workspace;

            return ConfigModel.Workspaces.Values.FirstOrDefault();
        }
    }

    #endregion

    #region 产品

    /// <summary>
    /// 当前产品名：**会话级优先**（2026-11-22）。没有作用域时回落工作区的 <c>LastProductName</c>，
    /// 那是个全局属性 —— 同工作区的两个 Web 会话选不同产品会互相覆盖，产物写到对方目录且不报错。
    /// </summary>
    public string CurrentActiveProductName => ScopedProduct.Current?.Product ?? CurrentWorkspace?.LastProductName;

    private static bool IsVersionLike(string name) => Regex.IsMatch(name, @"^[vV]\d+(\.\d+)*$");

    public List<RecentProductModel> BuildFromWorkspace(WorkspaceModel workspace)
    {
        var list = new List<RecentProductModel>();
        if (workspace == null) return list;

        foreach (var product in workspace.ProductModels.Values)
        {
            foreach (var version in product.ProductVersions)
            {
                list.Add(new RecentProductModel
                {
                    Name = product.ProductName,
                    Path = GetVersionRoot(workspace.Name, product.ProductName, version.VersionNumber),
                    Version = version.VersionNumber,
                    WorkspaceName = workspace.Name,
                    LastOpened = version.LastOpened,
                    CreateDate = version.CreatedDate,
                    Description = $"工作空间: {workspace.Name}"
                });
            }
        }
        return list;
    }

    public ProductModel ActivateProduct(RecentProductModel recentProduct)
    {
        // ★ 2026-11-04:最近项目列表可能来自别的工作区.不先切环境就会把产品"激活"到
        //   当前工作区里(找不到就返回 null),模板也会播种到错的工作区.
        //   只有在 WorkspaceName 明确且确实存在于配置里时才切,避免旧数据(无该字段)误动作.
        if (recentProduct != null
            && !string.IsNullOrWhiteSpace(recentProduct.WorkspaceName)
            && !string.Equals(recentProduct.WorkspaceName, ConfigModel.CurrentWorkspaceName, StringComparison.OrdinalIgnoreCase)
            && ConfigModel.Workspaces.ContainsKey(recentProduct.WorkspaceName))
        {
            SyncConfigEnvironment(recentProduct.WorkspaceName, recentProduct.Name, recentProduct.Version);
        }

        var workspace = CurrentWorkspace;

        if (workspace == null || recentProduct == null) return null;

        // 1. 查找产品 (利用我们之前设置的忽略大小写的 Dictionary)
        if (!workspace.ProductModels.TryGetValue(recentProduct.Name, out var product))
        {
            // 如果配置字典里根本没有这个产品,直接返回 null,不自动创建
            LogService.Instance.AddLog("Storage", $"激活失败：产品 {recentProduct.Name} 不存在于工作空间 {workspace.Name} 中", "warning");
            return null;
        }

        // 2. 查找版本
        string targetVersion = string.IsNullOrEmpty(recentProduct.Version) ? "V1.0" : recentProduct.Version;
        var version = product.ProductVersions.FirstOrDefault(v =>
            v.VersionNumber.Equals(targetVersion, StringComparison.OrdinalIgnoreCase));

        if (version == null)
        {
            // 如果该产品下没有这个版本,返回 null
            LogService.Instance.AddLog("Storage", $"激活失败：版本 {targetVersion} 不存在", "warning");
            return null;
        }

        // 3. 更新激活状态 (只有找到后才更新内存状态)
        version.LastOpened = DateTime.Now;
        workspace.LastProductName = product.ProductName;
        product.LastActiveVersion = version.VersionNumber;
        product.ActiveVersionModel = version;

        // 4. 校准物理路径 (使用我们之前修复的带 wsName 参数的方法)
        product.ProductPath = GetVersionRoot(workspace.Name, product.ProductName, version.VersionNumber);

        // 5. 保存配置并返回
        SaveAppConfig("产品激活");

        // ★ 2026-11-04:启动时用户选完项目走的就是这里(不走 SyncConfigEnvironment).
        //   不在这里补齐目录/播种模板,新装的机器打开任何项目都是"模板目录全空".
        //   幂等:只补缺失,已有文件一律跳过.
        EnsureWorkspaceDirectories();

        return product;
    }

    public void AddOrUpdateProduct(string productName, ProductModel model)
    {
        if (string.IsNullOrWhiteSpace(productName)) return;

        CurrentWorkspace?.ProductModels[productName] = model;
        SaveAppConfig("产品模型");
    }

    public void RemoveProduct(string productName)
    {
        if (CurrentWorkspace.ProductModels.Remove(productName))
        {
            var ws = CurrentWorkspace;
            // 如果删除的是当前工作空间正在使用的活跃产品,清除活跃标记
            if (ws?.LastProductName == productName)
            {
                ws.LastProductName = null;
            }
            SaveAppConfig("产品模型");
        }
    }

    #endregion

    #region 模型

    public void AddOrUpdateAiModel(string key, AiModel model)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        ConfigModel.AiModels[key] = model;
        SaveAppConfig("Ai模型");
    }

    public void RemoveAiModel(string key)
    {
        if (ConfigModel.AiModels.Remove(key))
        {
            SaveAppConfig("Ai模型");
        }
    }

    #endregion

    #region 活动

    public string ActivityConfig => Path.Combine(AppDataRoot, "Activityconfig.json");

    private List<ActivityModel> _activities = new();
    public ActivityModel ActivityModel { get; private set; }

    private (string workspaceName, string productName, string version) GetCurrentWorkspaceActiveContext()
    {
        var wsName = ConfigModel.CurrentWorkspaceName;
        if (!ConfigModel.Workspaces.TryGetValue(wsName, out var ws))
            return (wsName, null, null);

        var productName = ws.LastProductName;
        var product = ws.ProductModels.Values.FirstOrDefault(p => p.ProductName == productName);
        var version = product?.ActiveVersionModel?.VersionNumber ?? product?.LastActiveVersion;

        return (wsName, productName, version);
    }

    private void LoadActivityConfig(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                _activities = JsonConvert.DeserializeObject<List<ActivityModel>>(json) ?? new();
            }
        }
        catch { _activities = new(); }
    }

    // 记录(关键:自动持久化并发布事件)
    public void LogActivity(string action, string target, string user = "Admin", string status = "Info")
    {
        var (wsName, productName, version) = GetCurrentWorkspaceActiveContext();

        var activity = new ActivityModel
        {
            User = user,
            Action = action,
            Target = target,
            Status = status,
            WorkspaceName = wsName,
            ProductName = productName,
            Version = version,
            Timestamp = DateTime.Now,
        };

        // 插入到开头
        _activities.Insert(0, activity);

        // 总量上限:活动按产品分组后展示,100 条会在多产品/多版本间迅速互相挤掉,
        // 实测一条产品历史只剩个位数.5000 条 JSON 约 1MB,滚动淘汰足够.
        if (_activities.Count > 5000) _activities = _activities.Take(5000).ToList();

        SaveActivity();

        // 发布事件,通知 UI 刷新
        // 传递当前产品名称,让订阅者决定是否刷新
        _ea.GetEvent<MessageEvent>().Publish($"ActivityUpdated:{productName}");
    }

    // 保存(保存整个列表)
    public void SaveActivity()
    {
        try
        {
            string json = JsonConvert.SerializeObject(_activities, Formatting.Indented);
            File.WriteAllText(ActivityConfig, json);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("LocalStorage", $"保存活动日志失败: {ex.Message}", "error");
        }
    }

    /// <summary>
    /// 取当前工作空间 + 当前产品的活动记录(新的在前).
    /// count &lt;= 0 表示返回全部.
    ///
    /// 不再按版本过滤:活动是在"当时激活的版本"下写的,切换版本后旧记录会整体消失,
    /// 用户看到的就是"最近活动只剩一两条".Dashboard 的价值在于完整历史.
    /// </summary>
    public List<ActivityModel> GetRecentActivities(int count = 20)
    {
        var (wsName, productName, _) = GetCurrentWorkspaceActiveContext();

        if (string.IsNullOrEmpty(productName))
            return new List<ActivityModel>();

        var query = _activities.Where(a => a.WorkspaceName == wsName
                                        && a.ProductName == productName);

        return count > 0 ? query.Take(count).ToList() : query.ToList();
    }

    /// <summary>TestStudio 全局活动记录:不按工作空间/产品/版本过滤.</summary>
    public List<ActivityModel> GetAllRecentActivities(int count = 0)
    {
        return count > 0 ? _activities.Take(count).ToList() : _activities.ToList();
    }

    #endregion

    #region 目录

    // 将枚举分类映射为物理子文件夹
    public string GetFolder(string? productName, string? versionNumber, FolderCategory category)
    {
        // ★ 2026-11-22：产品/版本也支持会话级（Web 端选中后，调用方常常传空串过来）。
        //   作用域为空 ⇒ 参数原样传下去，行为与改动前一致。
        var scoped = ScopedProduct.Current;
        var product = string.IsNullOrEmpty(productName) ? scoped?.Product : productName;
        var version = string.IsNullOrEmpty(versionNumber) ? scoped?.Version : versionNumber;

        // 会话工作区名直接拼路径，不要求它先出现在 config 里（刚新建、还没入库的也能用）
        return GetFolder(ScopedWorkspace.Current ?? CurrentWorkspace?.Name, product, version, category);
    }

    /// <summary>
    /// 显式指定工作空间的目录获取(跨工作空间管理产品/版本时使用,
    /// 避免目录建到"当前激活工作空间"下面).
    /// </summary>
    public string GetFolder(string? wsName, string? productName, string? versionNumber, FolderCategory category)
    {
        // 1. 产品全局模板
        if (IsTemplateCategory(category))
        {
            if (TemplatesPath == null)
                throw new InvalidOperationException("当前没有选中任何工作空间，无法定位模板目录。");

            // 映射模板子目录名
            string sub = category switch
            {
                FolderCategory.PromptTemplates => "PromptTemplates",
                FolderCategory.TestPlanTemplates => "TestPlanTemplates",
                FolderCategory.TestCaseTemplates => "TestCaseTemplates",
                FolderCategory.TestReportTemplates => "TestReportTemplates",
                FolderCategory.WordTemplates => "WordTemplates",
                FolderCategory.SkillTemplates => "SkillTemplates",
                FolderCategory.AgentTemplates => "AgentTemplates",
                _ => "General"
            };
            string path = Path.Combine(TemplatesPath, sub);
            EnsureDir(path);
            return path;
        }

        // 2. 处理版本相关路径
        if (string.IsNullOrEmpty(wsName))
            throw new InvalidOperationException("未指定工作空间，无法定位版本目录。");

        string root = GetVersionRoot(wsName, productName, versionNumber);

        string relative = category switch
        {
            // 接口类:放在 Api 子目录下
            FolderCategory.Http or FolderCategory.Mqtt or FolderCategory.Websocket
                => Path.Combine("Api", category.ToString()),
            FolderCategory.Api => "Api",
            // 默认:文件夹名直接等于枚举名
            _ => category.ToString()
        };

        string finalPath = Path.Combine(root, relative);

        // ★★★ 2026-12-08（A2'）：**定时任务每次执行把报告类产物落到独立 run 子目录**。
        //
        //   为什么只动 TestReports：它是并发任务真正的冲突面（两个任务跑同一用例都往
        //   `TestReports/<同名报告>` 写，后跑的覆盖先跑的，谁跑出什么无迹可查）。
        //   用例 / 方案 / 脚本是**输入**，必须仍然指向同一份 —— 一起重定向会让任务读不到自己的用例。
        //
        //   为什么放在这里而不是每个写盘点：全仓 10+ 处写报告都走 GetFolder（GenerateService /
        //   TestRunViewModel / SecurityScanTools / PerfTestReportService…），在这里收口才不漏。
        //   作用域只由 TaskSchedulerService 在任务执行期间打开（AsyncLocal），
        //   用户自己的对话/UI 操作不受影响。
        if (category == FolderCategory.TestReports
            && TaskRunScope.Current is { } runId)
        {
            finalPath = Path.Combine(finalPath, runId);
            TaskRunScope.RegisterDirectory(runId, finalPath);
        }

        EnsureDir(finalPath);
        return finalPath;
    }

    // 获取产品\版本路径
    public string GetVersionRoot(string wsName, string productName, string versionNumber)
    {
        // 直接拼接,不使用全局的 WorkspaceRoot 属性
        return Path.Combine(WorkspacesRoot, wsName, productName, versionNumber);
    }

    /// <summary>
    /// 把 config 里 <see cref="ProductModel.ProductPath"/> 的旧绝对路径重定位到当前数据根。
    ///
    /// <para>为什么需要：<c>ProductPath</c> 由 <see cref="GetVersionRoot"/> 生成的**绝对路径**
    /// 被序列化进 config.json。数据根从 <c>&lt;exe&gt;\TestStudio</c> 搬到
    /// <c>%USERPROFILE%\TestStudio</c> 之后，迁移只复制文件、不改文件内容 ⇒ 路径仍指向旧目录。
    /// 旧目录又没删（迁移纪律：只复制不移动），于是产品继续读写旧份 —— 用户在"新数据根"里
    /// 看到的和实际用的不是同一份，而旧目录一旦被 Rebuild/清理就整份丢失。</para>
    ///
    /// <para>安全边界：① 已经在当前 Workspaces 根下的不动；② 只取 <c>\Workspaces\</c> 之后的
    /// 相对结构重拼，不猜版本号；③ 重拼后的目录必须**真实存在**，否则保持原值
    /// （数据没迁过来时，宁可维持旧行为，也不能把用户指向一个空目录）。</para>
    /// </summary>
    private bool RebaseProductPaths()
    {
        var workspaces = ConfigModel?.Workspaces;
        if (workspaces == null) return false;

        var root = WorkspacesRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var changed = 0;

        foreach (var workspace in workspaces.Values)
        {
            if (workspace?.ProductModels == null) continue;
            foreach (var product in workspace.ProductModels.Values)
            {
                var rebased = TryRebaseUnderWorkspaces(product?.ProductPath, root);
                if (rebased == null) continue;
                product!.ProductPath = rebased;
                changed++;
            }
        }

        return changed > 0;
    }

    /// <summary>
    /// 见 <see cref="RebaseProductPaths"/>。返回 null ＝ 不需要改或改不了。
    /// <para>公开是为了让回归测试能直接打判据（纯函数，不依赖 StorageService 实例）。</para>
    /// </summary>
    public static string? TryRebaseUnderWorkspaces(string? path, string workspacesRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        // 已经指向当前根：不动（Windows 上同一目录可能有不同写法，比较时忽略大小写与尾分隔符）
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(trimmed, workspacesRoot, StringComparison.OrdinalIgnoreCase)) return null;
        if (trimmed.StartsWith(workspacesRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;

        var idx = path.IndexOf(Path.DirectorySeparatorChar + "Workspaces" + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        var markerLength = 12; // "\Workspaces\"
        if (idx < 0)
        {
            // 兼容用正斜杠写的旧值
            idx = path.IndexOf("/Workspaces/", StringComparison.OrdinalIgnoreCase);
            markerLength = 12;
            if (idx < 0) return null;
        }

        var rel = path[(idx + markerLength)..]
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (rel.Length == 0) return null;

        string candidate;
        try { candidate = Path.GetFullPath(Path.Combine(workspacesRoot, rel)); }
        catch { return null; }

        return Directory.Exists(candidate) ? candidate : null;
    }

    // 获取目录路径
    private string GetCategoryPath(FolderCategory category)
    {
        // ★ 2026-11-22：会话级产品优先（Web 端选产品用）。没有作用域 ⇒ 与原逻辑完全一致。
        var scoped = ScopedProduct.Current;
        var productName = scoped?.Product ?? CurrentActiveProductName;

        var product = CurrentWorkspace?.ProductModels.Values
            .FirstOrDefault(p => p.ProductName == productName);

        // 2. 【关键修复】如果没产品,直接返回 null,不要 throw
        //    会话里指定的产品在工作区里不存在时，也按"没有产品"处理（不伪造路径）。
        if (product == null)
        {
            return null;
        }

        var versionNumber = scoped?.Version;
        if (string.IsNullOrEmpty(versionNumber))
            versionNumber = product.ActiveVersionModel?.VersionNumber;

        if (string.IsNullOrEmpty(versionNumber)) return null;

        return GetFolder(product.ProductName, versionNumber, category);
    }

    // 创建产品目录
    public void InitializeProductStructure(string productName, string versionNumber)
        => InitializeProductStructure(CurrentWorkspace?.Name, productName, versionNumber);

    /// <summary>
    /// 显式指定工作空间地初始化产品/版本目录结构.
    /// </summary>
    public void InitializeProductStructure(string? wsName, string productName, string versionNumber)
    {
        if (string.IsNullOrEmpty(wsName))
            throw new InvalidOperationException("未指定工作空间，无法初始化产品目录结构。");

        foreach (FolderCategory category in Enum.GetValues(typeof(FolderCategory)))
        {
            // ★ 2026-12-02：Tasks 是任务账的**列示分类**，不是版本目录 ——
            //   任务文件在数据根 `logs/tasks`，这里建一个空的 `<版本>/Tasks`
            //   只会让人以为"任务都丢了"。
            if (category == FolderCategory.Tasks) continue;

            // 仅初始化非模板类的文件夹
            if (!IsTemplateCategory(category))
            {
                GetFolder(wsName, productName, versionNumber, category);
            }
        }
    }

    // App 启动时调用:只创建与具体工作空间无关的根目录
    public void EnsureAppRootDirectories()
    {
        EnsureDir(AppDataRoot);
        EnsureDir(WorkspacesRoot);
        EnsureDir(SosCachesPath);
        EnsureDir(StoryAnalysisDir);

        // ★ 2026-12-07：用户级技能根。预先建出来（空目录不参与任何扫描），
        //   否则用户看到的是"技能放哪？"——目录不存在时还得自己猜路径。
        try { EnsureDir(SkillPaths.UserRoot); } catch { /* 只读盘等异常不阻断启动 */ }
    }

    // 在 IStorageService 和 StorageService 中添加
    public void InitializeWorkspace(string wsName)
    {
        if (string.IsNullOrWhiteSpace(wsName)) return;

        // 直接拼接路径,不依赖 CurrentWorkspaceName
        string wsPath = Path.Combine(WorkspacesRoot, wsName);

        // 1. 创建工作空间根目录
        EnsureDir(wsPath);

        // 2. 创建子目录
        EnsureDir(Path.Combine(wsPath, "McpServer"));
        string templatesPath = Path.Combine(wsPath, "Templates");
        EnsureDir(templatesPath);

        // 3. 创建模板子目录 (手动拼接路径,不依赖 GetFolder)
        EnsureDir(Path.Combine(templatesPath, "PromptTemplates"));
        EnsureDir(Path.Combine(templatesPath, "TestPlanTemplates"));
        EnsureDir(Path.Combine(templatesPath, "TestCaseTemplates"));
        EnsureDir(Path.Combine(templatesPath, "TestReportTemplates"));
        EnsureDir(Path.Combine(templatesPath, "WordTemplates"));
        EnsureDir(Path.Combine(templatesPath, "SkillTemplates"));

        // 4. ★ 2026-11-15:播种 AGENTS.md(给模型看的"本工作区规矩").
        //    与 SeedDefaultTemplates 同语义:**只补缺失,绝不覆盖**.
        //    读取侧见 Agent/Services/ProjectInstructions.cs(工作区根 → 子目录).
        Core.Services.WorkspaceAgentsTemplate.EnsureCreated(wsPath);
    }

    // 创建或切换到某个工作空间时调用:初始化该工作空间自己的目录
    public void EnsureWorkspaceDirectories()
    {
        if (WorkspaceRoot == null) return; // 没有当前工作空间,什么都不做,不兜底伪造

        EnsureDir(WorkspaceRoot);
        EnsureDir(McpServerPath);
        EnsureDir(TemplatesPath);

        GetFolder(null, null, FolderCategory.PromptTemplates);
        GetFolder(null, null, FolderCategory.TestCaseTemplates);
        // ★ 2026-11-04:方案/报告模板已下线,不再为新工作区建这两个空目录
        GetFolder(null, null, FolderCategory.WordTemplates);
        GetFolder(null, null, FolderCategory.SkillTemplates);
        GetFolder(null, null, FolderCategory.AgentTemplates);

        // ★ 2026-11-04:内置默认模板自动播种.
        //   旧流程:产品装好后模板目录是空的,用户必须自己把方案/用例/报告模板
        //   拷进 <工作区>/Templates/<类别>/ 才能在界面上选到 —— 每台机器,每个新工作区
        //   都要手工做一遍.
        //   现在:发行库 {BaseDirectory}/TestStudio/DefaultTemplates/<类别>/ 里的文件
        //   在创建/切换工作区时补进工作区;**只补缺失,绝不覆盖**用户改过的同名模板.
        SeedDefaultTemplates();

        // ★ 2026-11-18：内置默认用例（55 条网关用例）也"缺失即补"。
        //   与模板不同的两点：① 它进的是用例库（数据对象），不是文件目录；
        //   ② 幂等靠固定 Id，所以用户改过的默认用例不会被覆盖。
        SeedDefaultCases();

        // ★ 2026-11-15:AGENTS.md 也走"缺失即补"——存量工作区,或用户误删之后,
        //   下次切进来就有一份可用的默认规则(否则模型只能靠猜路径,逐目录扫).
        //   不想要:把文件清空(空=本工作区不加规则),或 logs/agents-md.txt 写 seed=off.
        Core.Services.WorkspaceAgentsTemplate.EnsureCreated(WorkspaceRoot);
    }

    /// <summary>
    /// 内置默认模板的发行根:<c>{BaseDirectory}/TestStudio/DefaultTemplates/&lt;类别&gt;/</c>.
    ///
    /// <para>与 <c>DefaultSkills</c> / <c>DefaultAgents</c> 是**两种不同的发行语义**,别混:</para>
    /// <list type="bullet">
    /// <item>技能 / 子 Agent:只读发行库,**直接生效**(SkillPaths / AgentPaths.ReleaseRoot),
    /// 工作区里那份是可选的 overlay.播种 = 制造一份会压住新版内置的旧副本,所以不做.</item>
    /// <item>模板:<c>LoadItems</c> 只读工作区 <c>Templates/&lt;类别&gt;/</c>,发行库里的东西不播种就永远看不见,
    /// 所以必须复制.</item>
    /// </list>
    /// <para>★★★ 2026-11-30：这里是 <see cref="DataRoot.InstallRoot"/>，**不是** <c>AppDataRoot</c>。
    /// 数据根默认搬到 <c>%USERPROFILE%\TestStudio</c> 之后，若仍读 <c>AppDataRoot</c>，
    /// 播种源就会指向一个空目录 —— 返回 0 个文件、一条日志都不报，用户只看到"新装机器模板全空"。
    /// 种子资产由 csproj 拷到 <c>&lt;exe&gt;\TestStudio\DefaultTemplates</c>，只有跟 exe 走才拿得到。</para>
    /// </summary>
    public string DefaultTemplatesRoot => Path.Combine(DataRoot.InstallRoot, "DefaultTemplates");

    /// <summary>
    /// 参与播种的模板类别(= 物理目录名,与 <see cref="GetFolder"/> 的映射同一份口径).
    /// 刻意**不含** SkillTemplates / AgentTemplates —— 见 <see cref="DefaultTemplatesRoot"/> 的说明.
    /// 回归锁在 StudioTest.TemplateSeedTests(防止有人日后把技能目录加回来).
    /// </summary>
    public static readonly string[] SeededTemplateFolders =
    [
        // 用例模板(xlsx,导入用例的结构)与 Word 导出套版仍是"文件资产";
        // 方案/报告模板已下线(章节结构全在 generation.md 的四类提示词里),
        // PromptTemplates 也不在这里——提示词由 PromptService 的嵌入资源维护.
        "TestCaseTemplates",
        "WordTemplates",
    ];

    /// <summary>
    /// 把内置默认模板播种到当前工作区(幂等).返回本次复制的文件数.
    /// 规则:**只补缺失**——目标已存在同名文件一律跳过,用户改过的模板不会被发行版覆盖.
    /// </summary>
    public int SeedDefaultTemplates()
    {
        var root = DefaultTemplatesRoot;
        var templates = TemplatesPath;
        if (templates == null || !Directory.Exists(root)) return 0;

        // 放错位置的高频情况:把技能/子 Agent 定义塞进了 DefaultTemplates.
        // 它们有自己的发行库,这里不复制,但要明确告诉用户"放了也不会生效".
        foreach (var ignored in new[] { "SkillTemplates", "AgentTemplates" })
        {
            if (Directory.Exists(Path.Combine(root, ignored)))
            {
                LogService.Instance.AddLog("StorageService",
                    $"DefaultTemplates/{ignored} 不参与播种：技能与子 Agent 走只读发行库"
                    + $"（DefaultSkills / DefaultAgents），复制到工作区反而会压住内置新版。", "warning");
            }
        }

        var (copied, skipped) = CopyMissingTemplateFiles(root, templates, SeededTemplateFolders,
            issue => LogService.Instance.AddLog("StorageService", $"播种模板失败：{issue}", "warning"));

        if (copied > 0 || skipped > 0)
        {
            LogService.Instance.AddLog("StorageService",
                $"默认模板已就位：新增 {copied} 个，已存在跳过 {skipped} 个（目录 {root}）。", "info");
        }
        return copied;
    }

    /// <summary>
    /// 内置默认用例的发行根：<c>&lt;exe&gt;\TestStudio\DefaultCase\</c>（2026-11-18）。
    /// <para>同 <see cref="DefaultTemplatesRoot"/>：这是**发行资产**，读 <see cref="DataRoot.InstallRoot"/>，
    /// 不跟可变数据根搬家。</para>
    /// </summary>
    public string DefaultCasesRoot => Path.Combine(DataRoot.InstallRoot, "DefaultCase");

    /// <summary>
    /// 把内置默认用例播种进当前工作区用例库（幂等，**只补缺失**）。返回本次新增条数。
    ///
    /// <para><b>与模板播种的区别</b>：模板是文件资产，复制过去即可；用例是**数据对象**，
    /// 必须解析成 <see cref="TestCase"/> 再走 <see cref="SaveTestCase"/> 才进得了用例库
    /// （工作区 <c>TestCases/</c> 下的 json 由 SaveJson 按 Id 命名）。</para>
    ///
    /// <para><b>幂等靠固定 Id</b>（<c>DEF-&lt;文件名&gt;</c>）：已存在就跳过，所以用户改过的默认用例
    /// 不会被后续发行覆盖；也只有这样每次启动才不会反复导入副本。</para>
    ///
    /// <para>解析失败只记 warning 不抛——一条坏用例不该让工作区初始化失败。</para>
    /// </summary>
    public int SeedDefaultCases()
    {
        var root = DefaultCasesRoot;
        if (!Directory.Exists(root)) return 0;

        HashSet<string> existing;
        try
        {
            existing = GetTestCases().Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService",
                $"读取用例库失败，跳过默认用例播种：{ex.Message}", "warning");
            return 0;
        }

        int added = 0, patched = 0;

        // 已入库的默认用例（用于"补齐参数组"，见下）
        List<Core.Models.TestCase> library;
        try { library = GetTestCases(); }
        catch { library = new List<Core.Models.TestCase>(); }

        foreach (var file in Directory.GetFiles(root, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            var id = Core.Services.DefaultCaseParser.IdPrefix + stem;

            Core.Models.TestCase? tc;
            try
            {
                tc = Core.Services.DefaultCaseParser.Parse(File.ReadAllText(file), stem);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("StorageService",
                    $"默认用例解析失败（{stem}）：{ex.Message}", "warning");
                continue;
            }

            if (tc is null)
            {
                LogService.Instance.AddLog("StorageService",
                    $"默认用例无有效用例项，已跳过：{stem}", "warning");
                continue;
            }

            if (existing.Contains(id))
            {
                // ★★★ 2026-11-18 定向补齐：DefaultCaseParser 早期版本**没读 parameterSets**，
                //   于是已入库的默认用例里，数据驱动的那些项参数组是空的 —— 执行时不展开，
                //   断言就去页面里找字面量 "{{期望文案}"，每条都失败（NAV-01 实测）。
                //   补齐判据在 PatchMissingParameterSets（纯函数，可单测）。
                var libCase = library.FirstOrDefault(t =>
                    string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
                if (libCase is not null)
                {
                    int filled = PatchMissingParameterSets(libCase, tc);
                    if (filled > 0)
                    {
                        try
                        {
                            SaveTestCase(libCase);
                            patched += filled;
                            LogService.Instance.AddLog("StorageService",
                                $"默认用例「{libCase.Name}」补齐了 {filled} 项数据驱动参数组"
                                + "（此前缺失会导致占位符 {{…}} 被当成断言文本）。", "info");
                        }
                        catch (Exception ex)
                        {
                            LogService.Instance.AddLog("StorageService",
                                $"默认用例参数组补齐失败（{stem}）：{ex.Message}", "warning");
                        }
                    }
                }
                continue;
            }

            try
            {
                SaveTestCase(tc);
                existing.Add(id);
                added++;
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("StorageService",
                    $"默认用例入库失败（{stem}）：{ex.Message}", "warning");
            }
        }

        if (added > 0 || patched > 0)
        {
            LogService.Instance.AddLog("StorageService",
                $"内置默认用例已入库：新增 {added} 组"
                + (patched > 0 ? $"、补齐参数组 {patched} 项" : "")
                + $"（产品「{Core.Services.DefaultCaseParser.DefaultProductName}」，目录 {root}）。", "info");
        }
        return added;
    }

    /// <summary>
    /// 给已入库的默认用例补齐**缺失的**数据驱动参数组（2026-11-18）。返回补齐的用例项数。
    ///
    /// <para><b>为什么要补</b>：解析器早期版本没读 <c>parameterSets</c>，已经播种进用户库的
    /// 默认用例参数组是空的。执行时不展开，断言就拿着字面量 <c>{{期望文案}}</c> 去页面里找，
    /// 每条都失败 —— 而失败信息看起来像"SUT 页面缺内容"（NAV-01 实测）。</para>
    ///
    /// <para><b>三个条件同时成立才算缺失</b>（少一个都不动，避免覆盖用户改动）：</para>
    /// <list type="number">
    /// <item>库里该项参数组为空；</item>
    /// <item>发行版同一项有参数组；</item>
    /// <item>库里该项的步骤里**还留着 <c>{{占位符}}</c>** —— 用户若把占位符也一起清掉了，
    /// 说明是有意去掉数据驱动，不该强行恢复。</item>
    /// </list>
    /// </summary>
    public static int PatchMissingParameterSets(Core.Models.TestCase library, Core.Models.TestCase release)
    {
        if (library?.TestCaseItemList is not { Count: > 0 }) return 0;
        if (release?.TestCaseItemList is not { Count: > 0 }) return 0;

        int filled = 0;
        foreach (var srcItem in release.TestCaseItemList)
        {
            var dstItem = library.TestCaseItemList.FirstOrDefault(x =>
                string.Equals(x.Id, srcItem.Id, StringComparison.OrdinalIgnoreCase));
            if (dstItem is null) continue;
            if (dstItem.ParameterSets is { Count: > 0 }) continue;
            if (srcItem.ParameterSets is not { Count: > 0 }) continue;

            bool stillHasPlaceholder = dstItem.TestCaseSteps.Any(s =>
                (s.StepAction ?? "").Contains("{{")
                || (s.ToolArgs ?? "").Contains("{{")
                || (s.ExpectedResult ?? "").Contains("{{"));
            if (!stillHasPlaceholder) continue;

            dstItem.ParameterSets = srcItem.ParameterSets;
            filled++;
        }
        return filled;
    }

    /// <summary>
    /// 播种核心(纯函数,可独立回归):把 <paramref name="sourceRoot"/>&lt;folder&gt; 下缺失的文件
    /// 复制到 <paramref name="targetRoot"/>&lt;folder&gt;.
    ///
    /// <para>只补缺失是硬约束:模板是用户会改的东西,覆盖一次就等于抹掉他的定制.</para>
    /// </summary>
    public static (int Copied, int Skipped) CopyMissingTemplateFiles(
        string sourceRoot,
        string targetRoot,
        IEnumerable<string> folders,
        Action<string>? onIssue = null)
    {
        int copied = 0, skipped = 0;

        foreach (var folder in folders)
        {
            var src = Path.Combine(sourceRoot, folder);
            if (!Directory.Exists(src)) continue;

            var dst = Path.Combine(targetRoot, folder);
            foreach (var file in Directory.GetFiles(src, "*.*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(src, file);
                var target = Path.Combine(dst, rel);

                if (File.Exists(target)) { skipped++; continue; }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target);
                    copied++;
                }
                catch (Exception ex)
                {
                    onIssue?.Invoke($"{folder}/{rel} — {ex.Message}");
                }
            }
        }

        return (copied, skipped);
    }

    // --- 模板目录辅助工具 ---
    private bool IsTemplateCategory(FolderCategory cat)
    {
        return cat == FolderCategory.Templates ||
               cat.ToString().Contains("Templates");
    }

    //创建目录
    private void EnsureDir(string path)
    {
        if (!string.IsNullOrEmpty(path) && !Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }
    }

    // 实现接口
    public IReadOnlyDictionary<string, int> FolderStepMapping => _folderStepMapping;

    // 保持为内部静态以节省内存,但通过实例属性公开
    private static readonly Dictionary<string, int> _folderStepMapping = new()
    {
        { "PRDocuments", 1 },
        { "DSDocuments", 2 },
        { "TestPlans", 3 },
        { "TestCases", 4 },
        { "RunnedTestCases", 5 },
        { "Bugs", 6 },
        { "TestReports", 7 },
        { "Api", 8 },
        { "Http", 9 },
        { "Mqtt", 10 },
        { "Websocket", 11 },
        { "Scenarios", 12 },
        { "Templates", 13 },
        { "PromptTemplates ", 14 },
        { "TestPlanTemplates", 15 },
        { "TestCaseTemplates", 16 },
        { "TestReportTemplates", 17 },
        { "WordTemplates", 18 },
        { "FlowGraph", 19 },
        { "Screenshots", 20 },
        { "Logs", 21 },
        { "TestScripts", 22 },
        { "QaWorkspace", 29 },
        { "SkillTemplates", 23 },
        { "Temp", 24 },
        { "MindMaps", 25 },
        { "ElectricalDesign", 26 },
    };

    #endregion

    #region Skills

    /// <summary>
    /// 返回给 AI 的工具定义列表(OpenAI function calling 格式).
    /// ToolDefinition 本身就是标准格式,直接序列化即可.
    /// </summary>
    public List<object> GetDynamicTools()
    {
        return GetSkills()
            .Where(s => s.IsEnabled && s.ToolDefinition != null)
            .Select(s => (object)s.ToolDefinition!)
            .ToList();
    }

    /// <summary>
    /// /skills 命令显示的工具摘要,现在直接用 SkillModel 的便捷属性.
    /// </summary>
    public string GetSkillsSummary()
    {
        var skills = GetSkills()
            .Where(s => s.IsEnabled && s.ToolDefinition != null)
            .ToList();

        if (!skills.Any()) return "🛠️ 当前未加载任何 AI 扩展技能。";

        var sb = new StringBuilder();
        sb.AppendLine("🛠️ **当前 AI 可用扩展工具列表:**");

        foreach (var skill in skills)
        {
            string name = skill.ToolName;
            string desc = skill.ToolDescription;

            if (string.IsNullOrEmpty(name))
                sb.AppendLine($"- **{skill.Name}**: (工具定义解析失败)");
            else
                sb.AppendLine($"- **{name}**: {desc}  _(技能: {skill.Name})_");
        }

        return sb.ToString();
    }

    public List<SkillModel> GetSkills()
    {
        var result = new List<SkillModel>();

        // ★ 2026-12-07：三棵根（优先级顺序）——
        //   ① 工作区 overlay：项目专用 / 本地改过，同名压住后面两棵；
        //   ② 用户级 <数据根>\skills：个人的技能与个人装的 MCP 服务器，跨工作区生效；
        //   ③ 发行库 DefaultSkills：只读内置。
        //   早先只在 CurrentWorkspace == null 时直接返回空 —— 有了用户级根之后，
        //   "没选工作区就一个技能都没有"不再成立（个人 MCP 服务器与模型配置无关），
        //   所以这里改成按根收集，工作区那棵缺席就跳过。
        var roots = new List<string>();
        if (CurrentWorkspace != null)
        {
            var wsSkills = GetFolder("", "", FolderCategory.SkillTemplates);
            if (!string.IsNullOrWhiteSpace(wsSkills)) roots.Add(wsSkills);
        }
        var userRoot = SkillPaths.UserRoot;
        if (!roots.Any(r => PathsEqual(r, userRoot))) roots.Add(userRoot);
        foreach (var extra in SkillRoots(null))
            if (!roots.Any(r => PathsEqual(r, extra))) roots.Add(extra);

        // 按 Id 去重(先到先得):顶层 JSON 是"用户编辑后的版本",
        // 同名目录技能包让位(否则 AiManagerView 切换启用后会一份技能显示两条).
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(SkillModel skill)
        {
            if (string.IsNullOrWhiteSpace(skill.Id)) skill.Id = skill.Name;
            if (string.IsNullOrWhiteSpace(skill.Id)) return;
            if (!seenIds.Add(skill.Id)) return;
            result.Add(skill);
        }

        foreach (var skillsPath in roots)
        {
            // ★ 2026-10-20:目录不存在时跳过——旧实现直接 Directory.GetFiles,
            //   目录缺失会抛 DirectoryNotFoundException(AiManagerView 无 try/catch).
            if (!Directory.Exists(skillsPath)) continue;

            // 发行库只认"技能包目录"（SKILL.md / skill.json），顶层散文件不扫（见下方注释）
            var isRelease = PathsEqual(skillsPath, SkillPaths.ReleaseRoot);

            // ── 读取 JSON 技能(工具型)────────────────────────────
            //   发行库：顶层散放的 json/md 不是发布形态，以前没扫、现在也不扫（内置行为零变化）；
            //   工作区 / 用户级根相反 —— 顶层直接丢一个 json/md 是最省事的写法，照旧扫。
            if (!isRelease)
            {
                foreach (var file in Directory.GetFiles(skillsPath, "*.json"))
                {
                    seenFiles.Add(file);
                    try
                    {
                        var skill = JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(file));
                        if (skill != null)
                        {
                            skill.FilePath = file;
                            Add(skill);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.AddLog("LocalStorage",
                            $"JSON技能解析失败: {Path.GetFileName(file)} - {ex.Message}", "error");
                    }
                }
            }

            // ── 读取 Markdown 技能(知识型)────────────────────────
            if (!isRelease)
            {
                foreach (var file in Directory.GetFiles(skillsPath, "*.md"))
                {
                    seenFiles.Add(file);
                    try
                    {
                        string content = File.ReadAllText(file, Encoding.UTF8);
                        Add(ParseMarkdownSkill(file, content));
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.AddLog("LocalStorage",
                            $"MD技能解析失败: {Path.GetFileName(file)} - {ex.Message}", "error");
                    }
                }
            }

            // ── ★ 2026-10-20:读取"技能包目录"(入口是包内 SKILL.md / skill.json)──────
            //   根因(用户报"技能模板有技能,AiManagerView 却没有"):产品默认技能是**目录形式**,
            //   旧 GetSkills 只扫顶层 *.json/*.md,子目录整包漏光 → 技能 Tab 空白,知识注入也拿不到.
            //   ★ 2026-11-03 overlay:两棵根按优先级扫(工作区 overlay 在前,发行库在后),
            //   同名先到先得 —— 内置技能不再复制进工作区也能在 UI 里看到,能启用/禁用.
            //   ★ 2026-12-07:加入用户级根(跨工作区)后仍然是"先到先得",三棵同构.
            //   约定:技能包内部不再下钻(runtime/ scripts/ references/ 里的散文件不算技能),
            //   `_` 前缀目录(_legacy = 迁移让位的旧副本)整棵跳过.
            foreach (var file in EnumerateSkillEntries(skillsPath))
            {
                if (!seenFiles.Add(file)) continue; // 顶层已处理

                var fileName = Path.GetFileName(file);

                try
                {
                    // 技能 id/name 用"包目录名"——否则多个包的 SKILL.md 都叫 SKILL 撞车;
                    // front matter / JSON 里有 name 时以其为准(ParseMarkdownSkill 内覆盖).
                    var packageName = Path.GetFileName(Path.GetDirectoryName(file)!) ?? fileName;

                    if (fileName.Equals("skill.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var skill = JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(file));
                        if (skill != null)
                        {
                            if (string.IsNullOrWhiteSpace(skill.Id)) skill.Id = packageName;
                            skill.FilePath = file;
                            Add(skill);
                        }
                    }
                    else
                    {
                        string content = File.ReadAllText(file, Encoding.UTF8);
                        Add(ParseMarkdownSkill(file, content, packageName));
                    }
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("LocalStorage",
                        $"技能包解析失败: {Path.GetFileName(file)} - {ex.Message}", "error");
                }
            }
        }

        return result;
    }

    /// <summary>两个路径是否指向同一个目录（大小写不敏感，容忍尾部分隔符）。</summary>
    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>
    /// 技能生效根(优先级顺序):工作区 overlay → 用户级 → 发行库 {BaseDirectory}/TestStudio/DefaultSkills.
    /// 发行库只读引用,不再整包复制进工作区(与 Agent 侧 SkillLibrary.ResolveRoots 同口径).
    /// <para>参数为空 = 不追加工作区那棵（用户级/发行库两棵与工作区无关）。</para>
    /// </summary>
    private static IEnumerable<string> SkillRoots(string? workspaceSkillsPath)
    {
        if (!string.IsNullOrWhiteSpace(workspaceSkillsPath))
            yield return workspaceSkillsPath;

        var user = Core.Services.SkillPaths.UserRoot;
        if (Directory.Exists(user) &&
            (string.IsNullOrWhiteSpace(workspaceSkillsPath) || !PathsEqual(user, workspaceSkillsPath)))
            yield return user;

        var release = Core.Services.SkillPaths.ReleaseRoot;
        if (Directory.Exists(release) &&
            (string.IsNullOrWhiteSpace(workspaceSkillsPath) || !PathsEqual(release, workspaceSkillsPath)) &&
            !PathsEqual(release, user))
            yield return release;
    }

    /// <summary>
    /// 枚举技能包入口文件(SKILL.md / skill.json).
    /// 规则:`_` 前缀目录整棵跳过(_legacy 是迁移让位的旧副本);命中技能入口后不再下钻
    /// (runtime/ scripts/ references/ 里的散文件不是技能);顶层目录本身不算技能包.
    /// </summary>
    private static IEnumerable<string> EnumerateSkillEntries(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var isRoot = string.Equals(dir, root, StringComparison.OrdinalIgnoreCase);

            if (!isRoot)
            {
                var dirName = Path.GetFileName(dir);
                if (dirName.StartsWith("_", StringComparison.Ordinal)) continue;

                var md = Path.Combine(dir, "SKILL.md");
                var sj = Path.Combine(dir, "skill.json");
                bool entry = false;
                if (File.Exists(md)) { yield return md; entry = true; }
                if (File.Exists(sj)) { yield return sj; entry = true; }
                if (entry) continue; // 技能包内部不再下钻
            }

            foreach (var sub in Directory.GetDirectories(dir)) stack.Push(sub);
        }
    }

    /// <summary>
    /// 当前工作区的技能目录（没有工作区 ⇒ null，**不建目录**）。
    /// <para>旧代码直接用 <c>GetFolder(SkillTemplates)</c>，无工作区时会抛；
    /// 有了用户级根之后"写技能"不再必须有工作区（个人 MCP 就写个人根）。</para>
    /// </summary>
    private string? WorkspaceSkillsDir()
    {
        if (TemplatesPath == null) return null;
        try { return GetFolder("", "", FolderCategory.SkillTemplates); }
        catch { return null; }
    }

    public SkillModel? GetSkill(string id)
    {
        // 工作区 → 个人级（与 GetSkills 的优先级一致）；发行库里的包目录不按 id 查（无对应 json）
        var candidates = new List<string>();
        if (WorkspaceSkillsDir() is { } wsDir) candidates.Add(Path.Combine(wsDir, $"{id}.json"));
        candidates.Add(Path.Combine(SkillPaths.UserRoot, $"{id}.json"));

        foreach (var file in candidates)
        {
            if (!File.Exists(file)) continue;
            try { return JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(file)); }
            catch { /* 损坏当作不存在，继续找下一棵根 */ }
        }
        return null;
    }

    /// <summary>
    /// 解析 Markdown 技能文件.
    /// 支持 YAML Front Matter 提取元数据,其余内容作为知识注入 System Prompt.
    ///
    /// 示例文件格式(test_writing_expert.md):
    /// ---
    /// name: 测试用例编写专家
    /// description: 掌握各类测试设计方法,能高质量生成测试用例
    /// enabled: true
    /// icon: ✍️
    /// ---
    /// ## 角色定位
    /// 你是一位资深测试工程师,熟悉等价类划分,边界值分析...
    ///
    /// ★ 2026-10-20:<paramref name="fallbackId"/> 用于技能包目录里的 SKILL.md——
    /// 传包目录名,否则文件名为 SKILL 时多个技能包的 id/name 全部撞车.
    /// front matter 里有 name 时仍以 name 为准.
    /// </summary>
    private static SkillModel ParseMarkdownSkill(string filePath, string content, string? fallbackId = null)
    {
        string id = fallbackId ?? Path.GetFileNameWithoutExtension(filePath);
        string name = id;
        string desc = "";
        string version = "";
        bool enabled = true;
        string icon = "📄";
        string keywords = "";
        string body = content;

        // 尝试解析 YAML Front Matter(--- 包裹的头部)
        var frontMatterMatch = Regex.Match(content,
            @"^---\s*\n([\s\S]*?)\n---\s*\n([\s\S]*)$");

        if (frontMatterMatch.Success)
        {
            string yaml = frontMatterMatch.Groups[1].Value;
            body = frontMatterMatch.Groups[2].Value.Trim();

            // 简单 KV 解析(不引入 YamlDotNet 依赖)
            foreach (var line in yaml.Split('\n'))
            {
                var kv = line.Split(':', 2);
                if (kv.Length != 2) continue;

                string key = kv[0].Trim().ToLower();
                string val = kv[1].Trim().Trim('"', '\'');

                switch (key)
                {
                    case "name": name = val; break;
                    case "description": desc = val; break;
                    case "version": version = val; break;
                    case "enabled": enabled = val.ToLower() != "false"; break;
                    case "icon": icon = val; break;
                    // ★ 2026-11-20：知识型技能的触发词（没有它就只能靠名称全名命中）
                    case "keywords": keywords = val; break;
                }
            }
        }

        return new SkillModel
        {
            Id = id,
            Name = name,
            Description = desc,
            Version = version,
            Content = body,
            Keywords = keywords,
            ImplementationType = "MARKDOWN",
            FilePath = filePath,
            IsEnabled = enabled,
            Icon = icon,
            ToolDefinition = null // 知识型技能没有工具定义
        };
    }

    public void SaveSkill(SkillModel skill)
    {
        // ★ 2026-12-07：个人级技能要写回个人级目录。
        //   否则"在 AI 管理面板改了自己装的 MCP 服务器"会静默落成一份工作区副本，
        //   个人那份不变、只对这个工作区生效 —— 换工作区发现改动"没了"，极难解释。
        //   发行库是只读资产，FilePath 落在里面时按"另存为工作区"处理（也是历史行为）。
        var targetDir = WorkspaceSkillsDir()
            ?? (skill.FilePath is { Length: > 0 } fp && !SkillPaths.IsInReleaseRoot(fp) ? Path.GetDirectoryName(fp) : null)
            ?? SkillPaths.UserRoot;   // 没工作区 ⇒ 落到个人级（不再是抛异常）
        var filePath = skill.FilePath;
        if (!string.IsNullOrWhiteSpace(filePath) &&
            !SkillPaths.IsInReleaseRoot(filePath) &&
            SkillPaths.IsInUserRoot(filePath))
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir)) targetDir = dir;
        }

        Directory.CreateDirectory(targetDir);
        string file = Path.Combine(targetDir, $"{skill.Id}.json");

        Core.Helpers.AtomicFile.WriteAllText(file,
            JsonConvert.SerializeObject(skill, Formatting.Indented));

        skill.FilePath = file;

        // ✅ 保存后通知
        _ea.GetEvent<SkillsChangedEvent>().Publish();
        LogService.Instance.AddLog("LocalStorage", $"技能已保存: {skill.Name} → {file}", "info");
    }

    public void DeleteSkill(string id)
    {
        // 只删**生效的那一份**（工作区优先，其次个人级）——与"卸载 overlay 回落内置"同一语义：
        // 工作区有一份就删它（个人级那份会自动重新生效），没有才删个人级。
        // 两份都删会把"个人装的服务器"连带删掉，用户只想改一个工作区的设置时不该这么干。
        var candidates = new List<string>();
        if (WorkspaceSkillsDir() is { } wsDir)
            candidates.Add(Path.Combine(wsDir, $"{id}.json"));
        candidates.Add(Path.Combine(SkillPaths.UserRoot, $"{id}.json"));

        var deleted = false;
        foreach (var file in candidates)
        {
            try
            {
                if (!File.Exists(file)) continue;
                File.Delete(file);
                deleted = true;
                LogService.Instance.AddLog("LocalStorage", $"技能已删除: {id} → {file}", "info");
                break; // 只删生效的那一份
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("LocalStorage", $"技能删除失败: {id} - {ex.Message}", "error");
            }
        }

        // ✅ 删除后通知
        _ea.GetEvent<SkillsChangedEvent>().Publish();
        if (!deleted) LogService.Instance.AddLog("LocalStorage", $"技能未找到: {id}", "warning");
    }

    #endregion

    #region 文档
    // 泛型加载器
    private List<T> LoadItems<T>(FolderCategory category, string productName = null, string versionNumber = null) where T : class, new()
    {
        var result = new List<T>();
        if (CurrentWorkspace == null) return result;

        string dir = (productName != null && versionNumber != null)
            ? GetFolder(productName, versionNumber, category)
            : GetCategoryPath(category);

        if (!Directory.Exists(dir)) return result;

        foreach (var file in Directory.GetFiles(dir, "*.*"))
        {
            string ext = Path.GetExtension(file).ToLower();
            try
            {
                T obj = null;

                // 1. 处理 JSON 格式
                if (ext == ".json")
                {
                    var json = File.ReadAllText(file);
                    var settings = new JsonSerializerSettings
                    {
                        Formatting = Formatting.Indented,
                        //Converters = { new PointJsonConverter() }
                    };
                    obj = JsonConvert.DeserializeObject<T>(json, settings);
                }
                // 2. 特殊处理 Excel (保持不变)
                else if ((ext == ".xlsx" || ext == ".xls") && typeof(T) == typeof(TestCase))
                {
                    var ntc = _documentService.Value.ImportTestCaseExcel(file);
                    if (ntc != null)
                    {
                        ntc.FilePath = file;
                        ntc.Origin = DocOrigin.Import;
                        obj = ntc as T;
                    }
                }
                // 3. 新增:处理 Gherkin/文本文件 (当 T 是 ScenarioModel 时)
                else if ((ext == ".feature" || ext == ".txt" || ext == ".gherkin") && typeof(T) == typeof(ScenarioModel))
                {
                    obj = new T();
                    var scenario = obj as ScenarioModel;

                    // 读取文本内容
                    scenario.Content = File.ReadAllText(file);
                    scenario.Name = Path.GetFileNameWithoutExtension(file);
                    scenario.Origin = DocOrigin.Import;
                    scenario.FilePath = file;
                }
                // 4. 处理其他原始资产 (PDF, MD, DOCX 等)
                else if (IsRawAsset(ext))
                {
                    obj = new T();
                    typeof(T).GetProperty("Name")?.SetValue(obj, Path.GetFileName(file));

                    var originProp = typeof(T).GetProperty("Origin");
                    if (originProp != null && originProp.PropertyType.IsEnum)
                        originProp.SetValue(obj, 1); // DocOrigin.Import
                }

                // 5. 统一扫尾处理
                // 4. 统一扫尾处理
                if (obj != null)
                {
                    // 使用反射来设置,因为反射查找的是 T (具体的类),而不是接口
                    var propFilePath = typeof(T).GetProperty("FilePath");
                    if (propFilePath != null && propFilePath.CanWrite)
                    {
                        propFilePath.SetValue(obj, file);
                    }

                    // 历史流程文件可能缺 Id/Name(早期“保存”曾写出无 Id 的 JSON)
                    if (obj is FlowModel legacyFlow)
                    {
                        string stem = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrWhiteSpace(legacyFlow.Id))
                            legacyFlow.Id = string.IsNullOrWhiteSpace(stem)
                                ? Guid.NewGuid().ToString("N") : stem;
                        if (string.IsNullOrWhiteSpace(legacyFlow.Name))
                            legacyFlow.Name = string.IsNullOrWhiteSpace(stem) ? "未命名流程" : stem;
                    }

                    // 处理 TestCase 特有逻辑
                    //
                    // ★ 2026-10-29 单一真源:不再调用 InitializeStepsFromData().
                    //   testCaseSteps 数组随反序列化一起还原,就是唯一真源;
                    //   从"步骤描述 / 元数据"重建步骤是"文本 → 步骤"的猜测通道,
                    //   会产出无工具名的步骤,已整体删除.
                    //   旧格式用例(无 testCaseSteps)加载后步骤为空,
                    //   由 TestCase.ValidateStructure() 在执行前明确报"不可执行",
                    //   而不是靠猜把它变成一条看起来能跑,实际乱跑的用例.

                    result.Add(obj);
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("StorageService", $"加载文件失败: {Path.GetFileName(file)}, 错误: {ex.Message}", "error");
            }
        }
        return result;
    }

    // 判断是否为原始资产格式
    private bool IsRawAsset(string ext)
    {
        string[] supported = { ".pdf", ".md", ".docx", ".doc", ".xlsx", ".xls", ".js", ".py", ".ps1", ".bat"};
        return supported.Contains(ext);
    }

    private void SaveJson<T>(T obj, string id, FolderCategory category)
    {
        string dir = GetCategoryPath(category);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException($"未找到 {category} 的保存目录，请先选择工作空间、产品和版本");
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException($"保存 {category} 时缺少 Id");

        EnsureDir(dir);
        string file = Path.Combine(dir, $"{id}.json");

        var settings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            //Converters = { new PointJsonConverter() }
        };

        string json = JsonConvert.SerializeObject(obj, settings);

        File.WriteAllText(file, json);
    }

    private void DeleteFile(string id, FolderCategory category)
    {
        string file = Path.Combine(GetCategoryPath(category), $"{id}.json");
        if (File.Exists(file)) File.Delete(file);
    }

    // 物理写入 JSON
    private void WriteObjectToJson<T>(T obj, string fullPath)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string jsonContent = JsonConvert.SerializeObject(obj);
        File.WriteAllText(fullPath, jsonContent);
    }

    private object UnwrapJsonValue(object value)
    {
        if (value is JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: return element.GetString();
                case JsonValueKind.Number: return element.TryGetInt64(out long l) ? l : element.GetDouble();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Null: return null;
                default: return element.GetRawText();
            }
        }
        return value;
    }

    public List<TestPlanTemplate> GetTestPlanTemplates() => LoadItems<TestPlanTemplate>(FolderCategory.TestPlanTemplates);
    public List<TestCaseTemplate> GetTestCaseTemplates() => LoadItems<TestCaseTemplate>(FolderCategory.TestCaseTemplates);
    public List<TestReportTemplate> GetTestReportTemplates() => LoadItems<TestReportTemplate>(FolderCategory.TestReportTemplates);
    public List<PRDocument> GetPRDocuments() => LoadItems<PRDocument>(FolderCategory.PRDocuments);
    public List<DSDocument> GetDSDocuments() => LoadItems<DSDocument>(FolderCategory.DSDocuments);
    public List<ZenDaoStory> GetStorys() => LoadItems<ZenDaoStory>(FolderCategory.PRDocuments);
    public List<TestPlan> GetTestPlans() => LoadItems<TestPlan>(FolderCategory.TestPlans);
    public List<TestCase> GetTestCases() => LoadItems<TestCase>(FolderCategory.TestCases);
    public List<TestCase> GetRunnedTestCases() => LoadItems<TestCase>(FolderCategory.RunnedTestCases);
    public List<TestBug> GetBugs() => LoadItems<TestBug>(FolderCategory.Bugs);
    public List<TestReport> GetTestReports() => LoadItems<TestReport>(FolderCategory.TestReports);
    public List<ApiRequestModel> GetApis(string protocolType)
    {
        var list = new List<ApiRequestModel>();

        if (CurrentWorkspace == null)
        {
            return list;
        }

        FolderCategory folderCategory = protocolType switch
        {
            "http" => FolderCategory.Http,
            "mqtt" => FolderCategory.Mqtt,
            "ws" => FolderCategory.Websocket,
            _ => FolderCategory.Http
        };

        string dir = GetCategoryPath(folderCategory);

        if (string.IsNullOrEmpty(dir))
        {
            return list;
        }

        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var model = JsonConvert.DeserializeObject<ApiRequestModel>(json);
                if (model != null)
                {
                    model.FilePath = file; // 确保文件路径被记录
                    list.Add(model);
                }
            }
            catch { /* 忽略损坏的文件 */ }
        }
        return list;
    }
    public List<ScenarioModel> GetScenarios() => LoadItems<ScenarioModel>(FolderCategory.Scenarios);
    public List<FlowModel> GetFlowGraphs() => LoadItems<FlowModel>(FolderCategory.FlowGraph);
    public List<TestScript> GetTestScripts() => LoadItems<TestScript>(FolderCategory.TestScripts);
    public List<MindMap> GetMindMaps() => LoadItems<MindMap>(FolderCategory.MindMaps);

    // --- 保存逻辑
    public void SaveTestPlanTemplate(TestPlanTemplate doc) => SaveJson(doc, doc.Id, FolderCategory.TestPlanTemplates);
    public void SaveTestCaseTemplate(TestCaseTemplate doc) => SaveJson(doc, doc.Id, FolderCategory.TestCaseTemplates);
    public void SaveTestReportTemplate(TestReportTemplate doc) => SaveJson(doc, doc.Id, FolderCategory.TestReportTemplates);
    public void SavePRDocument(PRDocument doc) => SaveJson(doc, doc.Id, FolderCategory.PRDocuments);
    public void SaveZenDaoStory(ZenDaoStory zenDaoStory)
    {

        string dir = GetCategoryPath(FolderCategory.PRDocuments);

        string file = Path.Combine(dir, $"{zenDaoStory.Id}.json");

        var settings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented
        };

        string json = JsonConvert.SerializeObject(zenDaoStory, settings);

        File.WriteAllText(file, json);
    }
    public void SaveDSDocument(DSDocument doc) => SaveJson(doc, doc.Id, FolderCategory.DSDocuments);
    public void SaveTestPlan(TestPlan plan) => SaveJson(plan, plan.Id, FolderCategory.TestPlans);
    public void SaveTestCase(TestCase tc) => SaveJson(tc, tc.Id, FolderCategory.TestCases);
    public void SaveTestCaseToExcel(TestCase testCase)
    {
        if (string.IsNullOrEmpty(testCase.FilePath) || !File.Exists(testCase.FilePath))
        {
            throw new FileNotFoundException("找不到原始 Excel 文件路径。");
        }

        var excludedColumns = new List<string> { "状态", "执行结果详情", "关联Bug" };
        testCase.SyncStepsToTestCaseList();

        try
        {
            using (var workbook = new XLWorkbook(testCase.FilePath))
            {
                var worksheet = workbook.Worksheet(1);
                var firstRow = worksheet.Row(1);

                // 1. 获取表头映射
                var headerMap = new Dictionary<string, int>();
                foreach (var cell in firstRow.CellsUsed())
                {
                    headerMap[cell.Value.ToString().Trim()] = cell.Address.ColumnNumber;
                }

                if (!headerMap.ContainsKey("用例编号"))
                    throw new Exception("Excel 缺少 '用例编号' 列。");

                int idColIndex = headerMap["用例编号"];

                // --- 处理【更新】和【新增】 ---
                foreach (var item in testCase.TestCaseItemList)
                {
                    string caseId = item.Id;
                    if (string.IsNullOrEmpty(caseId))
                    {
                        // 如果新增行没 ID,自动生成一个
                        caseId = Guid.NewGuid().ToString().Substring(0, 8);
                        item.Id = caseId;
                        item.RawData["用例编号"] = caseId;
                    }

                    // 在 Excel 中找这一行
                    var targetRow = worksheet.Column(idColIndex)
                                             .CellsUsed(c => c.Value.ToString() == caseId)
                                             .FirstOrDefault()?.WorksheetRow();

                    // 如果没找到,说明是新增行,在末尾追加
                    if (targetRow == null)
                    {
                        int lastRow = worksheet.LastRowUsed().RowNumber();
                        targetRow = worksheet.Row(lastRow + 1);
                        // 填入 ID
                        targetRow.Cell(idColIndex).Value = caseId;
                    }

                    // 写回数据
                    foreach (var kvp in item.RawData)
                    {
                        if (headerMap.TryGetValue(kvp.Key, out int colIndex) && !excludedColumns.Contains(kvp.Key))
                        {
                            // ★ 修复:"元数据"列在内存里可能是 List<TestCaseStep> 对象,
                            //   旧写法 kvp.Value?.ToString() 会把类型名
                            //   "System.Collections.Generic.List`1[...]" 写进单元格,
                            //   下次导入时步骤解析静默降级,工具信息永久丢失.
                            targetRow.Cell(colIndex).Value = kvp.Value switch
                            {
                                null => "",
                                string s => s,
                                _ => JsonConvert.SerializeObject(kvp.Value)
                            };
                        }
                    }
                }

                // --- 处理【删除】 ---
                // 找出所有在 Excel 中存在但内存列表中已经不存在的 ID
                var memoryIds = testCase.TestCaseItemList.Select(i => i.Id).ToHashSet();

                // 倒着遍历 Excel 行(从最后一行到第二行),防止删除行导致索引错乱
                int lastExcelRow = worksheet.LastRowUsed().RowNumber();
                for (int r = lastExcelRow; r >= 2; r--)
                {
                    var row = worksheet.Row(r);
                    string excelId = row.Cell(idColIndex).Value.ToString();

                    if (!memoryIds.Contains(excelId))
                    {
                        row.Delete(); // 如果内存里没了,Excel 也要删掉
                    }
                }

                workbook.Save();
            }
        }
        catch (Exception ex)
        {
            throw new Exception($"保存 Excel 失败: {ex.Message}");
        }
    }
    public void SaveRunedTestCase(TestCase tc) => SaveJson(tc, tc.Id, FolderCategory.RunnedTestCases);
    public void SaveTaseCaseExecution(TestCase selectedTestCase, IEnumerable<TestCaseItem> testCaseItems, string runId)
    {
        // 2026-11-10:没有原用例 Id 就建立不了"执行结果 → 原用例"的关联,直接拒绝比存一条孤儿记录好
        if (string.IsNullOrWhiteSpace(selectedTestCase?.Id))
        {
            LogService.Instance.AddLog("StorageService",
                "保存执行结果失败：原用例 Id 为空，无法建立 SourceTestCaseId 关联", "error");
            return;
        }

        try
        {
            // 1. 创建一个新的 TestCase 实例(而不是匿名对象)
            // 这样可以确保序列化出来的 JSON 键名(TestCaseItemList)与类定义完全一致
            var resultToSave = new TestCase
            {
                Id = runId,
                Name = $"[测试结果]_{selectedTestCase.Name}_{DateTime.Now:yyMMdd_HH:mm}",
                TestCaseTemplateId = selectedTestCase.TestCaseTemplateId,
                ImportOrCreatedDate = DateTime.Now.ToString("yyMMdd_HH:mm"),
                LastModifiedDate = DateTime.Now,
                Type = selectedTestCase.Type,
                TestCaseItemList = new List<TestCaseItem>(), // 实例化列表
                SourceTestCaseId = selectedTestCase.Id, // ✅ 关键:关联原始用例
                TestPlanId = selectedTestCase.TestPlanId, // ✅ 关键:关联方案
            };

            foreach (var testCaseItem in testCaseItems)
            {
                if (testCaseItem.RawData == null) continue;

                // --- 处理字典数据 ---
                var cleanedRow = new Dictionary<string, object>();
                foreach (var kvp in testCaseItem.RawData)
                {
                    cleanedRow[kvp.Key] = UnwrapJsonValue(kvp.Value);
                }

                // 更新状态和执行详情到字典中,方便以后导出或查看
                cleanedRow["状态"] = testCaseItem.Status.ToString();

                var runSteps = testCaseItem.TestCaseSteps.Where(s => s.Status != TestStepStatus.NotRun).ToList();
                cleanedRow["执行结果详情"] = runSteps.Any()
                    ? string.Join(Environment.NewLine, runSteps.Select(s => $"{s.StepNumber}. [{s.Status}] {s.ActualResult}"))
                    : "未执行";

                // 2. 关键修复:构建完整的 TestCaseItem 对象
                // 必须把字典赋值给 RawData 属性,并保留 Id 和 Name
                //
                // ★ 2026-10-30 单一真源补齐:**必须带上 TestCaseSteps**.
                //   历史问题:这里只拷 Id/Name/Status/RawData,步骤被丢在内存里,
                //   靠加载时从 `RawData["元数据"]` 反推回来(会丢工具名/参数).
                //   元数据删除后兜底通道没了,实测 8/8 个结果文件的每条 item
                //   都是 `testCaseSteps: []` —— 步骤级证据(状态,每步实际结果,
                //   耗时,截图路径)全部永久丢失,JUnit/HTML 报告按 steps 统计
                //   体量时会得到 0 步.ParentItem 已加 Newtonsoft JsonIgnore,
                //   直接挂同一集合不会再触发自引用环.
                var newItem = new TestCaseItem
                {
                    Id = testCaseItem.Id,
                    Name = testCaseItem.Name,
                    Status = testCaseItem.Status,
                    ActualResult = testCaseItem.ActualResult,
                    ErrorMessage = testCaseItem.ErrorMessage,
                    ScreenshotPath = testCaseItem.ScreenshotPath,
                    BugId = testCaseItem.BugId,
                    TestCaseSteps = testCaseItem.TestCaseSteps
                                     ?? new System.Collections.ObjectModel.ObservableCollection<TestCaseStep>(),
                    RawData = cleanedRow // ✅ 这里的字典必须赋值给 RawData
                };

                resultToSave.TestCaseItemList.Add(newItem);
            }

            // 3. 保存整个对象
            // 直接传递 TestCase 实例,SaveJson 内部会将其序列化
            SaveJson(resultToSave, resultToSave.Id, FolderCategory.RunnedTestCases);

            LogService.Instance.AddLog("StorageService", $"测试结果已保存: {resultToSave.Name}", "notice");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService", $"测试结果保存失败: {ex.Message}", "error");
        }
    }
    public void SaveTestReport(TestReport r) => SaveJson(r, r.Id, FolderCategory.TestReports);
    public void SaveBug111(TestBug bug) => SaveJson(bug, bug.Id, FolderCategory.Bugs);
    public void SaveBug(TestBug bug)
    {
        // 显式用 bug.ProductName / bug.Version,Bug 永远存在它被发现的版本目录
        string dir = GetFolder(bug.ProductName, bug.Version, FolderCategory.Bugs);
        string filePath = Path.Combine(dir, $"{bug.Id}.json");
        File.WriteAllText(filePath, JsonConvert.SerializeObject(bug, Formatting.Indented));
    }
    public void SaveApiRequest(ApiRequestModel model)
    {
        // 根据协议决定子目录 "HTTP", "MQTT" 等
        ApiProtocol apiProtocol = model.Protocol;

        FolderCategory folderCategory = apiProtocol switch
        {
            ApiProtocol.HTTP => FolderCategory.Http,
            ApiProtocol.MQTT => FolderCategory.Mqtt,
            ApiProtocol.WebSocket => FolderCategory.Websocket,
            _ => FolderCategory.Http
        };

        string dir = GetCategoryPath(folderCategory);

        string filePath = Path.Combine(dir, $"{model.Id}.json");

        string json = JsonConvert.SerializeObject(model, Formatting.Indented);

        File.WriteAllText(filePath, json);
    }
    public void SaveScenario(ScenarioModel scenarioModel)
    {
        // 1. 如果模型已经有关联的物理路径 (FilePath)
        if (!string.IsNullOrEmpty(scenarioModel.FilePath))
        {
            string ext = Path.GetExtension(scenarioModel.FilePath).ToLower();

            // 情况 A: 如果是原始的 .feature 或 .txt
            // 我们应该只保存文本内容,以保持外部兼容性(别人用记事本也能看)
            if (ext == ".feature" || ext == ".txt")
            {
                File.WriteAllText(scenarioModel.FilePath, scenarioModel.Content);
                return;
            }

            // 情况 B: 如果原本就是 .json 数据库文件
            if (ext == ".json")
            {
                WriteObjectToJson(scenarioModel, scenarioModel.FilePath);
                return;
            }
        }

        // 2. 如果是全新创建的场景(没有 FilePath),则走默认的 ID.json 逻辑
        string dir = GetCategoryPath(FolderCategory.Scenarios);
        string newPath = Path.Combine(dir, $"{scenarioModel.Id}.json");
        WriteObjectToJson(scenarioModel, newPath);

        // 重要:保存后将新路径回填给模型,防止下次保存又创建新文件
        scenarioModel.FilePath = newPath;
    }
    public void SaveFlowGraph(FlowModel flowGraph) => SaveJson(flowGraph, flowGraph.Id, FolderCategory.FlowGraph);
    public void SaveTestScript(TestScript script) => SaveJson(script, script.Id, FolderCategory.TestScripts);
    public void SaveMindMap(MindMap mindMap) => SaveJson(mindMap, mindMap.Id, FolderCategory.MindMaps);

    // --- 删除逻辑
    public void DeleteTestPlanTemplate(string id) => DeleteFile(id, FolderCategory.TestPlanTemplates);
    public void DeleteTestCaseTemplate(string id) => DeleteFile(id, FolderCategory.TestCaseTemplates);
    public void DeleteTestReportTemplate(string id) => DeleteFile(id, FolderCategory.TestReportTemplates);
    public void DeletePromptTemplate(string id) => DeleteFile(id, FolderCategory.PromptTemplates);
    public void DeleteWordTemplate(string id) => DeleteFile(id, FolderCategory.WordTemplates);
    public void DeleteStory(int Id)
    {
        string file = Path.Combine(GetCategoryPath(FolderCategory.PRDocuments), $"{Id}.json");
        if (File.Exists(file)) File.Delete(file);
    }
    public void DeletePRDocument(string id) => DeleteFile(id, FolderCategory.PRDocuments);
    public void DeleteDSDocument(string id) => DeleteFile(id, FolderCategory.DSDocuments);
    public void DeleteTestPlan(string id) => DeleteFile(id, FolderCategory.TestPlans);
    public void DeleteTestCase(string id) => DeleteFile(id, FolderCategory.TestCases);

    /// <inheritdoc />
    public void DeleteTestCaseFile(TestCase testCase)
    {
        if (testCase == null) return;

        // ① 标准 {id}.json
        try
        {
            string dir = GetCategoryPath(FolderCategory.TestCases);
            if (!string.IsNullOrEmpty(dir))
            {
                string std = Path.Combine(dir, $"{testCase.Id}.json");
                if (File.Exists(std)) File.Delete(std);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService",
                $"按 Id 删除用例文件失败（{testCase.Id}）：{ex.Message}", "error");
        }

        // ② 导入型用例(Excel 等)文件名不是 Id,按 FilePath 兜底
        try
        {
            if (!string.IsNullOrWhiteSpace(testCase.FilePath) && File.Exists(testCase.FilePath))
                File.Delete(testCase.FilePath);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("StorageService",
                $"按路径删除用例文件失败：{testCase.FilePath} —— {ex.Message}", "error");
        }
    }
    public void DeleteRunedTestCase(string id) => DeleteFile(id, FolderCategory.RunnedTestCases);
    public void DeleteTestReport(string id) => DeleteFile(id, FolderCategory.TestReports);
    public void DeleteBug(string id) => DeleteFile(id, FolderCategory.Bugs);
    public void DeleteApiRequest(string id)
    {
        var pathList = new List<string> { GetCategoryPath(FolderCategory.Http), GetCategoryPath(FolderCategory.Mqtt), GetCategoryPath(FolderCategory.Websocket) };

        foreach (var p in pathList)
        {
            var f = Path.Combine(p, $"{id}.json");
            if (File.Exists(f)) File.Delete(f);
        }
    }
    public void DeleteScenario(string id) => DeleteFile(id, FolderCategory.Scenarios);
    public void DeleteFlowGraph(string id) => DeleteFile(id, FolderCategory.FlowGraph);
    public void DeleteTestScript(string scriptId)
    {
        string dir = GetCategoryPath(FolderCategory.TestScripts);
        string filePath = Path.Combine(dir, $"{scriptId}.json");
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }
    public void DeleteMindMap(string id) => DeleteFile(id, FolderCategory.MindMaps);

    #endregion

    #region 附加

    public List<TestBug> GetActiveLegacyBugs(string productName, string currentVersion)
    {
        // 1. 获取该产品下所有的物理文件
        var allBugs = GetAllBugsByProduct(productName);

        // 2. 过滤:
        // - 发现版本不是当前版本
        // - 状态是 Active (未解决)
        // - 且尚未在任何版本中标记为修复
        return allBugs.Where(b =>
            b.DiscoveredInVersion != currentVersion &&
            b.Status == BugStatus.Active &&
            string.IsNullOrEmpty(b.FixedInVersion)
        ).ToList();
    }

    /// <summary>
    /// 获取某产品所有版本的 Bug(跨版本查询的基础方法)
    /// </summary>
    public List<TestBug> GetAllBugsByProduct(string productName)
    {
        var result = new List<TestBug>();

        string productRoot = Path.Combine(WorkspaceRoot, productName);
        if (!Directory.Exists(productRoot)) return result;

        // 遍历该产品下所有版本文件夹
        foreach (var versionDir in Directory.GetDirectories(productRoot))
        {
            string bugsDir = Path.Combine(versionDir, "Bugs");
            if (!Directory.Exists(bugsDir)) continue;

            foreach (var file in Directory.GetFiles(bugsDir, "*.json"))
            {
                try
                {
                    var bug = JsonConvert.DeserializeObject<TestBug>(File.ReadAllText(file));
                    if (bug != null) result.Add(bug);
                }
                catch { }
            }
        }
        return result;
    }

    /// <summary>
    /// 获取上一版本遗留到当前版本的未修复 Bug(用于版本开始时的"遗留问题导入")
    /// </summary>
    public List<TestBug> GetCarriedOverBugs(string productName, string currentVersion)
    {
        return GetAllBugsByProduct(productName)
            .Where(b => b.Version != currentVersion              // 不是当前版本发现的
                     && b.Status == BugStatus.Active             // 还没修复
                     && string.IsNullOrEmpty(b.FixedInVersion))  // 没有在任何版本被修复
            .OrderBy(b => b.DiscoveredInVersion)
            .ThenBy(b => b.ImportOrCreatedDate)
            .ToList();
    }

    /// <summary>
    /// 获取某个版本"解决的遗留问题"(本版本修复了之前版本发现的 Bug)
    /// </summary>
    public List<TestBug> GetFixedLegacyBugs(string productName, string fixedInVersion)
    {
        return GetAllBugsByProduct(productName)
            .Where(b => b.FixedInVersion == fixedInVersion       // 在这个版本修复
                     && b.DiscoveredInVersion != fixedInVersion) // 但不是这个版本发现的(跨版本)
            .ToList();
    }

    /// <summary>
    /// 更新 Bug 状态(修复时调用,跨版本修改原始文件)
    /// </summary>
    public void ResolveBug(string bugId, string productName, string discoveredInVersion,
        string fixedInVersion, string fixedInRunId, string closeRemark = "")
    {
        // Bug 存在它被发现的那个版本的文件夹里
        string dir = GetFolder(productName, discoveredInVersion, FolderCategory.Bugs);
        string file = Path.Combine(dir, $"{bugId}.json");

        if (!File.Exists(file))
        {
            LogService.Instance.AddLog("StorageService", $"ResolveBug: 找不到 Bug 文件 {bugId}", "warning");
            return;
        }

        var bug = JsonConvert.DeserializeObject<TestBug>(File.ReadAllText(file));
        if (bug == null) return;

        bug.Status = BugStatus.Resolved;
        bug.FixedInVersion = fixedInVersion;
        bug.FixedInRunId = fixedInRunId;
        bug.CloseRemark = closeRemark;
        bug.LastModifiedDate = DateTime.Now;

        bug.History.Add(new BugHistoryItem
        {
            Index = bug.History.Count + 1,
            Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            User = "测试工程师",
            Action = $"在 {fixedInVersion} 中标记为已修复"
        });

        File.WriteAllText(file, JsonConvert.SerializeObject(bug, Formatting.Indented));
        LogService.Instance.AddLog("StorageService", $"Bug {bugId} 已标记为在 {fixedInVersion} 修复", "success");
    }

    // 1. 获取某个计划下的所有用例
    public List<TestCase> GetTestCasesByPlan(TestPlan plan)
    {
        var allCases = GetTestCases();
        return allCases.Where(tc => tc.TestPlanId == plan.Id).ToList();
    }

    // 2. 获取某个用例关联的所有 Bug
    public List<TestBug> GetBugsByTestCase(string testCaseId)
    {
        var allBugs = GetAll<TestBug>(FolderCategory.Bugs);
        return allBugs.Where(b => b.TestCaseId == testCaseId).ToList();
    }

    // 3. 获取某个报告产生的所有 Bug
    public List<TestBug> GetBugsByReport(string reportId)
    {
        var allBugs = GetAll<TestBug>(FolderCategory.Bugs);
        return allBugs.Where(b => b.TestReportId == reportId).ToList();
    }

    public List<TestBug> GetBugsByPlan(string planId)
    {
        return GetAll<TestBug>(FolderCategory.Bugs)
               .Where(b => b.TestPlanId == planId)
               .ToList();
    }

    public void OpenFolderInExplorer(string folderPath)
    {
        if (Directory.Exists(folderPath))
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = folderPath, UseShellExecute = true });
    }

    public bool ClearFolderCategory(FolderCategory folderCategory)
    {

        if (!Directory.Exists(GetCategoryPath(folderCategory)))
        {
            LogService.Instance.AddLog("StorageService", $@"{folderCategory}目录不存在", "warning");
            return false;
        }

        // 获取目录下所有的 .json 文件
        var files = Directory.GetFiles(GetCategoryPath(folderCategory), "*.*");

        foreach (var file in files)
        {
            try
            {
                File.Delete(file);

            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("StorageService", $@"清空异常：{ex.Message}", "error");
                return false;
            }
        }
        return true;
    }

    public List<TestBug> GetBugsByTestCaseId(string testCaseId)
    {

        string dir = GetCategoryPath(FolderCategory.Bugs);

        var allBugs = new List<TestBug>();

        if (!Directory.Exists(dir)) return allBugs;

        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            var bug = JsonConvert.DeserializeObject<TestBug>(File.ReadAllText(file));
            if (bug.TestCaseId == testCaseId) allBugs.Add(bug);
        }
        return allBugs;
    }

    /// <summary>
    /// 通用的单条数据获取方法
    /// </summary>
    /// <typeparam name="T">实体类型</typeparam>
    /// <param name="id">实体ID</param>
    /// <param name="category">所属文件夹分类</param>
    public T GetById<T>(string id, FolderCategory category) where T : class
    {
        // 1. 直接定位文件路径(效率最高,不需要先 GetAll)
        string dir = GetCategoryPath(category);
        string filePath = Path.Combine(dir, $"{id}.json");

        if (!File.Exists(filePath)) return null;

        try
        {
            // 2. 读取并反序列化
            string json = File.ReadAllText(filePath);

            // 这里会自动使用你配置在 App.xaml.cs 里的默认设置
            return JsonConvert.DeserializeObject<T>(json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"读取失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 通用的获取全量数据方法
    /// </summary>
    public List<T> GetAll<T>(FolderCategory category) where T : class
    {
        string dir = GetCategoryPath(category);
        var list = new List<T>();

        if (!Directory.Exists(dir)) return list;

        var files = Directory.GetFiles(dir, "*.json");
        foreach (var file in files)
        {
            string json = File.ReadAllText(file);
            var obj = JsonConvert.DeserializeObject<T>(json);
            if (obj != null) list.Add(obj);
        }
        return list;
    }

    public List<TestPlan> GetTestPlans(string productName = null, string version = null)
    => LoadItems<TestPlan>(FolderCategory.TestPlans, productName, version);

    public List<TestCase> GetTestCases(string productName = null, string version = null)
        => LoadItems<TestCase>(FolderCategory.TestCases, productName, version);

    public List<TestCase> GetRunnedTestCases(string productName = null, string version = null)
        => LoadItems<TestCase>(FolderCategory.RunnedTestCases, productName, version);

    public List<TestReport> GetTestReports(string productName = null, string version = null)
        => LoadItems<TestReport>(FolderCategory.TestReports, productName, version);

    public List<T> GetAll<T>(FolderCategory category, string productName, string version) where T : class
    {
        string dir = GetFolder(productName, version, category);
        var list = new List<T>();
        if (!Directory.Exists(dir)) return list;
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            var obj = JsonConvert.DeserializeObject<T>(File.ReadAllText(file));
            if (obj != null) list.Add(obj);
        }
        return list;
    }

    // 辅助:导出为物理代码文件(如 .py)
    public string ExportTestScript(TestScript script)
    {
        string exportDir = Path.Combine(GetCategoryPath(FolderCategory.TestScripts), "Exported");
        if (!Directory.Exists(exportDir)) Directory.CreateDirectory(exportDir);

        string fileName = $"{script.Name}{script.Extension}";
        string fullPath = Path.Combine(exportDir, fileName);

        File.WriteAllText(fullPath, script.Content);
        return fullPath;
    }

    #endregion

    #region 需求分析

    /// <summary>
    /// 读取本地所有分析记录
    /// </summary>
    public  Dictionary<int, StoryAnalysisRecord> LoadAll()
    {
        lock (_lock)
        {
            if (!File.Exists(StoryCacheFile)) return new Dictionary<int, StoryAnalysisRecord>();

            try
            {
                var json = File.ReadAllText(StoryCacheFile);
                return JsonConvert.DeserializeObject<Dictionary<int, StoryAnalysisRecord>>(json)
                       ?? new Dictionary<int, StoryAnalysisRecord>();
            }
            catch
            {
                return new Dictionary<int, StoryAnalysisRecord>();
            }
        }
    }

    /// <summary>
    /// 仅获取 AI 分析缓存
    /// </summary>
    public  string GetAiAnalysis(int storyId)
    {
        var records = LoadAll();
        return records.TryGetValue(storyId, out var record) ? record.AiAnalysis : string.Empty;
    }

    /// <summary>
    /// 保存或更新 AI 分析结果
    /// </summary>
    public  void SaveAiAnalysis(int storyId, string title, string aiContent, string templateName = "默认模板")
    {
        lock (_lock)
        {
            var dict = LoadAll();
            if (!dict.TryGetValue(storyId, out var record))
            {
                record = new StoryAnalysisRecord { StoryId = storyId };
                dict[storyId] = record;
            }

            record.Title = title;
            record.AiAnalysis = aiContent;
            record.AnalyzedTime = DateTime.Now;
            record.TemplateUsed = templateName;

            var json = JsonConvert.SerializeObject(dict, Formatting.Indented);
            File.WriteAllText(StoryCacheFile, json);
        }
    }

    /// <summary>
    /// 保存或更新 Word 导入分析结果
    /// </summary>
    public  void SaveImportedAnalysis(int storyId, string title, string importedContent)
    {
        if (string.IsNullOrWhiteSpace(importedContent)) return;

        lock (_lock)
        {
            var dict = LoadAll();
            if (!dict.TryGetValue(storyId, out var record))
            {
                record = new StoryAnalysisRecord { StoryId = storyId };
                dict[storyId] = record;
            }

            record.Title = title;
            record.ImportedAnalysis = importedContent;

            var json = JsonConvert.SerializeObject(dict, Formatting.Indented);
            File.WriteAllText(StoryCacheFile, json);
        }
    }

    #endregion
}
