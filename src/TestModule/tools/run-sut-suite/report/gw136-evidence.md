# 被测系统（https://192.168.18.136/login）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**52**　全通过：**45**　有失败项：**7**
- 步骤总数：**175**　通过：**166**　失败：**9**　跳过：**9**　未执行：**0**
- 生成时间：2026-10-29 19:47:36

## 用例结果

| 结果 | 用例编号 | 用例名称 | 失败摘要 |
|------|----------|----------|----------|
| ✅ PASS | OV-01 | OV-01 系统概览-设备信息区块 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame396']]），URL: https://192.168.18.136/scwg/#/generalize?ts=1793274281000 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言概览页含设备信息区块 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '设备信息' |
| 4 | 断言概览页含系统状态区块 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '系统状态' |

</details>

| ✅ PASS | OV-02 | OV-02 系统概览-上下位机双值指标 |  |

<details><summary>步骤明细（5 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/generalize），引用已更新 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言概览页含 CPU 指标 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 'CPU' |
| 4 | 断言概览页含内存指标 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '内存' |
| 5 | 断言概览页标注上位机维度 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '上位机' |

</details>

| ✅ PASS | OV-03 | OV-03 系统概览-采集发布状态 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/generalize），引用已更新 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言概览页含采集相关统计 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '采集' |

</details>

| ✅ PASS | DQ-01 | DQ-01 点位查询-列表与分页 |  |

<details><summary>步骤明细（5 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→点位查询。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame403']]），URL: https://192.168.18.136/scwg/#/tagsSnapshot?ts=1793274284000 |
| 2 | 断言存在数据表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |
| 3 | 断言存在分页统计 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-pagination__total 可见性符合预期(True) |
| 4 | 断言列表含质量字段 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '质量' |
| 5 | 断言列表含时间字段 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '时间' |

</details>

| ✅ PASS | DQ-02 | DQ-02 点位查询-按名称检索 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→点位查询。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/tagsSnapshot），引用已更新 |
| 2 | 断言存在名称检索输入框 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-input__inner 可见性符合预期(True) |
| 3 | 点击查询按钮 | `click_by_text` | ✅ | [iframe] [ClickByText] [点击成功]: 查询 |
| 4 | 断言查询后表格仍可见 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |

</details>

| ✅ PASS | DQ-03 | DQ-03 点位查询-空结果不报错 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→点位查询。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/tagsSnapshot），引用已更新 |
| 2 | 断言存在采集源筛选维度 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '采集源' |
| 3 | 点击查询按钮 | `click_by_text` | ✅ | [iframe] [ClickByText] [点击成功]: 查询 |
| 4 | 断言无结果时分页统计仍可见 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-pagination__total 可见性符合预期(True) |

</details>

| ❌ FAIL | DQ-08 | DQ-08 点位查询-按名称检索输入框（文档 §4.2 要求） | 步骤2 断言存在按名称检索的输入框 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '名称', 实际为 '采集源 标签点 质量 查询结果导出 序号	标签点 	值	质量 	原始时间	采集时间… |

<details><summary>步骤明细（3 步，失败 1 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→点位查询。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/tagsSnapshot），引用已更新 |
| 2 | 断言存在按名称检索的输入框 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '名称', 实际为 '采集源 标签点 质量 查询结果导出 序号	标签点 	值	质量 	原始时间	采集时间 1 	 ns=2;s=C.D.TAG2 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   2 	 ns=2;s=C.D.TAG3 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   3 	 ns=2;s=C.D.TAG4 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   4 	 ns=2;s=C.D.TAG5 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   5 	 ns=2;s=C.D.TAG6 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   6 	 ns=2;s=C.D.TAG7 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   7 	 ns=2;s=C.D.TAG8 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   8 	 ns=2;s=C.D.TAG9 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   9 	 ns=2;s=C.D.TAG10 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   10 	 ns=2;s=C.D.TAG11 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   11 	 ns=2;s=C.D.TAG12 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   12 	 ns=2;s=C.D.TAG13 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   13 	 ns=2;s=C.D.TAG14 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   14 	 ns=2;s=C.D.TAG15 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   15 	 ns=2;s=C.D.TAG16 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   16 	 ns=2;s=C.D.TAG17 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   17 	 ns=2;s=C.D.TAG18 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   18 	 ns=2;s=C.D.TAG19 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   19 	 ns=2;s=C.D.TAG20 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   20 	 ns=2;s=C.D.TAG21 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   21 	 ns=2;s=C.D.TAG22 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   22 	 ns=2;s=C.D.TAG23 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   23 	 ns=2;s=C.D.TAG24 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   24 	 ns=2;s=C.D.TAG25 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   25 	 ns=2;s=C.D.TAG26 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   26 	 ns=2;s=C.D.TAG27 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   27 	 ns=2;s=C.D.TAG28 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   28 	 ns=2;s=C.D.TAG29 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   29 	 ns=2;s=C.D.TAG30 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   30 	 ns=2;s=C.D.TAG31 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   31 	 ns=2;s=C.D.TAG32 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   32 	 ns=2;s=C.D.TAG33 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   33 	 ns=2;s=C.D.TAG34 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   34 	 ns=2;s=C.D.TAG35 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   35 	 ns=2;s=C.D.TAG36 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   36 	 ns=2;s=C.D.TAG37 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   37 	 ns=2;s=C.D.TAG38 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   38 	 ns=2;s=C.D.TAG39 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   39 	 ns=2;s=C.D.TAG40 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   40 	 ns=2;s=C.D.TAG41 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   41 	 ns=2;s=C.D.TAG42 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   42 	 ns=2;s=C.D.TAG43 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   43 	 ns=2;s=C.D.TAG44 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   44 	 ns=2;s=C.D.TAG45 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   45 	 ns=2;s=C.D.TAG46 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   46 	 ns=2;s=C.D.TAG47 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   47 	 ns=2;s=C.D.TAG48 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   48 	 ns=2;s=C.D.TAG49 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   49 	 ns=2;s=C.D.TAG50 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43   50 	 ns=2;s=C.D.TAG51 	 29.838315963745117 	 Good 	 2026-10-29 19:43:46 	 2026-10-29 19:44:43 共 5000 条 123456100 前往页' |
| 3 | 断言展示点位原始时间与采集时间 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '采集时间' |

</details>

| ✅ PASS | DQ-04 | DQ-04 历史查询-时间范围与快捷区间 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→历史查询。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame408']]），URL: https://192.168.18.136/scwg/#/history?ts=1793274299000 |
| 2 | 断言含快捷区间最近1小时 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '最近1小时' |
| 3 | 断言含时间范围输入 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-date-editor input, .el-range-input 可见性符合预期(True) |

</details>

| ✅ PASS | DQ-05 | DQ-05 历史查询-取数间隔粒度 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→历史查询。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/history），引用已更新 |
| 2 | 断言含取数间隔设置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '间隔' |

</details>

| ✅ PASS | DQ-06 | DQ-06 历史查询-图形与表格双形态 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→历史查询。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/history），引用已更新 |
| 2 | 断言提供图形展示形态 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '图形' |
| 3 | 断言提供数值表格形态 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '显示数值' |

</details>

| ✅ PASS | DQ-07 | DQ-07 标签点测试-导入与结果字段 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：pointtest | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→标签点测试。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame412']]），URL: https://192.168.18.136/scwg/#/pointtest?ts=1793274302000 |
| 2 | 断言存在导入采集点入口 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '导入采集点' |
| 3 | 断言提供模板下载 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '模板下载' |
| 4 | 断言提供开始测试与结果导出 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '开始测试' |

</details>

| ✅ PASS | AC-01 | AC-01 OPCDA采集-配置表单 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcdaColl | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→OPCDA采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame395']]），URL: https://192.168.18.136/scwg/#/daClientConnection?ts=1793274303000 |
| 2 | 断言采集客户端列表可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '客户端id' |
| 3 | 断言含客户端启用停用状态 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '启用' |
| 4 | 断言含点位关联入口 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '点位关联' |

</details>

| ✅ PASS | AC-02 | AC-02 OPCUA采集-配置表单 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcuaColl | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→OPCUA采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame398']]），URL: https://192.168.18.136/scwg/#/uaClientConnection?ts=1793274304000 |
| 2 | 断言采集客户端列表可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '客户端id' |
| 3 | 断言含服务发现地址配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '服务发现url' |
| 4 | 断言含事件关联入口 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '事件关联' |

</details>

| ✅ PASS | AC-03 | AC-03 MODBUS采集-配置表单 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusAcquisition | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→MODBUS采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame407']]），URL: https://192.168.18.136/iotweb/modbusAcquisition?ts=1793274305000 |
| 2 | 断言采集分组列表可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '采集频率' |
| 3 | 断言含备注列 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '备注' |

</details>

| ✅ PASS | AC-04 | AC-04 点位分组-名称/点数/采集周期 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_group_tags | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→点位分组。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame417']]），URL: https://192.168.18.136/scwg/#/uaClientCollect?ts=1793274306000 |
| 2 | 断言含采集周期列 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '周期' |
| 3 | 断言含点数列 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '点数' |

</details>

| ✅ PASS | AC-05 | AC-05 事件订阅-报警事件订阅配置 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：ua-event | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→事件订阅。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame423']]），URL: https://192.168.18.136/scwg/#/uaEvent?ts=1793274307000 |
| 2 | 断言订阅列表可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '节点id' |
| 3 | 断言可查看订阅详情 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '查看' |

</details>

| ✅ PASS | PB-01 | PB-01 OPCUA发布-配置表单 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_pub_opcua | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→OPCUA发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame394']]），URL: https://192.168.18.136/scwg/#/uaServerConfig?ts=1793274307000 |
| 2 | 断言发布服务端列表可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '服务端名称' |
| 3 | 断言含连接与会话配额 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '最大session数' |
| 4 | 断言含发布点位关联入口 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '点位关联' |

</details>

| ✅ PASS | PB-02 | PB-02 MQTT发布-配置表单 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：mqttPublishConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MQTT发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame399']]），URL: https://192.168.18.136/iotweb/mqttPublishConfig?ts=1793274308000 |
| 2 | 断言存在发布配置表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |
| 3 | 断言含代理地址配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '地址' |

</details>

| ✅ PASS | PB-03 | PB-03 MQTT发布规则-主题与规则 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：mqttPublishRule | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MQTT发布规则。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame404']]），URL: https://192.168.18.136/iotweb/mqttPublishRule?ts=1793274309000 |
| 2 | 断言存在规则表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |
| 3 | 断言含主题配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '主题' |

</details>

| ✅ PASS | PB-04 | PB-04 MODBUS发布-配置表单 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusPublishConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MODBUS发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame413']]），URL: https://192.168.18.136/iotweb/modbusPublishConfig?ts=1793274310000 |
| 2 | 断言发布从站列表可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '端口号' |
| 3 | 断言含发布规则入口 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '发布规则' |

</details>

| ✅ PASS | PB-05 | PB-05 MODBUS发布规则-规则配置 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusPublishRule | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MODBUS发布规则。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame415']]），URL: https://192.168.18.136/iotweb/modbusPublishRule?ts=1793274311000 |
| 2 | 断言存在规则表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |

</details>

| ❌ FAIL | PB-06 | PB-06 Windows兼容端-OPC DA回写能力 | 步骤2 断言发布配置内含 Windows 兼容端入口 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 'Windows', 实际为 '新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大s…；步骤3 断言发布配置内含 OPC DA 兼容说明 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 'DA', 实际为 '新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大sessio… |

<details><summary>步骤明细（3 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_pub_opcua | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→OPCUA发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame394']]），URL: https://192.168.18.136/scwg/#/uaServerConfig?ts=1793274312000 |
| 2 | 断言发布配置内含 Windows 兼容端入口 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 'Windows', 实际为 '新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大session数	最大订阅数	操作 1 	 ua1 	 否 	 10 	 	 10 	 	 点位关联 编辑 删除' |
| 3 | 断言发布配置内含 OPC DA 兼容说明 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 'DA', 实际为 '新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大session数	最大订阅数	操作 1 	 ua1 	 否 	 10 	 	 10 	 	 点位关联 编辑 删除' |

</details>

| ✅ PASS | AL-01 | AL-01 报警事件-查询列表 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmEventQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警事件。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame425']]），URL: https://192.168.18.136/scwg/#/alarmEventQuery?ts=1793274331000 |
| 2 | 断言存在报警事件表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |
| 3 | 断言存在分页统计 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-pagination__total 可见性符合预期(True) |

</details>

| ✅ PASS | AL-02 | AL-02 报警事件-按条件检索 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmEventQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警事件。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/alarmEventQuery），引用已更新 |
| 2 | 断言存在条件输入框 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-input__inner 可见性符合预期(True) |
| 3 | 点击查询按钮 | `click_by_text` | ✅ | [iframe] [ClickByText] [点击成功]: 查询 |
| 4 | 断言查询后事件表格可见 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |

</details>

| ✅ PASS | AL-03 | AL-03 报警历史-历史查询 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmHistoryQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警历史。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame426']]），URL: https://192.168.18.136/scwg/#/alarmHistoryQuery?ts=1793274334000 |
| 2 | 断言存在历史表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |
| 3 | 断言存在时间范围选择 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-date-editor input, .el-range-input 可见性符合预期(True) |

</details>

| ✅ PASS | AL-04 | AL-04 报警规则-阈值触发配置 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警规则。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame427']]），URL: https://192.168.18.136/scwg/#/alarmRuleConfig?ts=1793274335000 |
| 2 | 断言系统监控阈值配置可见 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 'CPU告警阈值' |
| 3 | 断言含磁盘告警阈值 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '磁盘告警阈值' |
| 4 | 断言含告警启用开关 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '是否启用' |

</details>

| ❌ FAIL | AL-05 | AL-05 报警规则-防抖机制（持续N分钟超标才触发） | 步骤3 断言含持续时间单位说明 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '分钟', 实际为 '系统监控阈值配置  CPU告警阈值(%) 内存告警阈值(%) 磁盘告警阈值(%) … |

<details><summary>步骤明细（3 步，失败 1 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警规则。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/alarmRuleConfig），引用已更新 |
| 2 | 断言含防抖/持续时间配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '防抖' |
| 3 | 断言含持续时间单位说明 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '分钟', 实际为 '系统监控阈值配置  CPU告警阈值(%) 内存告警阈值(%) 磁盘告警阈值(%) 防抖时间(秒) 接收流量告警阈值(MB/s) 发送流量告警阈值(MB/s) 是否启用 防抖启用 保存  业务报警配置  OPC UA采集报警 OPC DA采集报警 保存' |

</details>

| ❌ FAIL | AL-06 | AL-06 报警规则-系统资源与业务报警覆盖 | 步骤5 断言支持发布状态业务告警 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '发布', 实际为 '系统监控阈值配置  CPU告警阈值(%) 内存告警阈值(%) 磁盘告警阈值(%) … |

<details><summary>步骤明细（5 步，失败 1 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警规则。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/alarmRuleConfig），引用已更新 |
| 2 | 断言支持 CPU 资源告警 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 'CPU' |
| 3 | 断言支持磁盘资源告警 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '磁盘' |
| 4 | 断言支持采集状态业务告警 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '采集' |
| 5 | 断言支持发布状态业务告警 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '发布', 实际为 '系统监控阈值配置  CPU告警阈值(%) 内存告警阈值(%) 磁盘告警阈值(%) 防抖时间(秒) 接收流量告警阈值(MB/s) 发送流量告警阈值(MB/s) 是否启用 防抖启用 保存  业务报警配置  OPC UA采集报警 OPC DA采集报警 保存' |

</details>

| ✅ PASS | LG-01 | LG-01 操作日志-审计流水 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→操作日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame393']]），URL: https://192.168.18.136/scwg/#/systemLog?ts=1793274356000 |
| 2 | 断言审计字段齐全 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '功能模块' |
| 3 | 断言含操作类型与消息内容 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '消息内容' |

</details>

| ✅ PASS | LG-02 | LG-02 操作日志-按关键字检索 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→操作日志。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/systemLog），引用已更新 |
| 2 | 断言存在日志检索输入框 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-input__inner 可见性符合预期(True) |

</details>

| ✅ PASS | LG-03 | LG-03 业务日志-业务流水 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_businesslog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→业务日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame397']]），URL: https://192.168.18.136/scwg/#/businessLog?ts=1793274358000 |
| 2 | 断言存在业务日志表格 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |

</details>

| ✅ PASS | LG-05 | LG-05 操作日志-审计流水留痕取证 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→操作日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame393']]），URL: https://192.168.18.136/scwg/#/systemLog?ts=1793274359000 |
| 2 | 读取操作日志页正文取证 | `get_text` | ✅ | 时间范围 - 功能模块 对象名称 操作类型 消息内容状态 查询重置导出 序号	时间	功能模块	对象名称	操作类型	状态	消息内容 1 	 2026-10-29 19:32:30 	 MQTT订阅规则 	 mqtt_pub 	 启用 	 成功 	 [System] 启用Mqtt发布端 [mqtt_pub] 成功   2 	 2026-10-29 19:03:03 	 MQTT订阅规则 	 mqtt_pub 	 禁用 	 成功 	 [System] 禁用Mqtt发布端 [mqtt_pub] 成功   3 	 2026-10-29 19:02:22 	 MQTT订阅规则 	 mqtt_pub 	 启用 	 成功 	 [System] 启用Mqtt发布端 [mqtt_pub] 成功   4 	 2026-10-29 18:48:22 	 MQTT订阅规则 	 mqtt_pub 	 禁用 	 成功 	 [System] 禁用Mqtt发布端 [mqtt_pub] 成功   5 	 2026-10-29 18:47:41 	 MQTT订阅规则 	 mqtt_pub 	 启用 	 成功 	 [System] 启用Mqtt发布端 [mqtt_pub] 成功   6 	 2026-10-29 18:43:21 	 MQTT订阅规则 	 mqtt_pub 	 禁用 	 成功 	 [System] 禁用Mqtt发布端 [mqtt_pub] 成功   7 	 2026-10-29 18:42:36 	 MQTT订阅规则 	 mqtt_pub 	 启用 	 成功 	 [System] 启用Mqtt发布端 [mqtt_pub] 成功   8 	 2026-10-29 18:41:46 	 MQTT订阅规则 	 mqtt_pub 	 禁用 	 成功 	 [System] 禁用Mqtt发布端 [mqtt_pub] 成功   9 	 2026-10-29 18:41:05 	 MQTT订阅规则 	 mqtt_pub 	 启用 	 成功 	 [System] 启用Mqtt发布端 [mqtt_pub] 成功   10 	 2026-10-29 18:36:45 	 MQTT订阅规则 	 mqtt_pub 	 禁用 	 成功 	 [System] 禁用Mqtt发布端 [mqtt_pub] 成功 共 42 条 12345 |

</details>

| ✅ PASS | LG-04 | LG-04 日志下载-离线留痕 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_logDownload | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→日志下载。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame416']]），URL: https://192.168.18.136/scwg/#/newLogDownload?ts=1793274360000 |
| 2 | 断言含下载能力 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '下载' |

</details>

| ✅ PASS | DM-01 | DM-01 系统状态-资源使用率历史曲线 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→系统状态。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame392']]），URL: https://192.168.18.136/scwg/#/historyData?ts=1793274361000 |
| 2 | 断言含 CPU 使用率曲线 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 'CPU使用率(%)' |
| 3 | 断言含内存使用率曲线 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '内存使用率(%)' |
| 4 | 断言含磁盘写入总量曲线 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '磁盘写入总量' |

</details>

| ✅ PASS | DM-02 | DM-02 系统状态-上下位机维度可分别查看 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→系统状态。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/historyData），引用已更新 |
| 2 | 断言可区分上位机 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '上位机' |
| 3 | 断言可区分下位机 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '下位机' |

</details>

| ✅ PASS | DM-03 | DM-03 基础配置-设备名称与网络 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_jcpz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→基础配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame400']]），URL: https://192.168.18.136/scwg/#/deviceManagement?ts=1793274365000 |
| 2 | 断言含设备名称配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '名称' |
| 3 | 断言含上位机网络配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '上位机网络配置' |
| 4 | 断言含下位机网络配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '下位机网络配置' |

</details>

| ✅ PASS | DM-04 | DM-04 基础配置-时间同步 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_jcpz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→基础配置。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/deviceManagement），引用已更新 |
| 2 | 断言含时钟同步设置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '时钟同步设置' |

</details>

| ✅ PASS | DM-05 | DM-05 平台配置-接入管控平台 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→平台配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame406']]），URL: https://192.168.18.136/scwg/#/platform?ts=1793274367000 |
| 2 | 断言含管控平台地址配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '平台' |
| 3 | 断言含设备标识配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '设备' |

</details>

| ✅ PASS | DM-06 | DM-06 备份还原-备份/还原/恢复出厂 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_reset | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→备份还原。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame418']]），URL: https://192.168.18.136/scwg/#/backupRestore?ts=1793274368000 |
| 2 | 断言含备份能力 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '备份' |
| 3 | 断言含还原能力 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '还原' |
| 4 | 断言含恢复出厂设置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '出厂' |

</details>

| ✅ PASS | DM-07 | DM-07 双机热备-主备配置 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_hotbak | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→双机热备。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame422']]），URL: https://192.168.18.136/scwg/#/hotStandby?ts=1793274369000 |
| 2 | 断言含热备配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '热备' |

</details>

| ✅ PASS | DM-08 | DM-08 访问控制-五元组精细控制 |  |

<details><summary>步骤明细（5 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_fwkz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→访问控制。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame424']]），URL: https://192.168.18.136/scwg/#/accessControl?ts=1793274370000 |
| 2 | 切换到安全规则页签 | `click_by_text` | ✅ | [iframe] [ClickByText] [点击成功]: 安全规则 |
| 3 | 断言含源 IP 维度 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '源' |
| 4 | 断言含目的端口维度 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '端口' |
| 5 | 断言含传输协议维度 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '协议' |

</details>

| ✅ PASS | DM-09 | DM-09 访问控制-白名单 IP 管理 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_fwkz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→访问控制。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/accessControl），引用已更新 |
| 2 | 断言含白名单能力 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '白名单' |

</details>

| ❌ FAIL | SM-01 | SM-01 系统管理-租户隔离 | 步骤1 切换页签：ZHLB → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：录制步骤失败: 错误：在导航地图中找不到名为 [系统管理→租户→租户列表] 的菜单。；步骤3 断言含租户标识 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '租户', 实际为 '访问控制 当前启用状态: 是否开启: 说明：开启时白名单和安全规则生效，禁用时配置… |

<details><summary>步骤明细（3 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：ZHLB | `quick_navigate` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：录制步骤失败: 错误：在导航地图中找不到名为 [系统管理→租户→租户列表] 的菜单。 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言含租户标识 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '租户', 实际为 '访问控制 当前启用状态: 是否开启: 说明：开启时白名单和安全规则生效，禁用时配置不再生效 是否重置: 重置规则 说明：重置规则将清空白名单和安全规则配置 白名单IP管理安全规则 添加可信IP 序号	IP地址/IP段	类型	描述	创建时间	更新时间	 暂无数据 						操作 共 0 条 1 前往页 配置工具访问控制 允许所有 说明： 允许所有：将清除配置工具访问规则，允许所有IP访问 增加规则后只有规则内的IP可以访问配置工具 添加可信IP 序号	IP地址/IP段	类型	描述	创建时间	更新时间	 暂无数据 						操作 前往页' |

</details>

| ✅ PASS | SM-02 | SM-02 版本信息-版本与授权可追溯 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame396']]），URL: https://192.168.18.136/scwg/#/generalize?ts=1793274388000 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言概览页含版本信息 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '版本' |

</details>

| ✅ PASS | SC-01 | SC-01 场景一-数据一致性：网关侧可读取采集点位质量 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→点位查询。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame403']]），URL: https://192.168.18.136/scwg/#/tagsSnapshot?ts=1793274389000 |
| 2 | 断言可读取点位质量 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '质量' |
| 3 | 断言可读取点位采集时间 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '时间' |

</details>

| ❌ FAIL | SC-02 | SC-02 场景一-数据一致性：平台同步开关与发布状态可见 | 步骤4 断言发布侧可见运行状态 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '状态', 实际为 '新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大sessio… |

<details><summary>步骤明细（4 步，失败 1 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→平台配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame406']]），URL: https://192.168.18.136/scwg/#/platform?ts=1793274390000 |
| 2 | 断言含平台同步开关 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '同步' |
| 3 | 切换页签：scwg_pub_opcua | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→OPCUA发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame394']]），URL: https://192.168.18.136/scwg/#/uaServerConfig?ts=1793274391000 |
| 4 | 断言发布侧可见运行状态 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '状态', 实际为 '新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大session数	最大订阅数	操作 1 	 ua1 	 否 	 10 	 	 10 	 	 点位关联 编辑 删除' |

</details>

| ✅ PASS | SC-03 | SC-03 场景二-隔离压力：双机负载差值可观测 |  |

<details><summary>步骤明细（5 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→系统状态。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame392']]），URL: https://192.168.18.136/scwg/#/historyData?ts=1793274401000 |
| 2 | 断言含 CPU 使用率曲线 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 'CPU使用率(%)' |
| 3 | 断言含内存维度 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '内存' |
| 4 | 切换页签：scwg_group_tags | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→点位分组。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame417']]），URL: https://192.168.18.136/scwg/#/uaClientCollect?ts=1793274402000 |
| 5 | 断言可见点位规模统计 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '点数' |

</details>

| ❌ FAIL | SC-04 | SC-04 场景三-异常模拟：采集状态可判定 | 步骤3 断言概览含采集状态指标 → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '采集状态', 实际为 '设备信息 产品名称： 富岛工控安全数采网关 系統版本： V3.0.260612… |

<details><summary>步骤明细（5 步，失败 1 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame396']]），URL: https://192.168.18.136/scwg/#/generalize?ts=1793274403000 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言概览含采集状态指标 | `assert` | ⏭ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 '采集状态', 实际为 '设备信息 产品名称： 富岛工控安全数采网关 系統版本： V3.0.260612 开机时间： 2026-10-16 09:16:49 运行时间： 13天10小时29分钟38秒 系统时间： 2026-10-29 19:46:28 上位机系统状态 累计接收2.032TB 累计发送1.602TB 接收速度2.286MB/s 发送速度1.86MB/s CPU使用率 2.8% 2.8% 内存使用率 44.6% 44.6% 总内存 15.6G 已使用 7.0G 磁盘使用率 18.9% 18.9% 总磁盘 250.7G 已使用 47.5G 通电时间 721天 写入总量 79.95 / 250T 下位机系统状态 累计接收198.894MB 累计发送175.047MB 接收速度0.332MB/s 发送速度0.273MB/s CPU使用率 0.3% 0.3% 内存使用率 35.3% 35.3% 总内存 7.8G 已使用 2.8G 磁盘使用率 16% 16% 总磁盘 250.6G 已使用 40.2G 通电时间 -- 写入总量 -- 采集发布状态 UA 发布 1 ua1 当前连接数: 1 当前会话数: 1 当前发布点数: 5000 上次更新时间: 2026-10-29 19:46:26 Mqtt 发布 1 mqtt_pub 当前发布点数: 2000 上次推送时间: 2026-10-29 19:46:27 Modbus 发布 1 md_pub 当前发布点数: 99 上次接收时间: 2026-10-29 19:46:25 UA 采集 1 UA采集185 当前采集点数: 5000 Good: 5000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 19:46:42 UA 采集 2 wincc 当前采集点数: 0 Good: 0 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: -- UA 采集 3 UAClient 当前采集点数: 3000 Good: 3000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 19:46:41 DA 采集 1 DA 当前采集点数: 5000 Good: 5000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 19:46:43 Modbus 采集 1 安全数采网关modbus 当前采集点数: 102 Good: 99 Bad: -- Uncertain: -- 不存在: 3 上次发送采集时间: 2026-10-29 19:46:41' |
| 4 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→操作日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame393']]），URL: https://192.168.18.136/scwg/#/systemLog?ts=1793274413000 |
| 5 | 断言操作日志可追溯异常事件 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |

</details>

| ✅ PASS | SC-05 | SC-05 场景三-异常模拟：磁盘/资源阈值告警与审计留痕 |  |

<details><summary>步骤明细（5 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警规则。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame427']]），URL: https://192.168.18.136/scwg/#/alarmRuleConfig?ts=1793274414000 |
| 2 | 断言含磁盘阈值告警项 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '磁盘' |
| 3 | 断言含阈值百分比语义 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '%' |
| 4 | 切换页签：scwg_alarmHistoryQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警历史。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame426']]），URL: https://192.168.18.136/scwg/#/alarmHistoryQuery?ts=1793274415000 |
| 5 | 断言报警历史可查 | `assert` | ✅ | [IFrame] [断言成功]: 元素 .el-table 可见性符合预期(True) |

</details>

| ✅ PASS | SC-06 | SC-06 场景四-国产化适配：版本与运行信息可追溯 |  |

<details><summary>步骤明细（4 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame396']]），URL: https://192.168.18.136/scwg/#/generalize?ts=1793274416000 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 断言可见版本号 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '版本' |
| 4 | 断言可见运行时长 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '运行' |

</details>

| ✅ PASS | SC-08 | SC-08 场景三-网关概览的采集发布状态取证 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已进入 系统概览。状态: [SwitchToIframe] iframe 已刷新（URL 未变: https://192.168.18.136/scwg/#/generalize），引用已更新 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 读取概览页正文取证 | `get_text` | ✅ | 设备信息 产品名称： 富岛工控安全数采网关 系統版本： V3.0.260612 开机时间： 2026-10-16 09:16:49 运行时间： 13天10小时29分钟52秒 系统时间： 2026-10-29 19:46:42 上位机系统状态 CPU使用率 -- 0% 内存使用率 -- 0% 总内存 0G 已使用 0G 磁盘使用率 -- 0% 总磁盘 0G 已使用 0G 通电时间 -- 写入总量 -- 下位机系统状态 CPU使用率 -- 0% 内存使用率 -- 0% 总内存 0G 已使用 0G 磁盘使用率 -- 0% 总磁盘 0G 已使用 0G 通电时间 -- 写入总量 -- 采集发布状态 UA 发布 1 ua1 当前连接数: 1 当前会话数: 1 当前发布点数: 5000 上次更新时间: 2026-10-29 19:46:41 Mqtt 发布 1 mqtt_pub 当前发布点数: 2000 上次推送时间: 2026-10-29 19:46:42 Modbus 发布 1 md_pub 当前发布点数: 99 上次接收时间: 2026-10-29 19:46:40 UA 采集 1 UA采集185 当前采集点数: 5000 Good: 5000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 19:46:57 UA 采集 2 wincc 当前采集点数: 0 Good: 0 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: -- UA 采集 3 UAClient 当前采集点数: 3000 Good: 3000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 19:46:56 DA 采集 1 DA 当前采集点数: 5000 Good: 5000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 19:46:58 Modbus 采集 1 安全数采网关modbus 当前采集点数: 102 Good: 99 Bad: -- Uncertain: -- 不存在: 3 上次发送采集时间: 2026-10-29 19:46:56 |

</details>

| ✅ PASS | SC-07 | SC-07 场景一-管控平台联动入口（网关侧缺口核查） |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→平台配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame406']]），URL: https://192.168.18.136/scwg/#/platform?ts=1793274418000 |
| 2 | 断言含管控平台地址配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '平台' |
| 3 | 断言含设备标识配置 | `assert` | ✅ | [IFrame] [断言成功]: 文本包含 '设备' |

</details>

