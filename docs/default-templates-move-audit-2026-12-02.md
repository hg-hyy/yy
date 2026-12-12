# DefaultTemplates 移动审计（2026-12-02）

> 问题：`src/TestStudio/DefaultTemplates/` 要不要挪到 `src/Agent/Templates/DefaultTemplates/`
> （与 `DefaultSkills` / `DefaultAgents` 同处）？移动有哪些副作用？
>
> 结论：**可以移，运行时零影响，唯一必改是 csproj 里的一行 glob**。本审计做了实测（不是推断），
> 实验改动已还原，等你点头再落地。

## 1. 它到底是什么

| 项 | 内容 |
|---|---|
| 性质 | **内置模板发行库**（内容模板，不是代码） |
| 现有文件 | `README.md` + `TestCaseTemplates/测试用例模板.xlsx` + `WordTemplates/plan.docx`、`report.docx`（共 4 个） |
| 构建期 | `TestStudio.csproj` 的 `CopyDefaultTemplatesToOutput` 拷到 `<输出>\TestStudio\DefaultTemplates\`（**InstallRoot**，跟 exe 走） |
| 运行期 | `StorageService.SeedDefaultTemplates()` 在激活产品/切换环境/建工作区时，**只补缺失**地播种到 `<工作区>/Templates/<类别>/` |
| 播种白名单 | `SeededTemplateFolders = [TestCaseTemplates, WordTemplates]`（技能/子 Agent 刻意排除） |

## 2. 引用矩阵（移动会碰到谁）

| # | 引用点 | 依赖的是 | 移动是否影响 |
|---|---|---|---|
| 1 | `src/TestStudio/TestStudio.csproj` 的 `_DefaultTplSrc` glob | **源码目录**（`$(MSBuildProjectDirectory)\DefaultTemplates\**`） | **必改**：改成 `..\Agent\Templates\DefaultTemplates\**` |
| 2 | `StorageService.DefaultTemplatesRoot` = `DataRoot.InstallRoot + "DefaultTemplates"` | **产物路径** | 不影响（产物落点不变） |
| 3 | `SeedDefaultTemplates()` / `CopyMissingTemplateFiles()` | 产物路径 + 白名单 | 不影响 |
| 4 | `TemplateSeedTests`（4 条） | 临时目录（`%TEMP%`） | 不影响（实测 4/0） |
| 5 | `DataRootLayoutTests`（断言 `DefaultTemplatesRoot == InstallRoot\DefaultTemplates`） | 产物路径 | 不影响（实测 `*DataRoot*` 31/0） |
| 6 | `AgentHost/RuntimeAssets.Verify` | 宿主输出里的 `AGENTS.md`/`SOP.md`/`DefaultSkills`/`DefaultAgents` | 不影响（宿主本来就不带模板） |
| 7 | `src/Agent/Agent.csproj` 的两个 glob | 只匹配 `Templates\DefaultSkills\**` 与 `Templates\DefaultAgents\*.md` | 不影响 —— **不会**顺带把 `DefaultTemplates` 拷进 Agent 自己的 bin |
| 8 | `.gitignore` / `.gitattributes` | 无 `*.docx` / `*.xlsx` 忽略规则；`* text=auto` | 不影响（`git check-ignore` 实测为空） |
| 9 | 门禁 `src/*/tools/verify-*` | 无一引用该目录（全仓 grep 命中 0） | 不影响 |
| 10 | 文档 | `REF-Repo-Rules` #35 写明"源码唯一维护点 = `src/TestStudio/DefaultTemplates/`" | **必改**（否则规则与事实不符） |

## 3. 实测（先做再下结论）

在**未提交**的工作树上执行：`git mv src/TestStudio/DefaultTemplates src/Agent/Templates/DefaultTemplates`
→ 改 csproj 的 glob → 删掉产物里的旧目录 → `dotnet build src/TestStudio/TestStudio.csproj`：

| 检查 | 结果 |
|---|---|
| 构建 | 0 错误；日志打印 `[DefaultTemplates] 源文件数: 4` |
| 产物 | `<out>\TestStudio\DefaultTemplates\` 下 4 个文件齐全（含子目录） |
| 内容一致 | `测试用例模板.xlsx` md5 = `c41acceb…` **与源码一致** |
| 中文文件名 | 正常（glob 与拷贝都没被编码影响） |
| `TemplateSeedTests` | 4/0 |
| `*DataRoot*` | 31/0 |
| `git check-ignore` | 两个二进制模板都不被忽略 |

> 实验后已 `git mv` 还原 + `git checkout -- TestStudio.csproj`，工作树干净（`git status` 空）。

## 4. 剩余风险（都是"可控但要知道"的）

| 风险 | 判断 |
|---|---|
| glob 写错（少一层 `..`） | 构建日志会打印 `源文件数: 0` 且**不报错** ⇒ 静默空模板。**验证判据：日志里必须是 4**（不是"构建成功"） |
| 同时改 `Agent.csproj` 的 glob 范围 | 别改成 `Templates\**`；那会把模板也塞进 Agent 自己的 bin（多一份无人读的副本） |
| 发布脚本 | `publish-host.ps1` 的资产校验只查 skills/agents/AGENTS/SOP —— 宿主不需要模板，但桌面产品发布要给模板加校验（见下） |
| 历史文档漂移 | `REF-Repo-Rules` #35、`docs/data-root-*` 三处、`DefaultTemplates/README.md` 的相互路径提示都要跟着改 |
| 一次性记忆写错过位置 | `.workbuddy/memory/2026-11-21.md` 曾把源写成 `Agent/Templates/DefaultTemplates`（当时实际不在那）—— 说明这个位置一直含糊，正是统一的理由 |

## 5. 建议：移，但把"验证判据"写进发布链

移动本身只是"归位"，真正值得做的是**顺手补上静默降级的防线**：

1. `git mv src/TestStudio/DefaultTemplates src/Agent/Templates/DefaultTemplates`
2. `TestStudio.csproj`：`_DefaultTplSrc` → `$(MSBuildProjectDirectory)\..\Agent\Templates\DefaultTemplates\**\*.*`
3. 把 `Message` 从 `Importance=high` 升级为**条件报错**（源文件数为 0 时 `Error`，因为空模板库等于功能缺失）
4. 更新 `REF-Repo-Rules` #35 + `docs/data-root-*` 三处 + `DefaultTemplates/README.md`
5. 验证：`dotnet build src/TestStudio/TestStudio.csproj`（看 `源文件数: 4`）→ `Test.exe -class "StudioTest.TemplateSeedTests"`（4/0）→ `*DataRoot*`（31/0）

**回滚**：`git mv` 回去 + `git checkout -- src/TestStudio/TestStudio.csproj`，产物无需动（内容一致）。

## 6. 顺带发现（与本审计相关）

- 2026-11-04 的日志写"5 个真实模板"，实际只有 **3 个模板文件 + 1 个 README**（方案/报告模板已于 2026-11-04 下线）。README 与规则 #35 本身没写数量（此处已核对更正），文档不必改。
- 宿主发布（`publish-host.ps1`）不带模板是**对的**：宿主跑 API，没有工作区概念；但它的 `RuntimeAssets.Verify` 提示文案里列了"DefaultSkills / DefaultAgents"，容易被误读成"模板也该在"，建议加一句"模板仅桌面端需要"。


## 7. 已落地（2026-12-02 19:1x）

按 §5 全部执行：

| 项 | 结果 |
|---|---|
| 目录 | `git mv src/TestStudio/DefaultTemplates src/Agent/Templates/DefaultTemplates`（4 个文件，git 识别为 rename） |
| csproj | `_DefaultTplSrc` → `..\Agent\Templates\DefaultTemplates\**\*.*` |
| 静默降级防线 | 新增 `<Error Condition="'@(_DefaultTplSrc)' == ''">`：源为空直接构建失败 |
| 规则 | `REF-Repo-Rules` #35 的"源码唯一维护点"已改指新位置 |
| 文档 | 本审计 §6 的事实已更正（"5 个模板"只出现在 2026-11-04 的日志里，README 与规则本身没写数量） |

**验证（实跑）**：

- 正常构建：`[DefaultTemplates] 源文件数: 4`、0 错误；产物 4 个文件齐全
- 反证（把源目录改名后再跑该目标）：构建**失败**并打出
  `error : [DefaultTemplates] 源文件数为 0：src/Agent/Templates/DefaultTemplates/ 不存在或为空…`
- 门禁 `verify-app-sop` 28 → **34/0**（新增 A28/A29/A30 钉住发布脚本与模板源）

## 8. 发布侧（同一轮补的）

新增 `src/TestStudio/publish-app.ps1`（单文件 + 资产 + 发布后 11 项校验）。
实测发现一个**仅靠本审计看不出来的坑**：`dotnet publish` 的输出里

- 有：`TestStudio\DefaultSkills`、`DefaultAgents`、`eval`
- **没有**：`AGENTS.md` / `SOP.md` / `DefaultTemplates` / `DefaultCase` / `wwwroot`
- **不完整**：`.playwright` 只有 14M（缺 `node\win32_x64\node.exe`），完整 110M

原因：这些资产由 `AfterTargets="Build"` 的自定义 Target 拷到 `$(TargetDir)`，**不参与 publish 的收集链路**。
所以脚本按"以构建输出为准"整份补齐，并在最后逐项校验（缺一项即失败）。
