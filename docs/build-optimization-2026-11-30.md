# 构建提速改造（P1）与薄模块合并试点（P2）

> 依据：`docs/plans/优化.md` §3（项目图）、§4（构建目标）、§7（P1/P2）、§9（风险与回退）。
> 日期：2026-11-30。同机、同盘、同 NuGet 缓存、`-m:1 --no-restore`。

## 1. 结论

| 指标 | 改造前 | 改造后 | 说明 |
|---|---|---|---|
| 无改动产品构建（墙钟） | 24.8 / 31.2 / 41.2 s | **11.3 / 11.4 / 11.6 / 11.8 / 12.3 s**（中位 11.6 s） | 抽样 3~5 次，取中位数；单次波动 ±4 s 属本机常态 |
| `Copy` 任务累计 | 5480 ms / 62 次 | **163 ms / 55 次** | 差距来源：不再复制后再删除 |
| `RemoveDir` 累计 | 1607 ms / 8 次 | **< 20 ms** | `TrimNonWindowsRuntimeAssets` 无事可做 |
| 项目数 | 16 | **16**（P2 试点后回退，见 §6） | |
| 输出文件清单 | 2858 项 | **2856 项** | 少 2 项：`runtimes/win-{x86,arm64}/native/WebView2Loader.dll`（x64 进程用不到） |

**一句话归因**：无改动构建里最贵的一直不是「编译」，而是**每个引用 Playwright / 原生库的项目都在复制几百 MB 随后被删除**。先证明这一点（§3），再从源头掐掉，比给 12 个复制目标加 stamp 门控有效得多。

## 2. P1-1 删除冗余 `ProjectReference`（22 条边）

按 `docs/plans/优化.md` §3.3 的候选表逐组删除，**每组后编译**，最终 22 条边全部移除：

| 项目 | 删除的直接引用 |
|---|---|
| Tools | Core |
| Agent | Core、Shared |
| AgentHost | Core、Shared、Tools |
| ChatModule / EditorModule / SoSModule | Core、Shared |
| ElectricalModule | Core |
| DeployModule / LogModule / SecurityModule | Core、Shared |
| MindModule / TestModule | Core、Shared、Tools |
| TestStudio | Agent、Core、Log、Shared、Tools |
| StudioTest | 除 TestStudio 外的全部 6 条 |

### ★★★ 踩到的坑：改完 `ProjectReference` 必须 `dotnet restore`

第一轮删完直接 `dotnet build --no-restore`，`Tools` 报了 1692 个 `CS0246 未能找到类型或命名空间名"Core"`。

不是"传递引用不生效"，而是 **`--no-restore` 用了旧的 `project.assets.json`**：
SDK 的 `IncludeTransitiveProjectReferences`（`Microsoft.PackageDependencyResolution.targets:489`）把
`@(_TransitiveProjectReferences)` 加回 `ProjectReference`，而这份清单**来自 assets 文件**。
旧的 assets 里 Core 仍是 Tools 的**直接**依赖 ⇒ 不会进"传递"清单；csproj 里的直接引用又被删了
⇒ 两头落空。`dotnet restore` 之后同一条命令 0 错误。

> 判据：删引用后 `error CS0246 命名空间不存在` ∧ 该程序集在 `_ResolvedProjectReferencePaths` 里出现过
> ⇒ 先 restore，再谈"传递闭包不成立"。反过来，**若 restore 后仍报错，才是真的不能删**。

## 3. P1-2/4/5 平台资产：不再"复制完再删"

### 3.1 根因一：`PlaywrightPlatform` 落进 fallback 分支

`Microsoft.Playwright.targets` 的取值顺序是
`%(RuntimePack.RuntimeIdentifier)` → `$(RuntimeIdentifier)` → `$(RuntimeIdentifiers)` → 平台推断。
本项目前两类都非空且是**多个** RID，identity 不等于单个 `win` ⇒ 命中最后那条
"identity 不认识就复制全部"的 fallback —— `.playwright\node\` 下五个平台（每个约 118 MB）全被当
`Content` 复制。7 个项目各复制 4 个外来平台目录 = **约 3.3 GB 写入 + 3.3 GB 删除**，每次构建。

修法：新建 `src/Directory.Build.props`，显式
`<PlaywrightPlatform Condition="'$(PlaywrightPlatform)' == ''">win</PlaywrightPlatform>`。

### 3.2 根因二：`runtimes/` 还有第二条复制路径

`ReferenceCopyLocalPaths` 上的过滤器早就有，但对 **`Content` + `CopyToOutputDirectory`** 形式的原生库
（SkiaSharp / SQLitePCLRaw / librdkafka / libgit2 / WebView2Loader）完全失效 —— 那些走
`_CopyOutOfDateSourceItemsToOutputDirectory`。实测 TestStudio 输出有 **33 个平台目录、235 个文件**，
过滤器只拦住 22 个。

修法：`src/Directory.Build.targets` 新增 `DropForeignRuntimeContent`，在 `AssignTargetPaths` **之前**
把 `Content`/`None` 里 `runtimes\<非 win>\...` 的项摘掉（`AssignTargetPaths` 之后就只能删文件了）。
同时把两处判据从"点名 win-x86/arm64/arm"改成**白名单 `\runtimes\win\` / `\runtimes\win-x64\`**，
并做路径分隔符归一（`.Replace('/','\')` —— deps 里的路径是正斜杠，旧写法整条失配）。

`TrimNonWindowsRuntimeAssets` 保留作兜底（publish 走 `ResolvedFileToPublish`），白名单同步收紧到
`win` / `win-x64`。

### 3.3 输出核对（不是"能编译"就算过）

`find` 全量对比改造前后的产品输出（`TestStudio/` + `wwwroot/` + `.playwright/` + `runtimes/`）：
2858 → 2856 行，唯一差异是两张 x86/arm64 的 `WebView2Loader.dll`。**没有任何应当存在的资产消失。**

## 4. P1-7 构建警告清零

| 警告 | 判定 | 处理 |
|---|---|---|
| `RunBudgetGuard.SharedCounters.SourceHinted` 未赋值 | 不是死字段，是**漏实现**：注释写着"只提示一次，避免每条结果都刷一遍"，实际每次超预算都重复同一段长文案 | 用 `Interlocked.CompareExchange` 实现"只有第一个超预算的调用拿到完整提示"，后续给短提示 |
| `AgentWebHost._contextSeq` 未使用 | 真死字段：序号用的是方法内局部变量 `contextSeq` | 删除字段（`SessionContext(int Seq, ...)` 保留） |

## 5. 顺带修掉的两处"静默失效"（`docs/plans/优化.md` §4.3 / §8.2，属 P0 正确性）

1. **`SyncSkillRuntimeToSkills`**（`src/Agent/Agent.csproj`）
   - `build\sync-runtime.mjs` 之前**不在 `Inputs`** ⇒ 只改脚本、不改被监视资源时同步不跑；
   - 之前**无条件 `Touch` stamp** ⇒ node 失败也留成功标记，之后一直跳过，日志一个字都没有；
   - 现在：脚本进 `Inputs`，`Exec` 的 `ExitCode` 出参控制 `Touch`，失败时打一条 `Warning` 且不写 stamp
     （下次自动重试）；`ContinueOnError` 保留（CI 无 node 不阻断）。
2. **`Tests/build-tests.sh`** 之前在 `dotnet build` 失败后仍 `echo done` 且返回 0。
   现在检查退出码 + 额外拦 **0 字节 `Test.exe`**（被 SIGTERM 杀掉的构建会留下它，下次运行报
   "not a valid application for this OS platform"，极易被当成环境问题查半天）。

## 6. P2 薄模块合并试点：做了，按规则回退

### 6.1 做法（已完整实施并成功编译）

`DeployModule`（9 cs + 4 xaml）与 `EditorModule`（9 cs + 5 xaml）合并为 `src/UiModules/UiModules.csproj`，
`AssemblyName=UiModules`；**namespace / 公开类型 / Prism 注册方式一个字未改**
（`moduleCatalog.AddModule<DeployModule.Deploy>()` 照旧）。16 项目 → 15，输出只剩 `UiModules.dll`，
构建 0 错误、XAML 正常编译（`/DeployModule;component/...` 那类 URI 只存在于 obj 生成代码里，
没有手写 pack URI —— 这也是可合并的前提）。

### 6.2 数据

| | 合并前（P1 完成态） | 合并后 |
|---|---|---|
| 无改动构建（4 次抽样） | 15.2 / 11.3 / 11.8 / 11.4 s | 14.5 / 12.3 / 14.8 / 10.9 s |
| 项目数 | 16 | 15 |

收益上限可以直接从目标耗时读出来：`DeployModule` 项目评估 120 ms + 项目内目标 274 ms、
`EditorModule` 评估 81 ms + 约 250 ms ≈ **0.7 s**，落在本机 ±4 s 的波动里，**测不出来**。

### 6.3 新发现：合并会连带改门禁与日志分组

- `ChatModule/tools/verify-tool-gap`、`TestModule/tools/verify-protocol-steps` 是**按源码路径**读文件的
  （`Read("src/DeployModule/Views/HostView.xaml")` 之类，共 20 余处），文件一搬就全部失效；
- `Shared/Services/LogService.cs:240` 按**路径段**（`/DeployModule/`、`/EditorModule/`）给日志归类，
  合并后堆栈里只剩 `UiModules`，等于把两个模块的日志分组抹平。

### 6.4 结论与回退

按 `docs/plans/优化.md` §7 P2 的试点规则（**总收益小于 2–3 秒就回退**）：收益 ≈ 0.7 s 上限、不可测，
连带成本是"改门禁 + 改日志分组"，**回退**，保留两个独立边界。已完整回退并复验：

```
BUILD=0；输出恢复为 DeployModule.dll + EditorModule.dll，无 UiModules.dll 残留；
18 cs + 9 xaml 文件全部归位（逐个核对）。
```

若以后项目图继续膨胀、确实要合并，顺序应是：先改掉那两处"按路径耦合"（门禁改成按类型/内容断言、
`LogService` 改成按命名空间前缀分类），再动手搬文件。

## 7. P1 里明确没做的三件事（以及为什么）

| 项 | 结论 |
|---|---|
| 给 12 个自定义复制目标加 stamp 门控 | 实测这些目标合计 **约 70 ms**（`CopyWwwRootToOutput` 45 ms 最大），而 stamp 放 obj 后 `IncrementalClean` 会把"本次未登记"的 stamp 当孤儿删掉、放输出目录又会污染发布包；为 0.4% 收益引入"资产不复制"的静默风险不值。真正的门控收益已经在 §3 通过"根本不复制"拿到了 |
| 把 Agent / AgentHost / TestStudio 的重复资产复制收敛成一个 Target | 三处的目标目录、条件（`Exists(moli.exe)`）、增量语义都不同，且这套目标历史上出过"少拷一次 = 提示词整段不生效"的事故；`docs/plans/优化.md` §3.3 也写了"若实测收益很小，可保留，不必为了图漂亮而删" |
| 发布前过滤 `ResolvedFileToPublish` | 现有 publish 档位都是 `win-x64` 自包含，RID 已经限定，`TrimNonWindowsRuntimeAssets` 在 publish 侧只是兜底；真要做得配上"每个 Profile 输出文件清单对比"，属 P3 范围 |

测试与产品的构建隔离（§7 P1-6）同样未动：需要动 `BaseIntermediateOutputPath` 与 NuGet 资产，风险高于收益；目前的替代做法是 `Tests/build-tests.sh` 把 `OutDir` 指到 `C:/temp` 并串行 `-m:1`。

## 8. 验收

```
dotnet restore TestStudio.slnx --configfile src/TestModule/tools/run-sut-suite/ci/offline-nuget.config
dotnet build TestStudio.slnx -c Debug --no-restore -m:1
```

- 整解决方案构建：**0 error**；产品与全部模块项目 **0 warning**。整包另有 292 条 warning，全部来自
  `Tests/StudioTest` 的 xUnit 分析器（xUnit1013 / xUnit1051 等）与几个 `CS8601`，属历史存量，
  与本次改造无关（本次改造前就存在，未要求清零）。
- 产品 bin 程序集与源 md5 一致
- `StudioTest`：`AgentRuntimeAuditBatch2Tests` / `AgentRuntimeAuditBatch3Tests`（跑真正的 RunBudgetGuard 与 Web 宿主）全绿
- 门禁：`verify-tool-gap`、`verify-agent-discipline`、`verify-tool-approval`、`verify-context-notes` 全绿

## 9. 回退

| 改动 | 回退方式 |
|---|---|
| `src/Directory.Build.props`（PlaywrightPlatform） | 删文件，即恢复"复制全部平台再删" |
| `Directory.Build.targets` 两个过滤器 | 恢复 `DropForeignRuntimeCopyLocal` 原判据、删 `DropForeignRuntimeContent`；随后构建会重新出现 33 个平台目录（功能不受影响，只是慢） |
| 22 条 `ProjectReference` | 逐组加回（每组加回后 `dotnet restore`） |
| 两处警告修复 / 同步 stamp / build-tests.sh | 均是纯增量修正，单独回退不影响构建图 |

## 10. 附：`MSB4166 子节点过早退出` 的真实原因（13:07 那次全量失败）

**现象**：17 个项目并行构建，12 个成功；`SoSModule` 报 `MSB3026`（复制 `obj\...nuget.dgspec.json` 时"配额不足，无法完成请求的服务"），紧接着 `MSB4166 子节点"2"过早退出`。

**判据（两条独立证据，都指向内存，不指向磁盘）**

1. 失败诊断文件 `%TEMP%\MSBuildTemp*\MSBuild_pid-*.failure.txt` 里是未捕获异常：
   `System.IO.IOException` @ `System.IO.Pipes.PipeStream.Write` → `NodeEndpointOutOfProcBase.RunReadLoop`。
   即**工作节点往命名管道回传结果时写失败**，不是编译错误、不是文件锁。
2. 现场资源：物理内存 11.76 GB、**可用 0.8 GB**；提交量 **18.63~19.25 / 19.76 GB**（上限 = 物理 + 8 GB 页面文件）。
   中文"配额不足，无法完成请求的服务"是错误码 **1816 `ERROR_NOT_ENOUGH_QUOTA`**，属内存/分页池耗尽；当时磁盘还剩 10.85 GB，与本错误无关。

**为什么必然复发**：`dotnet build` 不带 `-m` 时按核数起 5~6 个 MSBuild 节点（每个 200~400 MB），12 个 WPF 项目各自再生成 `_wpftmp` 临时工程编译；本机还常驻 Edge ~2 GB、WorkBuddy ~1.6 GB。峰值直接撞提交上限。

**处理顺序（本次实测有效）**

1. `dotnet build-server shutdown`（会报 VBCSCompiler "shutdown 失败"，正常，随进程退出）；
2. 结束仍残留的 `dotnet` 进程（本次 6 个 / 850 MB，启动时间全部等于失败构建那一刻）；
3. 用**同一参数 + `-m:1`** 重跑：`dotnet build TestStudio.slnx -c Debug -m:1`。

结果：首次 782 s（17 个项目全量编译）→ 0 错误；随后增量 **113 s / 0 错误 / 292 条警告（全为 Test 项目 xUnit 分析器与可空性存量）**。中途出现一次 `MSB3061 无法删除 MindModule\obj\...\MindModule.dll（Access denied）`——该 dll 刚写完，属瞬时句柄，重试即过，与本仓库代码无关。

**`Directory.Build.rsp` 不能用来兜底（已实测证伪）**：`dotnet build` 会在最前面自动注入一个**不带值**的 `-maxcpucount`，MSBuild 合并重复开关时保留先出现的那个，响应文件里的 `-maxcpucount:1` 被直接丢弃（`-v:diag` 下的实际命令行为 `-maxcpucount -maxcpucount:4`，`:1` 出现 0 次）。要么命令行显式写 `-m:1`，要么调大页面文件（当前提交上限 19.76 GB）。

**附带发现（与本次失败无关，但会拖慢枚举）**：`src/**/obj` 下累积 **30199 个 `*_wpftmp*` 文件 / 514 MB**——WPF 每次构建用随机后缀生成临时工程，从 10 月起从未回收。不影响编译正确性；回收用 `dotnet clean` 或整体删 `obj`，不要逐文件删（本机工具沙箱逐次拦截，实测约 0.14 个/秒）。

## 11. 「全量仍要 85 秒」的第二次归因（同日 22:00 之后）

上一轮的 P1 只压掉了**无改动**构建里的"复制完再删"（31s → 11.6s）。用户随后反馈**全量编译仍要 85 秒**，于是重新测：这次先区分三种"全量"，再分解 target。

### 11.1 三种场景的实测（本机，同盘同缓存，默认并行度）

| 场景 | 命令 | 墙钟 |
|---|---|---|
| 无改动增量 | `dotnet build TestStudio.slnx -c Debug --no-restore` | **16.1 / 17.1 s**（另两次采样 10.3 / 14.1 s，波动 ±3.5 s） |
| 全量重建（默认档） | 同上 + `-t:Rebuild` | **159 s**（`-v:diag` 那次 162 s，244~431 MB 日志本身要 10 s） |
| 全量重建（快速档） | 同上 + `-t:Rebuild -p:FastDevBuild=true` | **128 s / 128 s**（两次一致） |

**先纠正一个误解**：无改动增量 16 s 里 **`CoreCompile` 累计只有 362 ms / 17 次**——即一个字节都没编译，时间全在"评估项目 + 解析引用元数据"。所以"85 秒"绝不可能来自这条路径，它只能是**源码改动触发的级联重编**或 `-t:Rebuild`。

### 11.2 全量 162 s 的 target 分解（`-v:diag` + 性能摘要，累计值含并行重叠）

| target | 累计 | 次数 | 性质 |
|---|---|---|---|
| `CleanReferencedProjects` | 555 358 ms | 17 | Rebuild 特有：先清理所有引用 |
| `_GetProjectReferenceTargetFrameworkProperties` | 380 655 ms | 29 | 每条引用调一次 MSBuild 评估下游 |
| `CoreCompile` | 243 814 ms | **29** | 真编译；**17 个项目却 29 次**，多出的 12 次是 WPF 临时工程 |
| `GenerateTemporaryTargetAssembly` | 140 809 ms | 12 | WPF：为 XAML 引用本地类型生成 `_wpftmp` 工程并**再编一遍** |
| `MarkupCompilePass1` | 22 861 ms | 12 | XAML 解析 + 生成 `*.g.cs` |
| `_CopyOutOfDateSourceItemsToOutputDirectory` | 12 788 ms | 15 | 复制资产 |
| `MarkupCompilePass2` | 9 945 ms | 12 | 用临时工程结果重编 XAML |
| `GenerateBuildDependencyFile` | 8 660 ms | 17 | deps.json |

**结论**：全量时间是"**12 个 WPF 项目每个编两遍**"的固有成本（`CoreCompile` 29 次 − 17 项目 = 12 次二次编译，对应 `GenerateTemporaryTargetAssembly` 的 12 次），复制只占 ~13 s。这也解释了为什么上一轮的 P1 对全量几乎没帮助——它治的是复制，而全量的瓶颈在编译。

### 11.3 新增：`FastDevBuild` 快速档（本地验证用，默认关闭）

`src/Directory.Build.props` + `Tests/Directory.Build.props`：

```xml
<PropertyGroup Condition="'$(FastDevBuild)' == 'true'">
  <RunAnalyzersDuringBuild>false</RunAnalyzersDuringBuild>
  <EnableSourceLink>false</EnableSourceLink>
</PropertyGroup>
```

- 用法：`dotnet build TestStudio.slnx -c Debug -p:FastDevBuild=true`（照常加 no-restore）
- 实测：**159 s → 128 s（−19.5%）**，两次独立测量都是 128 s，组内波动 0~3 s
- 代价：警告从 155 条降到 9 条（155 条是 Test 项目的 xUnit1031/1051 风格警告，不产出 IL）。**提交前必须用默认档跑一次**，否则 0-warning 门禁等于没验
- 副作用：两个档位的属性集不同，**来回切换会触发一次全量重编**（实测切回默认档 40 s / 122 s 各一次）

### 11.4 试过但证伪的优化（已回退，别再试）

在 `src/Directory.Build.targets` 给所有 `ProjectReference` 加官方 metadata：

```xml
<ProjectReference Update="@(ProjectReference)">
  <SkipGetTargetFrameworkProperties>true</SkipGetTargetFrameworkProperties>
</ProjectReference>
```

- 依据：`_GetProjectReferenceTargetFrameworkProperties` 累计 17 s（增量）/ 380 s（Rebuild），而项目全是单 TFM，理论上协商结果恒定，可跳过
- 实测：`--getItem:ProjectReference` 确认 metadata 写入成功，但 diag 里 `GetTargetFrameworks` 仍被调用 14 次/项目 ⇒ `_MSBuildProjectReferenceExistent` 重建时丢了 metadata（或 `EnableDynamicPlatformResolution` 分支绕开）；三次采样 14.1 / 17.3 / 10.3 s，与不加时的 16.1 / 17.1 / 17.3 s **无统计差别**
- 处置：**回退**。原因不是"有风险"，而是"测不出收益的代码等于噪声"，与 §6 P2 试点同一条纪律

### 11.5 全量还能怎么压（按性价比排序）

| 手段 | 预期 | 为什么不自动做 |
|---|---|---|
| 改单模块只编单项目（`dotnet build src/XxxModule/XxxModule.csproj` + 手工拷 DLL） | 全量 159 s → 8~15 s | 要改开发习惯；产品运行时会锁 bin |
| `-p:FastDevBuild=true` | −19.5% | 牺牲编译期警告，属"验证档" |
| 减少 WPF 项目数（把纯逻辑从 Module 拆出去） | 每个迁走的项目省一次 `_wpftmp` 编译 | 动项目结构，风险与 §6 P2 同源 |
| 关掉 `GenerateTemporaryTargetAssembly` | 省 141 s 累计 | 做不到：XAML 引用本地类型时 Pass2 必需，关掉等于 XAML 编译不完整 |
| 减少清理（`-t:Rebuild` → 删 bin/obj 后 `build`） | 省 `CleanReferencedProjects` 555 s 累计 | 只是换个动作，总 IO 不变 |


## 9. 编译临时文件：全部收到仓库内（2026-12-02）

**问题**：`dotnet build` 会把 MSBuild 的临时文件写到系统临时目录下的 `MSBuildTemp<随机>`，
门禁/测试还会用 `Path.GetTempPath()` 建夹具。正常退出会自清，但**构建被强杀（超时 / IDE 崩）就残留**。
实测清出 **8 个 `MSBuildTemp*` + 126 个 `ts-*` 夹具**，另有单文件 exe 解压出的 `.net\TestStudio.AgentHost`（205MB）。

**做法**：两个入口都把 `TEMP`/`TMP` 指向仓库内目录，跑完删掉。

| 入口 | 行为 |
|---|---|
| `build.ps1`（仓库根） | 构建期间 `TEMP=<仓库>\.build-tmp` → `dotnet build` → `dotnet build-server shutdown` → 删目录；`-KeepTemp` 保留，`-Restore` 先还原 |
| `src/ChatModule/tools/verify-all.sh` | 导出 `TEMP/TMP=<仓库>\.build-tmp-verify`，`trap` 在退出时删除 |

**两个必须知道的细节**：

1. **bash 里必须传 Windows 路径**。`dotnet` 是原生进程，不认 `/c/Users/...`；
   传 POSIX 路径时它会**静默回落**到系统临时目录 —— 重定向看起来写了，其实没生效。
   所以脚本用 `cygpath -w` 转换。
2. **`bin`/`obj` 不能一起挪**。它们必须留在各工程目录下（增量构建、发布脚本、`Directory.Build.props`
   的路径计算都依赖它们）；挪走等于每次全量重编 + 发布脚本找不到构建输出。

**仍会写到系统临时目录的两处（属运行时，不是编译）**：

- 单文件 exe 的自解压：系统临时目录下的 `.net\<应用名>`。不想让它落系统临时目录，设用户级环境变量
  `DOTNET_BUNDLE_EXTRACT_BASE_DIR=<安装目录>\.bundle`。
- Python 沙箱：系统临时目录下的 `TestStudioSandbox`（`SandboxPolicy.RootPath`），每次运行一个随机子目录。
