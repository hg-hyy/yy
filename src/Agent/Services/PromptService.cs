using Core.Enums;
using Core.Interfaces;
using Core.Services;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Services;

public class PromptSection
{
    public string Title { get; set; }
    public string Content { get; set; }
    public List<string> Keywords { get; set; } = new();
}


public class PromptService : IPromptService
{
    private readonly IStorageService _storageService;

    // 使用字典管理路径和缓存，减少大量的 switch-case
    private readonly Dictionary<string, string> _paths = new();
    private readonly Dictionary<string, string> _cache = new();

    // ★★★ 2026-11-15（P3）：每个提示词文件"上次读进来时"的磁盘指纹（mtime + 长度）。
    //   老实现只在 `!File.Exists` 时重读 ⇒ 用户直接用记事本 / VSCode 改
    //   `<工作区>/Prompts/prompt_role.txt` 保存后，进程内还是旧文本，必须重启 WorkBuddy 才生效。
    //   这是调 SOP 时最高频的踩坑（改完以为没效果，其实是没重读）。
    //   ★ 指纹取 mtime **+ 长度**两件：部分文件系统 mtime 粒度到秒，同秒内改一次会漏判；
    //     长度相同只是让漏判概率再降一档，不做内容哈希 —— GetPrompt 是热路径，不读全文比对。
    private readonly Dictionary<string, (DateTime Stamp, long Length)> _fileStamps = new();
    // 只保护上面两个字典的 check-then-reload 临界区（原来完全无锁）。
    private readonly object _gate = new();

    public PromptService(IStorageService storageService)
    {
        _storageService = storageService;
        InitPaths();
        ReloadPrompt();
    }

    private void InitPaths()
    {
        if (_storageService.CurrentWorkspace == null)
        {
            return;
        }
        var dir = _storageService.GetFolder(null, null, FolderCategory.PromptTemplates);
        // 统一 key 名，建议内部统一使用小写
        _paths["role"] = Path.Combine(dir, "prompt_role.txt");
        // ★ 2026-10-23：自控模式 SOP（ChatMode.Control 时由 RebuildAgent 取用）
        _paths["control"] = Path.Combine(dir, "prompt_control.txt");
        // ★ 2026-11-01：聊天模式 SOP（ChatMode.Chat 时由 RebuildAgent 取用）
        _paths["chat"] = Path.Combine(dir, "prompt_chat.txt");
        _paths["execution"] = Path.Combine(dir, "prompt_execution.txt");
        _paths["generation"] = Path.Combine(dir, "prompt_generation.txt");
        _paths["enhance"] = Path.Combine(dir, "prompt_enhance.txt");
        _paths["postrule"] = Path.Combine(dir, "prompt_postrule.txt");
        _paths["systemarch"] = Path.Combine(dir, "prompt_systemarch.txt");
    }

    public string GetPrompt(string type, string subTask = null)
    {
        type = type.ToLower();
        if (!_paths.ContainsKey(type)) return "";

        string fullPrompt;
        lock (_gate)
        {
            // ★ P3：文件被删 **或** 被外部改过 ⇒ 重读。两条分支合并成同一个判据，
            //   免得以后只改一边（历史上就是漏了"被改过"这一半）。
            if (!File.Exists(_paths[type]) || IsFileChangedOutside(type))
            {
                bool existed = File.Exists(_paths[type]);
                _cache[type] = LoadOrCreatePrompt(type);
                if (existed)
                {
                    LogService.Instance.AddLog("PromptService", $"[{type}] 提示词文件已被外部修改，已重新加载", "alert");
                }
            }

            fullPrompt = _cache.TryGetValue(type, out var cached) ? cached : "";
        }

        if (string.IsNullOrEmpty(subTask) || type != "generation")
            return fullPrompt;

        return ExtractSubTask(fullPrompt, subTask);
    }

    /// <summary>
    /// ★ P3：磁盘指纹与上次读进来时不一致 ⇒ 文件被外部改过。
    /// <para>没有指纹记录（首次调用 / 从没读过）时判 true，走一次重读，把指纹建起来。</para>
    /// <para>抛异常一律当"没变" —— 提示词读不到属于可降级故障，不该把 GetPrompt 打断。</para>
    /// </summary>
    private bool IsFileChangedOutside(string type)
    {
        if (!_fileStamps.TryGetValue(type, out var known)) return true;

        try
        {
            var info = new FileInfo(_paths[type]);
            if (!info.Exists) return true;
            return info.LastWriteTimeUtc != known.Stamp || info.Length != known.Length;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>★ P3：把当前磁盘指纹记下来（读 / 写之后都要调，否则下一次 GetPrompt 会白重读一遍）。</summary>
    private void RecordFileStamp(string type)
    {
        try
        {
            var info = new FileInfo(_paths[type]);
            _fileStamps[type] = info.Exists
                ? (info.LastWriteTimeUtc, info.Length)
                : (DateTime.MinValue, -1L);
        }
        catch
        {
            _fileStamps.Remove(type);
        }
    }

    public void ResetAll()
    {
        // 遍历你定义的路径字典
        foreach (var type in _paths.Keys)
        {
            ResetToDefault(type);
        }
    }

    public void ResetToDefault(string type)
    {
        type = type.ToLower();
        if (!_paths.ContainsKey(type)) return;

        // ★ 2026-11-16（二次深挖）：写路径也必须进同一把锁。
        //   `Dictionary` 不是线程安全的：UI 线程改提示词（ResetToDefault / UpdatePrompt）
        //   与后台 Agent 线程读（GetPrompt）交错时，可能读到撕裂的桶链（极端情况死循环）或
        //   让"刚写进去的内容立刻被下一次 GetPrompt 覆盖成旧值"。锁只圈住字典与文件写法，
        //   不加到日志回调上（日志本身有队列，且不该在锁里调外部代码）。
        lock (_gate)
        {
            // 强制从资源读取并覆盖
            var defaultContent = ReadPromptFromResource(type);
            File.WriteAllText(_paths[type], defaultContent, Encoding.UTF8);
            _cache[type] = defaultContent;
            RecordFileStamp(type);   // ★ P3
        }

        LogService.Instance.AddLog("PromptService", $"[{type}] 已重置为默认值", "success");
    }

    public void UpdatePrompt(string type, string newContent)
    {
        type = type.ToLower();
        if (string.IsNullOrEmpty(newContent) || !_paths.ContainsKey(type)) return;

        lock (_gate)
        {
            File.WriteAllText(_paths[type], newContent, Encoding.UTF8);
            _cache[type] = newContent;
            RecordFileStamp(type);   // ★ P3：自己写的这一版就是最新版，别让下一次 GetPrompt 再重读
        }

        LogService.Instance.AddLog("PromptService", $"[{type}] 提示词已更新", "success");
    }

    public void ReloadPrompt()
    {
        // ★ 同上：整轮重载要么全进锁（GetPrompt 只看得到"全旧"或"全新"），
        //   要么就可能让并发调用读到"一半新一半旧"的提示词组合。
        lock (_gate)
        {
            foreach (var key in _paths.Keys)
            {
                _cache[key] = LoadOrCreatePrompt(key);
            }
        }
        LogService.Instance.AddLog("PromptService", "提示词同步完成", "alert");
    }

    public string LoadOrCreatePrompt(string type)
    {
        type = type.ToLower();
        string path = _paths[type];

        if (File.Exists(path))
        {
            string content = File.ReadAllText(path, Encoding.UTF8);
            if (!string.IsNullOrWhiteSpace(content))
            {
                RecordFileStamp(type);   // ★ P3：记住"读到的是哪一版"，否则下次 GetPrompt 会白重读
                return content;
            }
        }

        // 文件不存在或为空，从资源加载
        var defaultContent = ReadPromptFromResource(type);
        try
        {
            File.WriteAllText(path, defaultContent, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("PromptService", $"写入文件失败: {ex.Message}", "error");
        }
        RecordFileStamp(type);
        return defaultContent;
    }

    private string ReadPromptFromResource(string type)
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            // 确保资源名称与您的项目结构匹配
            string resourceName = $"Agent.Resources.Prompts.{type}.md";

            using Stream stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null) return $"Error: Resource {resourceName} not found.";

            using StreamReader reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch
        {
            return "Basic Prompt Content";
        }
    }

    private string ExtractSubTask(string task, string subTask)
    {
        if (string.IsNullOrEmpty(task)) return "";
        string tag = $"# [TASK_{subTask.ToUpper()}]";
        int startIndex = task.IndexOf(tag);
        if (startIndex == -1) return task;

        int nextIndex = task.IndexOf("# [TASK_", startIndex + tag.Length);

        // 修正 header 提取逻辑，防止 IndexOf 返回 -1 导致异常
        int headerEnd = task.IndexOf("# [TASK_");
        string header = headerEnd > 0 ? task.Substring(0, headerEnd) : "";

        string taskBody = nextIndex == -1
            ? task.Substring(startIndex)
            : task.Substring(startIndex, nextIndex - startIndex);

        return header + "\n" + taskBody;
    }


    // 解析 Markdown，将其拆分为基础头部和多个 SOP 段落
    public (string BaseHeader, List<PromptSection> Sections) ParseSopPrompt(string type)
    {
        string fullContent = GetPrompt(type);
        if (string.IsNullOrEmpty(fullContent)) return ("", new());

        var sections = new List<PromptSection>();
        // 按照 ### 标题进行分割
        var parts = Regex.Split(fullContent, @"(?=### )");

        // 第一部分通常是 ## 【环境上下文】 等基础信息
        string baseHeader = parts[0];

        for (int i = 1; i < parts.Length; i++)
        {
            var sectionText = parts[i];
            var match = Regex.Match(sectionText, @"### (?:【)?(.*?)(?:】)?\s*\n([\s\S]*)");
            if (match.Success)
            {
                var title = match.Groups[1].Value.Trim();
                var content = match.Groups[2].Value.Trim();

                sections.Add(new PromptSection
                {
                    Title = title,
                    Content = sectionText, // 保留完整内容（含标题）
                    Keywords = ExtractKeywordsFromTitle(title)
                });
            }
        }

        return (baseHeader, sections);
    }

    private List<string> ExtractKeywordsFromTitle(string title)
    {
        // 简单的关键词提取逻辑：根据标题猜测关键词
        // 例如 "测试资源读写" -> ["资源", "读", "写", "文件"]
        var keywords = new List<string> { title };
        if (title.Contains("执行")) keywords.AddRange(new[] { "运行", "执行" });
        if (title.Contains("生成")) keywords.AddRange(new[] { "创建", "生成", });
        if (title.Contains("读写") || title.Contains("文件")) keywords.AddRange(new[] { "查看", "读取", "内容", "文件" });
        if (title.Contains("运维") || title.Contains("主机")) keywords.AddRange(new[] { "远程", "ssh", "cmd", "命令" });
        if (title.Contains("定时")) keywords.AddRange(new[] { "每天", "几点", "提醒", "预约" });
        return keywords;
    }
}