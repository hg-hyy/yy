// ─────────────────────────────────────────────────────────────────────────────
// WorkspaceAgentsTemplate —— 新建工作区时播种的那份 AGENTS.md（2026-11-15）
//
// 与 pi / dsh 的 AGENTS.md 同一用途：把"这个仓库/工作区的规矩"写给模型看。
// 区别在于**我们的文件由产品生成**，所以：
//   · **缺失即补**（2026-11-15 改）：创建新工作区与切换工作区都会检查，
//     没有就写一份默认的。与 `SeedDefaultTemplates` 同一套语义：只补缺失、绝不覆盖；
//   · 但"删了又长回来"必须留出口：① 不想要这个工作区的规则，就把文件**清空**
//     （空文件 = 本目录不加规则，发现逻辑不会再往下找 CLAUDE.md）；
//     ② 想全局关掉播种，`logs/agents-md.txt` 写 `seed=off`；
//   · 内容只写**通用的、可判定对错**的规则，不写某个产品的具体情况（那属于工作区自己填）。
//
// ★ 别把具体业务写进这里：模板要能服务所有工作区，具体规则让用户在工作区里加。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Helpers;
using Core.Services;
using System;
using System.IO;
using System.Text;

namespace Core.Services;

public static class WorkspaceAgentsTemplate
{
    /// <summary>播种的文件名。发现逻辑认的就是这个名字（另接受 AGENTS.override.md / CLAUDE.md）。</summary>
    public const string FileName = "AGENTS.md";

    private static bool? _seedEnabled;

    /// <summary>是否允许播种（<c>logs/agents-md.txt</c> 里 <c>seed=off</c> 可关）。</summary>
    public static bool SeedingEnabled
    {
        get { EnsureSeedFlag(); return _seedEnabled != false; }
    }

    internal static void SetSeedingEnabledForTests(bool enabled) => _seedEnabled = enabled;

    private static void EnsureSeedFlag()
    {
        if (_seedEnabled.HasValue) return;
        _seedEnabled = true;

        try
        {
            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "agents-md.txt");
            if (!File.Exists(path)) return;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (!line[..eq].Trim().Equals("seed", StringComparison.OrdinalIgnoreCase)) continue;

                var v = line[(eq + 1)..].Trim();
                _seedEnabled = !v.Equals("off", StringComparison.OrdinalIgnoreCase)
                               && !v.Equals("false", StringComparison.OrdinalIgnoreCase)
                               && v != "0";
            }
        }
        catch { /* 配置读不到就按允许播种 */ }
    }

    /// <summary>
    /// 在工作区根播种模板。**已存在则一个字都不动**（用户可能改过），返回 null。
    /// </summary>
    /// <remarks><c>seed=off</c> 时整体不生效，同样返回 null。</remarks>
    /// <returns>实际写入的路径；已存在返回 null。</returns>
    public static string? EnsureCreated(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return null;
        if (!SeedingEnabled) return null;

        try
        {
            var path = Path.Combine(workspaceRoot, FileName);
            if (File.Exists(path)) return null;

            Directory.CreateDirectory(workspaceRoot);
            // 不带 BOM：这份文件会被拼进提示词，BOM 会变成模型看到的一个隐形字符
            File.WriteAllText(path, Content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return path;
        }
        catch
        {
            // 播种失败不该挡住新建工作区（用户仍可手动创建）
            return null;
        }
    }

    /// <summary>
    /// 初始内容。刻意短（~1.5KB）：长模板没人读也没人改，
    /// 而每一行都会随每次请求计入 token。
    /// </summary>
    public const string Content = """
# 工作区说明（自动生成，可自由修改）

本工作区按「产品 → 版本 → 分类目录」组织测试资产：

```
<产品名>/<版本号>/<分类目录>/<文件>
```

分类目录通常包括：`TestPlans` `TestCases` `TestScripts` `TestReports` `Scenarios`
`Bugs` `FlowGraph` `MindMaps` `Api` `Logs` `Screenshots` 等。
模型不判断"当前是哪个产品/版本"，以用户说的为准；不确定就问。

## 路径约定

- 所有工具里的路径**一律相对工作区**（例如 `应用开发平台/V3.0/TestCases`），不要传绝对路径。
- 不确定工作区根在哪，就把路径参数**留空**——留空就是工作区根。
- 工具报「目录不存在」时会回你工作区根，照它给的起点传相对路径，**不要自己拼绝对路径**。

## 取数与统计：一次算完，不要逐目录重扫

- 需要"有多少 / 多大 / 怎么分布"时，**写一段脚本一次算完**再回报。不要按目录逐个调用
  `RunShellCommand` / `RunPythonSandbox` 反复扫。
- 工具输出超过上限会被剪枝，只保留首尾，并在结果里给一个 locator 文件路径。
  **按 locator 去读全文，不要原样重跑同一条命令**——重跑拿到的还是被剪过的同样内容，
  只会多花一轮 token。
- 列表类结果默认**只回报统计**（路径、数量、总字节、少量代表项）；需要明细时再针对某个目录二次读取。
- 数字必须来自本次实际遍历，不要估算，也不要沿用上一轮的数字。

## 工具选择

| 要做的事 | 用哪个 |
|---|---|
| 看某个分类目录下有什么 | `ListDirectory`（只覆盖当前产品/版本，不递归） |
| 跨产品/跨版本盘点、按扩展名统计 | `RunPythonSandbox`（一次脚本出全部统计） |
| 读单个文件 | `ReadFile`（大文件用 offset/limit 分段） |
| 找文件名或内容 | `GlobalSearch`（先只搜文件名缩小范围） |

## 写文件

- 资产写到对应分类目录，不要写到产品根或工作区根。
- 结构化资产用 `WriteJsonFile`，其余文本用 `CreateFile`。
- **改已有文件用 `EditFile`**（oldText 必须唯一匹配；多处命中会拒绝并报行号），不要整文件覆盖。
- 覆盖已有文件前先读一遍确认（同名不同版本很常见）。

## 汇报

- 结论里的数量要能被复算：说明口径（含不含子目录、含不含空目录）。
- 引用之前轮次的统计/结论时，**注明数据时间**（如「按 13:02 的盘点」）；数据可能已过期，
  用户要最新值就重新取数。不要用「已覆盖」「已失效」这类说法——那会让用户以为出了故障。
- 不要把本文件的内容复述给用户。
""";
}
