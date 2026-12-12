# Web 端选择产品 / 版本 / 文档 —— 设计方案 v1

> 状态：**已实现（2026-11-22）**，与本文有两处差异，见 §0。
> 目标读者：要改它的人。所有"文件:行"都是当前代码的真实位置。

---

## 0. 实现结果与设计的两处差异

**① 选择改为"随消息携带"（`/v1/chat` 的 `selection` 字段），`POST /v1/selection` 保留为可选。**
原因：前端第一次发言时**还没有会话 id**（id 是发消息那一刻生成的），要求"先调接口再聊天"
会多一道无意义的门槛，而且"先选后聊"这条路直接堵死。
现在前端只负责记住"我选了什么"，每条消息带上；宿主幂等应用，只覆盖显式传了的字段。
`POST /v1/selection` 仍可用（外部脚本、刷新后回显）。

**② 修掉了设计时没预见到的两个致命问题**（不修则功能仍然跑不通）：

| 问题 | 现象 | 修法 |
|---|---|---|
| 生成链读的是**进程级** `IStudioInterface` | `/v1/selection` 写的是会话上下文，`GenerateTestPlan` 读的却是全局 ⇒ 永远"请先选择 PRD" | `GenerationTools` / `GenerateService` / `TestDocSelectTools` / `PromptContextProvider` / `AppContextProvider` / `ViewContextProvider` 的 `_appContext` 改成 `ScopedAppContext.Current ?? 默认` |
| Web 上没有 UI 去设 `product.ActiveVersionModel` | 生成链第一句 `ActiveVersionModel.VersionNumber` 抛 NRE，客户端只看到"生成调用报错" | `ProductModel.CloneWith(version)` 给会话一份已绑版本的副本；`GenerateService` 的 9 处取值改为 `VersionOf()`（实例活动版本 → 会话作用域 → 空）+ 入口 `RequireTarget()` 明确报错 |

**③ 顺带修掉一个"把成功报成失败"的缺陷**：生成成功后 `Application.Current.Dispatcher`
在无 UI 宿主为 null ⇒ NRE ⇒ 工具返回"生成失败"，而**方案其实已经落盘**（实测产生两份重复方案）。
已抽 `PostToUi()` 兜底。

**④ 生成用例（第 3 步延伸）三个新问题**：

| 问题 | 现象 | 修法 |
|---|---|---|
| `SelectionContext.TestPlan` 默认是 `new TestPlan()`，`== null` 永远 false | 没选方案时**不报错**，拿空方案去调模型，模型凭空编一套用例（实测真生成了 112KB 假用例） | `TestPlan.IsEmpty`（Id/Content/FilePath 全空）+ 工具层与 Service 层都按它判 |
| 方案选择没有入口 | 网页上生成不了用例（硬前置是"已选方案"） | `ApplySelection` 加 `plan`（按方案名/Id 匹配），前端「方案」行 + 弹窗单选；换产品/版本清空 |
| 输出被 max_tokens 截断 | 8192 token 上限截在 14,394 字的用例 JSON 中间 ⇒ 反序列化失败 ⇒ 判 0 分 ⇒ 重生成 2 次同样断 ⇒ 一条不剩 | ① 提示词加规模约束（≤12 条、≤5 步）；② `SalvageJsonArray` 从断点前抢救完整对象并在返回里明确写"⚠ 已截断，只保留 N 条" |

**⑤ 方案审核接到 SSE 审批卡片（2026-11-22）**

原状：方案生成的"人工签字段口"只接了 WPF 模态框（`Application.Current.Dispatcher` +
`IDialogService.ShowDialog`）。无 UI 宿主里 `Application.Current` 为 null ⇒ 通道不存在 ⇒
按无人值守超时放行，方案头标 `Review` —— **网页上生成的方案从来没人真的看过**。

做法（不破坏桌面）：

| 层 | 改动 |
|---|---|
| `Core/Services/ScopedPlanApproval` | `IPlanApprovalChannel` + AsyncLocal 作用域，与 `ScopedAppContext` 同构；桌面不设 ⇒ 照旧弹 WPF 框 |
| `GenerateService.OpenApprovalDialogAsync` | 先看会话通道；有就 `await channel.AskAsync(...)`，没有才走原来的 WPF 分支。返回 null = 没通道，交回 `PlanApprovalPolicy` |
| `WebApprovalBroker.AskDetailedAsync` | 新增：返回 `(Approved, Outcome, Feedback)`。只拿 bool 分不清"人点打回"与"没人看到"，而两者落盘语义完全不同 |
| `AgentWebHost` | `WebPlanApprovalChannel`（`ToolName="GenerateTestPlan"`），在 `/v1/chat` 立作用域；`ApprovalDecision` 加 `Feedback` |
| 前端 `ApprovalCard` | 按 `toolName` 切到方案模式：正文可滚动、按钮「通过 / 打回」、打回时展开意见框 |

实测：通过 ⇒ `Status=Approved` 且方案头无"未人工审核"；打回（意见"补上批量导出上限保护与
报警超时三态判定"）⇒ 本轮不落盘，重写版**确实补齐了这两块**，第二次通过后落盘 Approved。

---

## 1. 目标与非目标

**目标**：让浏览器里的会话能做完"生成测试方案"的前置动作 —— 选工作区 → 选产品/版本 → 选 PRD/DS → 然后 `GenerateTestPlan` 能真正跑起来。

**非目标**（本版不做）：
- 不做身份与按人权限（L1 边界，见 §8）
- 不做"在 Web 上新建产品/版本"（先用桌面建，Web 只选）
- 不做用例/报告的完整选择树（先打通方案生成这条主链）

## 2. 现状：为什么现在生成不了

| 环节 | 现状 | 证据 |
|---|---|---|
| 前端 | 只有工作区下拉 | `src/AgentWebUi/src/components/workspace/` |
| 会话上下文 | 每会话一个空的 `StudioContext` | `AgentWebHost.cs` → `new StudioContext()` |
| 产品/版本 | **恒为 null** | `GET /v1/contexts` 返回 `product: null, version: null` |
| 文档选择 | `Selection.PRDocuments` 空 | 同上 |
| 工具 | `GenerateTestPlan` 第一句就返回"请先选择至少一个需求文档(PRD)" | `GenerationTools.GenerateTestPlan`（`GenerateService.cs`） |

实测（2026-11-22）：让它"生成测试方案"，模型只能回一段文字建议，不落盘。

## 3. 方案总览

```
① 目录 API         GET  /v1/catalog?workspace=X          列 产品 → 版本 → PRD/DS
② 会话选择         POST /v1/selection                    写进本会话的 StudioContext.Selection
③ 会话级产品上下文  ScopedProduct（新）                   解决"同工作区不同产品互相覆盖"
④ 前端             工作区 ↓ 产品/版本 ↓ 文档多选           记忆选择到 localStorage
```

**关键点**：③ 是设计过程中新发现的必需项，不是可选优化 —— 见 §5.1。

## 4. 接口契约

### 4.1 `GET /v1/catalog`

```
GET /v1/catalog                     # 用本会话已选工作区
GET /v1/catalog?workspace=高桥       # 显式指定（前端切工作区时预取）
Authorization: Bearer <token>
```

```json
{
  "workspace": "高桥",
  "products": [
    {
      "name": "AE数据存储扩展项目",
      "versions": [
        { "number": "V2.0", "active": true,
          "prd":  [{"id":"…","name":"需求说明书V1.md"}],
          "ds":   [{"id":"…","name":"详细设计.md"}],
          "plans":[{"id":"…","name":"…_测试方案","status":"Approved"}] }
      ]
    }
  ]
}
```

- 数据源：`ConfigModel.Workspaces[ws].ProductModels` + `IStorageService.GetPRDocuments()` / `GetDSDocuments()` / `GetTestPlans()`
- 这些方法依赖"当前工作区 + 当前产品/版本"（`StorageService.GetCategoryPath`），**所以必须在作用域内调用**（§5.2）
- ★ **`id` 用的是文件名，不是 `PRDocument.Id`**（实测：从 docx/pdf/md 读出来的对象每次新建，
  构造函数即 `generateId`，`Id` 每次请求都变 —— 前端拿它回传必然"找不到文档"）。
  原始 Id 另放 `fileId` 供诊断；`/v1/selection` 解析时**名称或 Id 都认**。

### 4.2 `POST /v1/selection`

```json
{
  "product": "AE数据存储扩展项目",
  "version": "V2.0",
  "prd":  ["id-1", "id-2"],
  "ds":   ["id-3"]
}
```

返回应用后的真实状态（便于前端回显，也便于排查"我选了但没生效"）：

```json
{
  "workspace": "高桥", "product": "AE数据存储扩展项目", "version": "V2.0",
  "prd":  [{"id":"id-1","name":"需求说明书V1.md"}],
  "ds":   [{"id":"id-3","name":"详细设计.md"}],
  "applied": true
}
```

- `prd`/`ds` 可省略＝只切产品/版本；传空数组＝清空选择
- 找不到的 id **整单失败并列出缺失**，不做"部分成功"（否则模型会以为选了 2 份，实际 1 份）

### 4.3 `GET /v1/selection`

返回本会话当前选择，给前端刷新后回显用（前端另有 localStorage 记忆，两者取并集显示）。

## 5. 关键实现点

### 5.1 ★ 会话级产品上下文（`ScopedProduct`，新增）

**问题**：`StorageService.CurrentActiveProductName => CurrentWorkspace?.LastProductName`（`StorageService.cs:791`）。
`LastProductName` 是**工作区对象的属性**，存在 `config.json` 里 —— 工作区已经按会话隔离了（`ScopedWorkspace`），**但产品没有**。

后果：A、B 两个会话在同一个工作区里各选一个产品（A 选 `AE数据存储`，B 选 `网关`），后写的会覆盖前者 —— A 的下一次生成会把产物写到 B 的产品目录里。**这类错误不报错**。

做法（与 `ScopedWorkspace.cs` 完全同构）：

```csharp
// Core/Services/ScopedProduct.cs
public static class ScopedProduct
{
    private static readonly AsyncLocal<(string Product, string Version)?> Scoped = new();
    public static (string Product, string Version)? Current => Scoped.Value;
    public static IDisposable Use(string? product, string? version) { … }
}
```

在 `StorageService` 加三处读取（都要回落全局，保证桌面零变化）：

| 位置 | 现在 | 改成 |
|---|---|---|
| `CurrentActiveProductName`（:791） | `CurrentWorkspace?.LastProductName` | 会话值优先 → 回落原逻辑 |
| `GetCategoryPath`（:1092） 的产品查找 | 按 `CurrentActiveProductName` | 同上；版本取会话值 |
| `GetFolder(prod, ver, cat)` | 参数为空时退回当前 | 参数为空时用会话值 |

> 只读不写：不修改 `config.json` 里的 `LastProductName`（那是桌面的"上次打开"）。

### 5.2 请求作用域

`AgentWebHost` 已有：

```csharp
using var ownerScope   = ResourceOwner.Scope(key);
using var contextScope = ScopedAppContext.Use(ContextOf(key).Context);
```

新增一层（在 `X-Product` / `X-Version` 头或 selection 已应用时）：

```csharp
using var productScope = ScopedProduct.Use(productName, versionNumber);
```

`/v1/catalog` 与 `/v1/selection` 也要包同样的作用域 —— 否则列出来的是"全局当前产品"的文档。

### 5.3 往 Selection 里写

```csharp
var ctx = ContextOf(key).Context;            // 本会话的 StudioContext
ctx.CurrentWorkspaceModel = workspace;        // 已由 ScopedWorkspace 决定
ctx.SetActiveProduct(product, version);       // 有强制不变式：无产品则版本必为 null
ctx.Selection.PRDocuments = resolvedPrd;
ctx.Selection.DSDocuments = resolvedDs;
```

注意：
- `SelectionContext.PRDocuments` 是 `List<PRDocument>`，**非 null**（默认 `new()`），所以"清空"是 `Clear()` 而不是赋 null
- `GenerateTestPlan` 读的就是 `_appContext.Selection.Clone()`（`GenerationTools.GenerateTestPlan` 第一行的 `GetCurrentSnapshot()`），所以写这里**立刻生效**，不需要重启会话实例
- 但 **`GetOrCreate` 已经建好的 Agent 实例不会重建** —— 没关系，它每轮读的是同一个 `IStudioInterface` 单例引用（会话级）

### 5.4 前端

位置：工作区条下面再加一行（`WorkspaceBar.tsx` 下方）。

```
工作区 [高桥 ▾]  +
产品   [AE数据存储扩展项目 ▾]
版本   [V2.0 ▾]
文档   [☑ 需求说明书V1.md  ☑ 详细设计.md]   (PRD / DS 两组)
```

- 切工作区 → 重新拉 catalog（产品列表变）
- 切产品 → 重新拉版本；切版本 → 重新拉文档
- 勾选变化 → `POST /v1/selection`（防抖 300ms，避免每次点击都发请求）
- localStorage 记住 `{workspace, product, version, prdIds, dsIds}`，刷新后自动重放一次
- 顶部给一行状态：`已选 2 份 PRD / 1 份 DS`，没有就提示"未选文档，生成方案会被拒"

## 6. 一致性与并发

| 场景 | 处理 |
|---|---|
| 同一会话并发两轮 | 已有机制：第二个请求被拒（"上一次请求仍在进行中"），选择不会被打断 |
| 两个会话选不同产品 | §5.1 保证互不影响 |
| 选择后产品目录被删 | `/v1/selection` 校验目录存在；生成时再校验一次（`GetFolder` 的 EnsureDir 会重建，属于可接受行为） |
| 前端记忆失效（换了工作区） | 应用 selection 返回 `applied:false` + 原因，前端清掉记忆并提示重选 |

## 7. 风险与回退

| 风险 | 影响 | 应对 |
|---|---|---|
| `ScopedProduct` 改动 `GetCategoryPath` 影响面大（所有生成/读取都走它） | 可能影响桌面行为 | **只在会话作用域内生效**，桌面无作用域 → 回落原逻辑；加单测钉住"无作用域时行为不变" |
| 产品/版本名含非法路径字符 | 目录错位 | 校验 `Path.GetInvalidFileNameChars`，与工作区创建一致 |
| 文档 id 与文件名混淆 | 选错文档 | 已改为用文件名当标识（见 §4.1 的实测说明）；响应里同时回 `name` 供人核对 |
| 前端选择与后端不一致 | "我选了但它说没选" | 每次 `POST` 都回真实状态；前端以响应为准，不用本地状态渲染 |

**回退**：整套功能是"新增接口 + 作用域"，不传 selection 就完全回到现状（工具自报"请先选择"）。前端选择器可以单独隐藏。

## 8. 边界（诚实说明）

- **没有身份**：任何能连上的人都能看/选所有工作区的所有产品。这是 L1 的边界，不是本设计能解决的。
- **不解决"Web 上新建产品/版本"**：仍需桌面建好。
- **不解决用例/报告的选择**：本版只到方案生成。

## 9. 验收标准

1. `GET /v1/catalog` 返回本工作区真实的产品/版本/文档（与桌面资源树一致）
2. `POST /v1/selection` 后 `GET /v1/contexts` 里该会话 `product/version` 不再是 null
3. 同一句话"生成测试方案"，选好 PRD/DS 后**真的产出 JSON**（落到 `<工作区>/<产品>/<版本>/TestPlans/`）
4. **两个会话选不同产品，各自生成的产物落在各自目录**（这是 §5.1 的硬验收）
5. 桌面不设任何选择时，行为与改动前逐字一致（回归）
6. 门禁：`verify-plan-approval` 25/0、`verify-tool-routing-coverage` 26/0 不退化

## 10. 工作量

| 步 | 内容 | 估时 |
|---|---|---|
| 1 | `ScopedProduct` + `StorageService` 三处读取 + 单测 | 0.5 天 |
| 2 | `/v1/catalog` + `/v1/selection`（含作用域与校验） | 0.5 天 |
| 3 | 前端选择器 + localStorage 记忆 | 0.5 天 |
| 4 | 端到端验收（含"两会话不同产品"） | 0.25 天 |

合计 **约 1.75 天**。建议按 1→2→3→4 顺序，每步做完先跑门禁再往下。
