# verify-rowindex —— 弹窗同构输入框 row/index 机制回归（常驻）

## 背景（用户痛点）

富岛安全隔离网关「采集配置 → 新建连接配置」弹窗的链接配置表格，
新增行的输入框**没有 placeholder / name / id**，N 行 × 6 列全是 `.el-input__inner`；
且弹窗所在 iframe 的主页面**也有** `.el-table__row` 表格。
prompt 层写多少 iframe/表单规则都无法表达"第 2 行第 3 个输入框"——
必须给工具加机制，而非加指令。

## 机制（产品侧，`src/Agent/Tools/PlaywrightTools.cs` + `PlaywrightCodegenService.cs`）

| 参数 | 语义 |
|---|---|
| `scope` | `auto`（默认，有可见弹窗则限定弹窗）/ `dialog`（强制，无弹窗报错）/ `page`（强制跳过） |
| `row` | `.el-table__row` 第 N 行（0 起） |
| `index` | 目标在作用域内的第 N 个（0 起） |

`ApplyActionScopeAsync` 把 弹窗/行/列 改写为 Playwright 引擎选择器链
（`.el-dialog >> .el-table__row >> nth=1 >> input >> nth=2`）后走原有 dispatch，
无弹窗无索引时原样返回（零行为变化）。

## 本工具做什么

用**产品真实的 `PlaywrightTools.ExecuteToolAsync` 分发链**和
**产品真实的 `PlaywrightCodegenService.ParseGeneratedCode` 解析器**，
对复刻 SUT 结构的本地 mock 页（`mock.html` / `mock-frame.html`）回放，
并以 **DOM 实值**校验落位（防假绿：只信页面里的值，不信工具返回的话术）。

覆盖：row/index 精确定位、行间不串值、弹窗作用域不误伤主页表格/表单、
歧义反馈（"作用域内匹配 N 处，请用 row/index"）、scope 三态、
click_by_text 弹窗优先、iframe 内同构输入、录制代码 Nth 链往返解析、
幂等覆盖、错误期望值必须断言失败。

## 帧机制回归（T13–T21，2026-10-16 新增）

用户痛点：「后处理一直加 iframe 逻辑，录制步骤根本走不通」+「AI 总是在不停地切换 iframe」。
新增覆盖：

| 组 | 验证内容 |
|---|---|
| T13 | `NormalizeFrameSelector`：录制动态帧选择器归一化（`#sframe611`→`iframe`、`iframe[name='radpFrame611']`→`iframe[name^='radpFrame']`），稳定形态不动 |
| T14 | 解析器：运行期编号变化（611→617）不再每行补 switch；定义行/续行继承 |
| T15 | `MergeFrameContext`：按录制证据补 switch（归一化选择器）、AI 冗余切换去重、无证据不插、菜单强制主页面 |
| T16 | `ComputeFrameContexts`：变量形态定义行 + `page.` 直调自动切回 |
| T17 | `SwitchToIframe` 幂等：重复切返回"无需重复切换" |
| T18 | 死选择器兜底：动态 id/name 失效 → 稳定态 → 唯一可见帧逐级恢复 |
| T19 | **陈旧帧自愈**：替换 iframe 元素后点击自动恢复并落在新帧内（DOM 实值校验） |
| T20 | `PostProcessSteps`：证据式帧合并替代盲目 `index=0` 插入（反射调用真实私有方法） |
| T21 | **禁假绿**：点击/输入不存在的元素必须报失败（见下方缺陷 4） |

### 本工具抓住的第 4 个缺陷：`WithCancellationAsync` 吞异常 → 全面假绿（2026-10-16）

非泛型 `WithCancellationAsync(Task, token)` 旧实现用
`playwrightTask.ContinueWith(_ => true, ExecuteSynchronously)` 包装——
**续作任务恒为 RanToCompletion，原任务的异常被静默吞掉**：
点击/输入实际失败（元素未找到、帧已 detachment、超时）却向 AI 报告"点击成功"。
反向验证时其原形毕露：`[SmartClick] [点击成功]: #definitely-not-exist-xyz`。
这正是"录制步骤明明走不通、报告却全绿、AI 后续全部错位"的机制根源，
也导致帧自愈链永不触发（异常到不了 `WithFrameHealAsync` 的 catch）。
修复：直接 await 原任务。T21 + T19 双守护（打回旧写法分别 3+2 FAIL）。

## 运行

```bash
dotnet run --project src/TestModule/tools/verify-rowindex/verify-rowindex.csproj
```

退出码 0 = 全绿。Chromium 走 `%LOCALAPPDATA%\ms-playwright`（headless）。

## 为什么需要它（而不是只靠 SUT 在线时的 e2e）

SUT（192.168.18.149）会宕机/离线；且本机制的正确性**不依赖 SUT 业务**——
它曾经踩过四个只在真实回放中才暴露的缺陷，全部由本工具首次抓住：

1. **`HasVisibleDialogAsync` 恒 false**：Playwright `EvaluateAsync<string>` 对 JS
   布尔返回序列化成 `"True"`（C# `bool.ToString()`），旧写法 `raw == "true"` 恒 false
   → `.el-dialog` 前缀从不追加 → row/index 全部打到主页表格（正是用户痛点本身）。
2. **歧义提示是死代码**：`SmartClick` 数的是 `.First` 包装后的 locator，恒 ≤ 1。
3. **解析器假红断言**：Expect 分支取链式中第一个 `Locator`（行容器）而非最终目标
   （`input`）→ 回放时选择器拼成 `.el-table__row >> ... >> .el-table__row` 永不命中。
4. **`WithCancellationAsync` 吞异常**（见上节）→ 全面假绿 + 自愈链失效。

四者都有"反向验证"记录：把修复打回旧写法，本工具分别触发 10 / 1 / 5 处 FAIL
（失败模式与缺陷机理一一对应），恢复后全绿——证明断言不是摆设。
