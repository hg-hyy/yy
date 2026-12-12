# 被测系统（https://192.168.18.149/login）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**52**　全通过：**0**　有失败项：**52**
- 步骤总数：**175**　通过：**0**　失败：**175**　跳过：**0**　未执行：**175**
- 生成时间：2026-10-29 19:34:04

> ⚠ **全部步骤均未执行**：执行链在登录/前置阶段就终止了（站点不可达、口令失效、浏览器未就绪）。这份报告不代表被测系统质量，请先排查环境。

## 用例结果

| 结果 | 用例编号 | 用例名称 | 失败摘要 |
|------|----------|----------|----------|
| ❌ FAIL | OV-01 | OV-01 系统概览-设备信息区块 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 断言概览页含设备信息区块 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言概览页含设备信息区块 | `assert` | ⏳ 未执行 |  |
| 4 | 断言概览页含系统状态区块 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | OV-02 | OV-02 系统概览-上下位机双值指标 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 断言概览页含 CPU 指标 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言概览页含 CPU 指标 | `assert` | ⏳ 未执行 |  |
| 4 | 断言概览页含内存指标 | `assert` | ⏳ 未执行 |  |
| 5 | 断言概览页标注上位机维度 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | OV-03 | OV-03 系统概览-采集发布状态 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 断言概览页含采集相关统计 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言概览页含采集相关统计 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-01 | DQ-01 点位查询-列表与分页 | 步骤1 切换页签：tagsSnapshot → ；步骤2 断言存在数据表格 → ；步骤3 断言存在分页统计 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在数据表格 | `assert` | ⏳ 未执行 |  |
| 3 | 断言存在分页统计 | `assert` | ⏳ 未执行 |  |
| 4 | 断言列表含质量字段 | `assert` | ⏳ 未执行 |  |
| 5 | 断言列表含时间字段 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-02 | DQ-02 点位查询-按名称检索 | 步骤1 切换页签：tagsSnapshot → ；步骤2 断言存在名称检索输入框 → ；步骤3 点击查询按钮 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在名称检索输入框 | `assert` | ⏳ 未执行 |  |
| 3 | 点击查询按钮 | `click_by_text` | ⏳ 未执行 |  |
| 4 | 断言查询后表格仍可见 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-03 | DQ-03 点位查询-空结果不报错 | 步骤1 切换页签：tagsSnapshot → ；步骤2 断言存在采集源筛选维度 → ；步骤3 点击查询按钮 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在采集源筛选维度 | `assert` | ⏳ 未执行 |  |
| 3 | 点击查询按钮 | `click_by_text` | ⏳ 未执行 |  |
| 4 | 断言无结果时分页统计仍可见 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-08 | DQ-08 点位查询-按名称检索输入框（文档 §4.2 要求） | 步骤1 切换页签：tagsSnapshot → ；步骤2 断言存在按名称检索的输入框 → ；步骤3 断言展示点位原始时间与采集时间 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在按名称检索的输入框 | `assert` | ⏳ 未执行 |  |
| 3 | 断言展示点位原始时间与采集时间 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-04 | DQ-04 历史查询-时间范围与快捷区间 | 步骤1 切换页签：scwg_sjcx_historySearch → ；步骤2 断言含快捷区间最近1小时 → ；步骤3 断言含时间范围输入 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含快捷区间最近1小时 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含时间范围输入 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-05 | DQ-05 历史查询-取数间隔粒度 | 步骤1 切换页签：scwg_sjcx_historySearch → ；步骤2 断言含取数间隔设置 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含取数间隔设置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-06 | DQ-06 历史查询-图形与表格双形态 | 步骤1 切换页签：scwg_sjcx_historySearch → ；步骤2 断言提供图形展示形态 → ；步骤3 断言提供数值表格形态 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言提供图形展示形态 | `assert` | ⏳ 未执行 |  |
| 3 | 断言提供数值表格形态 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DQ-07 | DQ-07 标签点测试-导入与结果字段 | 步骤1 切换页签：pointtest → ；步骤2 断言存在导入采集点入口 → ；步骤3 断言提供模板下载 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：pointtest | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在导入采集点入口 | `assert` | ⏳ 未执行 |  |
| 3 | 断言提供模板下载 | `assert` | ⏳ 未执行 |  |
| 4 | 断言提供开始测试与结果导出 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AC-01 | AC-01 OPCDA采集-配置表单 | 步骤1 切换页签：scwg_cjpz_opcdaColl → ；步骤2 断言采集客户端列表可见 → ；步骤3 断言含客户端启用停用状态 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcdaColl | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言采集客户端列表可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含客户端启用停用状态 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含点位关联入口 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AC-02 | AC-02 OPCUA采集-配置表单 | 步骤1 切换页签：scwg_cjpz_opcuaColl → ；步骤2 断言采集客户端列表可见 → ；步骤3 断言含服务发现地址配置 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcuaColl | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言采集客户端列表可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含服务发现地址配置 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含事件关联入口 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AC-03 | AC-03 MODBUS采集-配置表单 | 步骤1 切换页签：modbusAcquisition → ；步骤2 断言采集分组列表可见 → ；步骤3 断言含备注列 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusAcquisition | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言采集分组列表可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含备注列 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AC-04 | AC-04 点位分组-名称/点数/采集周期 | 步骤1 切换页签：scwg_group_tags → ；步骤2 断言含采集周期列 → ；步骤3 断言含点数列 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_group_tags | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含采集周期列 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含点数列 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AC-05 | AC-05 事件订阅-报警事件订阅配置 | 步骤1 切换页签：ua-event → ；步骤2 断言订阅列表可见 → ；步骤3 断言可查看订阅详情 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：ua-event | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言订阅列表可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言可查看订阅详情 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | PB-01 | PB-01 OPCUA发布-配置表单 | 步骤1 切换页签：scwg_pub_opcua → ；步骤2 断言发布服务端列表可见 → ；步骤3 断言含连接与会话配额 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_pub_opcua | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言发布服务端列表可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含连接与会话配额 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含发布点位关联入口 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | PB-02 | PB-02 MQTT发布-配置表单 | 步骤1 切换页签：mqttPublishConfig → ；步骤2 断言存在发布配置表格 → ；步骤3 断言含代理地址配置 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：mqttPublishConfig | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在发布配置表格 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含代理地址配置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | PB-03 | PB-03 MQTT发布规则-主题与规则 | 步骤1 切换页签：mqttPublishRule → ；步骤2 断言存在规则表格 → ；步骤3 断言含主题配置 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：mqttPublishRule | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在规则表格 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含主题配置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | PB-04 | PB-04 MODBUS发布-配置表单 | 步骤1 切换页签：modbusPublishConfig → ；步骤2 断言发布从站列表可见 → ；步骤3 断言含发布规则入口 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusPublishConfig | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言发布从站列表可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含发布规则入口 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | PB-05 | PB-05 MODBUS发布规则-规则配置 | 步骤1 切换页签：modbusPublishRule → ；步骤2 断言存在规则表格 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusPublishRule | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在规则表格 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | PB-06 | PB-06 Windows兼容端-OPC DA回写能力 | 步骤1 切换页签：scwg_pub_opcua → ；步骤2 断言发布配置内含 Windows 兼容端入口 → ；步骤3 断言发布配置内含 OPC DA 兼容说明 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_pub_opcua | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言发布配置内含 Windows 兼容端入口 | `assert` | ⏳ 未执行 |  |
| 3 | 断言发布配置内含 OPC DA 兼容说明 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AL-01 | AL-01 报警事件-查询列表 | 步骤1 切换页签：scwg_alarmEventQuery → ；步骤2 断言存在报警事件表格 → ；步骤3 断言存在分页统计 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmEventQuery | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在报警事件表格 | `assert` | ⏳ 未执行 |  |
| 3 | 断言存在分页统计 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AL-02 | AL-02 报警事件-按条件检索 | 步骤1 切换页签：scwg_alarmEventQuery → ；步骤2 断言存在条件输入框 → ；步骤3 点击查询按钮 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmEventQuery | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在条件输入框 | `assert` | ⏳ 未执行 |  |
| 3 | 点击查询按钮 | `click_by_text` | ⏳ 未执行 |  |
| 4 | 断言查询后事件表格可见 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AL-03 | AL-03 报警历史-历史查询 | 步骤1 切换页签：scwg_alarmHistoryQuery → ；步骤2 断言存在历史表格 → ；步骤3 断言存在时间范围选择 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmHistoryQuery | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在历史表格 | `assert` | ⏳ 未执行 |  |
| 3 | 断言存在时间范围选择 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AL-04 | AL-04 报警规则-阈值触发配置 | 步骤1 切换页签：scwg_alarmRuleConfig → ；步骤2 断言系统监控阈值配置可见 → ；步骤3 断言含磁盘告警阈值 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言系统监控阈值配置可见 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含磁盘告警阈值 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含告警启用开关 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AL-05 | AL-05 报警规则-防抖机制（持续N分钟超标才触发） | 步骤1 切换页签：scwg_alarmRuleConfig → ；步骤2 断言含防抖/持续时间配置 → ；步骤3 断言含持续时间单位说明 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含防抖/持续时间配置 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含持续时间单位说明 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | AL-06 | AL-06 报警规则-系统资源与业务报警覆盖 | 步骤1 切换页签：scwg_alarmRuleConfig → ；步骤2 断言支持 CPU 资源告警 → ；步骤3 断言支持磁盘资源告警 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言支持 CPU 资源告警 | `assert` | ⏳ 未执行 |  |
| 3 | 断言支持磁盘资源告警 | `assert` | ⏳ 未执行 |  |
| 4 | 断言支持采集状态业务告警 | `assert` | ⏳ 未执行 |  |
| 5 | 断言支持发布状态业务告警 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | LG-01 | LG-01 操作日志-审计流水 | 步骤1 切换页签：scwg_rzsj_optlog → ；步骤2 断言审计字段齐全 → ；步骤3 断言含操作类型与消息内容 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言审计字段齐全 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含操作类型与消息内容 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | LG-02 | LG-02 操作日志-按关键字检索 | 步骤1 切换页签：scwg_rzsj_optlog → ；步骤2 断言存在日志检索输入框 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在日志检索输入框 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | LG-03 | LG-03 业务日志-业务流水 | 步骤1 切换页签：scwg_rzsj_businesslog → ；步骤2 断言存在业务日志表格 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_businesslog | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言存在业务日志表格 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | LG-05 | LG-05 操作日志-审计流水留痕取证 | 步骤1 切换页签：scwg_rzsj_optlog → ；步骤2 读取操作日志页正文取证 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 读取操作日志页正文取证 | `get_text` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | LG-04 | LG-04 日志下载-离线留痕 | 步骤1 切换页签：scwg_rzsj_logDownload → ；步骤2 断言含下载能力 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_logDownload | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含下载能力 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-01 | DM-01 系统状态-资源使用率历史曲线 | 步骤1 切换页签：scwg_sbgl_sys_state → ；步骤2 断言含 CPU 使用率曲线 → ；步骤3 断言含内存使用率曲线 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含 CPU 使用率曲线 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含内存使用率曲线 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含磁盘写入总量曲线 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-02 | DM-02 系统状态-上下位机维度可分别查看 | 步骤1 切换页签：scwg_sbgl_sys_state → ；步骤2 断言可区分上位机 → ；步骤3 断言可区分下位机 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言可区分上位机 | `assert` | ⏳ 未执行 |  |
| 3 | 断言可区分下位机 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-03 | DM-03 基础配置-设备名称与网络 | 步骤1 切换页签：scwg_sbgl_jcpz → ；步骤2 断言含设备名称配置 → ；步骤3 断言含上位机网络配置 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_jcpz | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含设备名称配置 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含上位机网络配置 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含下位机网络配置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-04 | DM-04 基础配置-时间同步 | 步骤1 切换页签：scwg_sbgl_jcpz → ；步骤2 断言含时钟同步设置 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_jcpz | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含时钟同步设置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-05 | DM-05 平台配置-接入管控平台 | 步骤1 切换页签：scwg_sbgl_platform → ；步骤2 断言含管控平台地址配置 → ；步骤3 断言含设备标识配置 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含管控平台地址配置 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含设备标识配置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-06 | DM-06 备份还原-备份/还原/恢复出厂 | 步骤1 切换页签：scwg_sbgl_reset → ；步骤2 断言含备份能力 → ；步骤3 断言含还原能力 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_reset | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含备份能力 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含还原能力 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含恢复出厂设置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-07 | DM-07 双机热备-主备配置 | 步骤1 切换页签：scwg_sbgl_hotbak → ；步骤2 断言含热备配置 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_hotbak | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含热备配置 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-08 | DM-08 访问控制-五元组精细控制 | 步骤1 切换页签：scwg_sbgl_fwkz → ；步骤2 切换到安全规则页签 → ；步骤3 断言含源 IP 维度 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_fwkz | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切换到安全规则页签 | `click_by_text` | ⏳ 未执行 |  |
| 3 | 断言含源 IP 维度 | `assert` | ⏳ 未执行 |  |
| 4 | 断言含目的端口维度 | `assert` | ⏳ 未执行 |  |
| 5 | 断言含传输协议维度 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | DM-09 | DM-09 访问控制-白名单 IP 管理 | 步骤1 切换页签：scwg_sbgl_fwkz → ；步骤2 断言含白名单能力 →  |

<details><summary>步骤明细（2 步，失败 2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_fwkz | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含白名单能力 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SM-01 | SM-01 系统管理-租户隔离 | 步骤1 切换页签：ZHLB → ；步骤2 切回主框架 → ；步骤3 断言含租户标识 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：ZHLB | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言含租户标识 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SM-02 | SM-02 版本信息-版本与授权可追溯 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 断言概览页含版本信息 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言概览页含版本信息 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-01 | SC-01 场景一-数据一致性：网关侧可读取采集点位质量 | 步骤1 切换页签：tagsSnapshot → ；步骤2 断言可读取点位质量 → ；步骤3 断言可读取点位采集时间 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言可读取点位质量 | `assert` | ⏳ 未执行 |  |
| 3 | 断言可读取点位采集时间 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-02 | SC-02 场景一-数据一致性：平台同步开关与发布状态可见 | 步骤1 切换页签：scwg_sbgl_platform → ；步骤2 断言含平台同步开关 → ；步骤3 切换页签：scwg_pub_opcua →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含平台同步开关 | `assert` | ⏳ 未执行 |  |
| 3 | 切换页签：scwg_pub_opcua | `quick_navigate` | ⏳ 未执行 |  |
| 4 | 断言发布侧可见运行状态 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-03 | SC-03 场景二-隔离压力：双机负载差值可观测 | 步骤1 切换页签：scwg_sbgl_sys_state → ；步骤2 断言含 CPU 使用率曲线 → ；步骤3 断言含内存维度 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含 CPU 使用率曲线 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含内存维度 | `assert` | ⏳ 未执行 |  |
| 4 | 切换页签：scwg_group_tags | `quick_navigate` | ⏳ 未执行 |  |
| 5 | 断言可见点位规模统计 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-04 | SC-04 场景三-异常模拟：采集状态可判定 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 断言概览含采集状态指标 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言概览含采集状态指标 | `assert` | ⏳ 未执行 |  |
| 4 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ⏳ 未执行 |  |
| 5 | 断言操作日志可追溯异常事件 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-05 | SC-05 场景三-异常模拟：磁盘/资源阈值告警与审计留痕 | 步骤1 切换页签：scwg_alarmRuleConfig → ；步骤2 断言含磁盘阈值告警项 → ；步骤3 断言含阈值百分比语义 →  |

<details><summary>步骤明细（5 步，失败 5 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含磁盘阈值告警项 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含阈值百分比语义 | `assert` | ⏳ 未执行 |  |
| 4 | 切换页签：scwg_alarmHistoryQuery | `quick_navigate` | ⏳ 未执行 |  |
| 5 | 断言报警历史可查 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-06 | SC-06 场景四-国产化适配：版本与运行信息可追溯 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 断言可见版本号 →  |

<details><summary>步骤明细（4 步，失败 4 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 断言可见版本号 | `assert` | ⏳ 未执行 |  |
| 4 | 断言可见运行时长 | `assert` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-08 | SC-08 场景三-网关概览的采集发布状态取证 | 步骤1 切换页签：scwg_sysgailang → ；步骤2 切回主框架 → ；步骤3 读取概览页正文取证 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 切回主框架 | `switch_to_main_frame` | ⏳ 未执行 |  |
| 3 | 读取概览页正文取证 | `get_text` | ⏳ 未执行 |  |

</details>

| ❌ FAIL | SC-07 | SC-07 场景一-管控平台联动入口（网关侧缺口核查） | 步骤1 切换页签：scwg_sbgl_platform → ；步骤2 断言含管控平台地址配置 → ；步骤3 断言含设备标识配置 →  |

<details><summary>步骤明细（3 步，失败 3 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ⏳ 未执行 |  |
| 2 | 断言含管控平台地址配置 | `assert` | ⏳ 未执行 |  |
| 3 | 断言含设备标识配置 | `assert` | ⏳ 未执行 |  |

</details>

