# 数据根搬迁深度审计（应用目录 / 默认技能 / 模板分发）

- 日期：2026-11-30
- 对象：`docs/data-root-2026-11-30.md` 落地的「可变数据根搬到 `%USERPROFILE%\TestStudio`」+「发行资产跟 exe 走」
- 问题：**应用目录（安装位置）搬迁后，是否还有读写错位置、默认技能与模板分发失效的残留**
- 方法：实机新旧数据根逐项比对 + 源码里所有「数据根 / 发行根」拼接点的静态扫描 + 配置内容检查

## 1. 结论

搬迁主体是**成立**的：本机 11-30 10:42 那次真实迁移，旧数据根 41 项里除 7 项发行资产（按设计不搬）外全部到位，`config.json` / `chat_history.db` / `Workspaces` / `WebView2` 登录态都在。

但审计查出 **5 个真实缺陷**，其中两个会让"数据看起来搬了、实际没搬"：

| 编号 | 缺陷 | 后果 | 处置 |
|---|---|---|---|
| D1 | `config.json` 里 `ProductModels.<产品>.ProductPath` 是**绝对路径**，迁移只复制文件不改内容 | 旧 bin 目录还在时产品继续**读写旧份**；旧目录一被 Rebuild/清理，产品打不开 | 已修：加载配置时按当前 Workspaces 根重定位 |
| D2 | 控制台 `/skills` 用 `DataRoot.Resolve()` 拼 `DefaultSkills` | 数据根一搬，内置技能**一个都列不出来**（Agent 侧照常能用） | 已修：改用 `SkillPaths.ReleaseRoot` |
| D3 | 迁移白名单手工维护、已经漂移 | 11 个条目（7 个文件 + 4 个目录）代码真在用的数据升级后**静默丢失**（hooks、用户记忆、待发送队列…） | 已修：补齐白名单 + 加防漂移回归测试 |
| D4 | 便携模式同根分支直接返回「无需迁移」 | 用户放一个 `portable.txt`，配置/历史**全部"消失"** | 已修：同根且本根为空时反向从用户目录补齐 |
| D5 | `CopyFile` 把所有 `IOException` 当"跳过" | 被 WebView2 锁住的 Cookies、正在写的 `-wal` 静默丢下，报告里既不算失败也不提示 | 已修：只有"目标已存在"才算跳过，其余记失败 |

## 2. 实机验证：这次迁移到底搬全了没有

```
旧：src\TestStudio\bin\Debug\net10.0-windows10.0.19041.0\TestStudio
新：C:\Users\Administrator\TestStudio
```

按条目名（大小写归一）做差集：

| 差集 | 内容 | 判定 |
|---|---|---|
| 旧有新无 | `AGENTS.md`、`SOP.md`、`DefaultSkills`、`DefaultAgents`、`DefaultTemplates`、`DefaultCase`、`Tools` | 正确：发行资产跟 exe 走，搬过去反而会压住后续升级 |
| 新有旧无 | `data-root-migration.json` | 正确：迁移标记 |

**所以"文件层面"没有问题**。问题都在"文件搬了、内容里的路径没搬"和"用例没覆盖到的条目"上。

## 3. D1：产品路径仍是旧绝对路径（最严重）

`config.json` 实测（迁移后仍然如此）：

```json
"Workspaces": {
  "hyy": {
    "ProductModels": {
      "安全数采网关": {
        "ProductPath": "C:\\Users\\Administrator\\Desktop\\TestStudio\\src\\TestStudio\\bin\\Debug\\net10.0-windows10.0.19041.0\\TestStudio\\Workspaces\\hyy\\安全数采网关\\V3.0.261130"
      }
    }
  }
}
```

三个产品（`Test/应用开发平台`、`高桥/AE数据存储扩展项目`、`hyy/安全数采网关`）全部指向旧 bin。

**为什么会这样**：`ProductPath` 由 `StorageService.GetVersionRoot()` 生成绝对路径并序列化进配置；迁移只做文件复制，不解析 JSON。

**为什么危险**：迁移纪律是"只复制、不移动"，旧目录完整保留 ⇒ `Directory.Exists(ProductPath)` 为真 ⇒ 产品继续在旧目录读写。用户在 `%USERPROFILE%\TestStudio\Workspaces\...` 里看到一份静态副本，实际改动落在 bin 下；一次 `dotnet clean` 或重装就全没了。

**修法**（`StorageService.RebaseProductPaths`，`LoadAppConfig` 末尾，幂等）：

1. 已经在当前 `WorkspacesRoot` 下的不动；
2. 只取路径里最后一个 `\Workspaces\` 之后的**相对结构**重拼（不猜版本号，语义不变）；
3. 重拼后的目录必须真实存在，否则保持原值 —— 数据没迁过来时宁可维持旧行为，也不把用户指向空目录。

修完并落盘一次后，`ProductPath` 与数据根同源；以后再换 `--data-root` 也会自动跟随。

## 4. D2：控制台看不到内置技能

```csharp
// 修前（AgentConsoleViewModel.EnumerateSkills）
Scan(Path.Combine(Core.Services.DataRoot.Resolve(), "DefaultSkills"), fromWorkspace: false);
```

`DefaultSkills` 是**发行资产**（`<exe>\TestStudio\DefaultSkills`），而 `DataRoot.Resolve()` 现在指向 `%USERPROFILE%\TestStudio`。该目录不存在 ⇒ `Scan` 直接返回 ⇒ `/skills` 列表里只剩工作区自建的技能。

而 Agent 侧（`SkillLibrary` / `SkillService` / `AgentFactory`）统一走 `SkillPaths.ReleaseRoot` ⇒ **技能其实能用，只是控制台列不出来**。这类"两套路径各算一次"的问题不会报错，只会让用户以为技能丢了。

修法：改用 `SkillPaths.ReleaseRoot`；顺带修掉 `WorkspaceRoot ?? ""` 拼出相对路径 `Templates\SkillTemplates`（扫描结果取决于进程当前目录）的隐患。

审计同时确认：全仓再没有别处用可变数据根拼发行资产（静态扫描 `Resolve()/AppDataRoot/StudioRoot + "DefaultSkills|DefaultAgents|DefaultTemplates|DefaultCase|AGENTS.md|SOP.md|web|Tools"`，命中 0 处）。

## 5. D3：迁移白名单已经漂移

把源码里所有 `Path.Combine(<数据根>, "X")` 的一级条目抽出来（48 项），与白名单（43 项）比对，差集 **11 个条目**（7 个文件 + 4 个目录）全部"代码真在用、白名单没有"：

| 漏项 | 来源 | 丢了会怎样 |
|---|---|---|
| `agent-hooks.json` | `AgentHookEngine` | hooks 自动化规则全部失效 |
| `userinfo-memory.json` | `UserInfoMemory` | Agent"忘了"用户是谁/偏好 |
| `agent-console-sessions.json` | `AgentConsoleViewModel` 会话索引 | 控制台历史会话列表空 |
| `agent-console-session-<id>.json` | 同上，按会话落盘 | 每个会话的记录丢（靠前缀通配补） |
| `quick_phrases.json` | `ChatPanelViewModel` | 快捷短语全丢 |
| `session_state.json` | 同上 | 草稿/滚动锚点丢 |
| `subagent-tasks.json` | `SubAgentHost` | "上次那件活怎么样了"查不到 |
| `pending-queue/` | `PendingQueueStore` | 待发送消息丢 |
| `workflow-checkpoints/` | `GenerationWorkflow` | 断点续跑失效 |
| `Downloads/`、`pandoc/` | `PlaywrightTools`、`PandocService` | 导出的下载、`pandoc.exe`（Word 导出直接用不了） |

**注意 `agent-console-session.json` 与 `agent-console-sessions.json` 是两个不同文件**（前者当前会话、后者索引），原白名单只有单数那个 —— 这正是"手工清单一定会漂移"的证据。

修法与防漂移：
- 补齐白名单并给目录/文件分类写明用途；
- 新增 `DataRootMigration.KnownUserDataEntries`（公开只读），供测试比对；
- 新增回归测试 `EveryDataRootEntryInSource_IsWhitelisted`：用 `[CallerFilePath]` 定位仓库根，扫 `src/**/*.cs` 里所有 `数据根 + "一级条目"` 写法，逐个对照白名单，缺一个就失败。这是本次审计真正的根因锁。

## 6. D4：便携模式反向丢数据

`TryMigrate` 原逻辑：`legacy == target` ⇒ 直接返回「旧位置与新数据根相同，无需迁移」。

便携模式下 `target = DataRoot.InstallRoot`，而 `legacy` 默认也是 `InstallRoot` ⇒ 永远走这条分支。于是：

> 用户本来用默认布局（数据在 `%USERPROFILE%\TestStudio`），某天在 exe 旁放了 `portable.txt` 想让程序跟着 U 盘走 —— 数据根变成 exe 旁的空目录，配置/历史/工作区全部"消失"，程序按空配置正常启动。

修法：同根分支在「本根还没有用户数据」时，把 `%USERPROFILE%\TestStudio` 当作来源反向补齐（仍然只复制、不覆盖、不删）。`fallbackRoot` 参数化后可在测试里注入，避免单测去读开发机真实目录。

同时修正了 `Skips_WhenLegacyAndTargetAreSameRoot` 用例：显式传一个不存在的 `fallbackRoot`，否则测试会真的把开发机上几百 MB 数据搬进临时目录。

## 7. D5：被占用文件被静默丢下

```csharp
catch (IOException)
{
    return false;   // 一律当"跳过"，error 为 null
}
```

调用方对 `error == null` 的语义是"目标已存在，跳过"。但 `IOException` 还有另一个来源：**源文件正被占用**（WebView2 锁着 `Cookies`、SQLite 正在写 `-wal`）。这类文件被记成"跳过"，报告里既不算失败也不提示；而第二次启动目标已有 `config.json` ⇒ 整体跳过 ⇒ 永远补不上。

修法：`IOException` 时若目标已存在才是跳过，否则记 `error`（进 failures，写进 `logs/data-root-migration.log`）。

## 8. 查过但判定"不是缺陷"的部分

| 项 | 结论 |
|---|---|
| 默认技能分发 | 正确。发行库 `SkillPaths.ReleaseRoot` 跟 exe，工作区 `Templates/SkillTemplates` 是 overlay，随 `Workspaces` 迁移；`EnsureDefaultSkills` 只写工作区，不碰只读发行库 |
| 模板分发 | 正确。`DefaultTemplatesRoot` / `DefaultCasesRoot` 已读 `InstallRoot`，目标在工作区；`CopyMissingTemplateFiles` 会建父目录、只补缺、失败记 warning |
| 子 Agent（`DefaultAgents`） | 同上，`AgentPaths.ReleaseRoot` 跟 exe |
| `SOP.md` / `AGENTS.md` | 读 `<exe>\TestStudio`，跟 exe 走 |
| 独立宿主 `AgentHost` | 与桌面同一解析链，且同样调用 `TryMigrate`；`--config` 播种只在显式指定时生效，不会污染 |
| `StorageService.DataRootOverride` | 只是 `DataRoot.Override` 的转发属性，不存在"两份各算一次"的分裂 |
| WebView2 登录态 | 三个数据目录都在迁移白名单里，进程锁文件按设计跳过 |
| 检索索引 `rag-index.json` | 索引里存的是绝对路径，搬迁后旧路径匹配不上 ⇒ 全量重建索引（自愈，代价是一次 embedding 成本），非正确性问题 |
| `Treeconfig.json` 展开状态 | 值里是旧绝对路径，首启丢一次"哪些文件夹展开着"，之后按新路径重建（自愈） |

## 9. 仍存在的边界（本次不改，需知会现场）

1. **跨目录升级**：旧版数据在**旧 exe 旁**（`C:\Old\TestStudio`），新版装在 `D:\New`。迁移只查 `D:\New\TestStudio`，找不到 `C:\Old` 那份 ⇒ 用户需显式 `--data-root C:\Old\TestStudio` 启动一次，或手工拷 `Workspaces`/`*.db`。产品不会去扫全盘猜路径（安全考虑）。
2. **只读安装目录**：装在 `C:\Program Files` 时 `InstallRoot` 不可写。正常路径不写它，但 `App.OnStartup` 的兜底 `DataRoot.Override = InstallRoot` 会让"数据根建不出来"退化成"全盘写失败"。绿色部署（当前发布方式）不受影响。
3. **迁移是同步的**：562 MB 级的旧数据会在 `OnStartup` 第一行复制完才出窗口，首启表现为"点了没反应"。数据量大时应考虑进 splash 或后台线程（迁移已完成判定逻辑，挪线程只需保证后续服务构造在其后）。
4. **失败项不重试**：目标已有 `config.json` 后整体跳过，被占用而失败的文件只能看日志手工补。

## 10. 验证

构建：`dotnet build Tests/StudioTest/Test.csproj --no-restore -m:2` —— 0 error（155 条警告为 Test 项目 xUnit 分析器存量）。

跑测试（`Tests/StudioTest/bin/Debug/.../Test.exe -class "StudioTest.Xxx"`）：

| 用例类 | 结果 |
|---|---|
| `DataRootMigrationTests`（原 8 + 新增 4） | 12 通过 / 0 失败 |
| `DataRootProductPathRebaseTests`（本次新增，D1 集成） | 2 通过 / 0 失败 |
| `DataRootLayoutTests` | 7 通过 / 0 失败 |
| `DataRootConsistencyTests` | 2 通过 / 0 失败 |
| `TemplateSeedTests`（模板分发回归锁） | 4 通过 / 0 失败 |

新增用例：

- `DataRootMigrationTests.MigratesEntries_ThatWereMissingFromWhitelist` —— 11 个漏项 + 按会话通配前缀；
- `DataRootMigrationTests.PortableRoot_PullsDataBackFromUserProfile` —— 便携反向补齐，且旧现场仍在；
- `DataRootMigrationTests.EveryDataRootEntryInSource_IsWhitelisted` —— 扫 `src/**/*.cs` 的 `数据根 + "一级条目"` 逐个对照白名单（`[CallerFilePath]` 定位仓库根；只跳过 `src/*/tools/verify-*` 这类独立进程夹具，**不**按任何 `/tools/` 跳过，否则会漏掉 `src/Agent/Tools` 这个产品代码目录）；
- `DataRootMigrationTests.RebaseProductPath_RewritesOnlyWhenTargetExists` —— 重定位判据的三条边界（纯函数）；
- `DataRootProductPathRebaseTests.LoadAppConfig_RebasesStaleProductPath_AndPersistsIt` —— 真实构造 `StorageService`，写一份含旧 `ProductPath` 的 `config.json`，断言内存里已改写**且已落盘**；
- `LoadAppConfig_KeepsPath_WhenTargetLayoutIsMissing` —— 新根下没有同结构目录时保持原值（不把用户指向空目录）。

**未做的验证**：没有启动 GUI 产品做端到端确认（会把进程留在前台，且需要人工交互）。下次启动产品时看 `logs` 里是否出现「配置里的产品路径已按当前数据根重定位」即可复核。

## 11. 回退

| 改动 | 回退 |
|---|---|
| `RebaseProductPaths` | 删掉 `LoadAppConfig` 末尾那 6 行调用（配置里的旧路径会保留，行为回到本次审计前） |
| 控制台技能根 | 改回 `Path.Combine(DataRoot.Resolve(), "DefaultSkills")` |
| 白名单补齐 | 从 `UserDataDirectories` / `UserDataFiles` 删掉对应条目（不建议：那等于恢复静默丢数据） |
| 便携反向 | 删掉 `TryMigrate` 里的同根分支（恢复"放 portable.txt 即丢数据"） |
| `IOException` 分类 | 恢复为 `catch (IOException) { return false; }` |
