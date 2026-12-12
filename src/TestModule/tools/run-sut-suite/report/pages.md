# 数采网关（192.168.18.149）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**23**　通过：**23**　失败：**0**　未执行：**0**
- 生成时间：2026-10-29 08:44:02

## 用例结果

| 结果 | 用例编号 | 用例名称 | 错误信息 |
|------|----------|----------|----------|
| ✅ PASS | PAGE-01 | PAGE-01 概览页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已展开目录 系统概览 |
| 2 | 读取概览页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1532×928px — https://192.168.18.149/scwg/#/generalize?ts=1793234618000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-02 | PAGE-02 点位查询页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：tagsSnapshot | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→点位查询。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame617']]），URL: https://192.168.18.149/scwg/#/tagsSnapshot?ts=1793234618000 |
| 2 | 读取点位查询页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/tagsSnapshot?ts=1793234618000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、点位查询、历史查询、标签点测试、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-03 | PAGE-03 历史查询页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→历史查询。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame623']]），URL: https://192.168.18.149/scwg/#/history?ts=1793234620000 |
| 2 | 读取历史查询页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/history?ts=1793234620000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、点位查询、历史查询、标签点测试、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-04 | PAGE-04 标签点测试页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：pointtest | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→标签点测试。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame630']]），URL: https://192.168.18.149/scwg/#/pointtest?ts=1793234621000 |
| 2 | 读取标签点测试页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/pointtest?ts=1793234621000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、点位查询、历史查询、标签点测试、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-05 | PAGE-05 OPCDA采集页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcdaColl | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→OPCDA采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame611']]），URL: https://192.168.18.149/scwg/#/daClientConnection?ts=1793234622000 |
| 2 | 读取 OPCDA 采集页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/daClientConnection?ts=1793234622000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCDA采集、OPCUA采集、MODBUS采集、MODBUS连接、点位分组、事件订阅、个人信息、修改密码、版本说明、授权信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-06 | PAGE-06 OPCUA采集页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcuaColl | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→OPCUA采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame614']]），URL: https://192.168.18.149/scwg/#/uaClientConnection?ts=1793234623000 |
| 2 | 读取 OPCUA 采集页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/uaClientConnection?ts=1793234623000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCDA采集、OPCUA采集、MODBUS采集、MODBUS连接、点位分组、事件订阅、个人信息、修改密码、版本说明、授权信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-07 | PAGE-07 MODBUS采集页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusAcquisition | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→MODBUS采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame622']]），URL: https://192.168.18.149/iotweb/modbusAcquisition?ts=1793234624000 |
| 2 | 读取 MODBUS 采集页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/iotweb/modbusAcquisition?ts=1793234624000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCDA采集、OPCUA采集、MODBUS采集、MODBUS连接、点位分组、事件订阅、个人信息、修改密码、版本说明、授权信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-08 | PAGE-08 点位分组页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_group_tags | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→点位分组。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame632']]），URL: https://192.168.18.149/scwg/#/uaClientCollect?ts=1793234626000 |
| 2 | 读取点位分组页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/uaClientCollect?ts=1793234626000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCDA采集、OPCUA采集、MODBUS采集、MODBUS连接、点位分组、事件订阅、个人信息、修改密码、版本说明、授权信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-09 | PAGE-09 事件订阅页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：ua-event | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→事件订阅。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame638']]），URL: https://192.168.18.149/scwg/#/uaEvent?ts=1793234627000 |
| 2 | 读取事件订阅页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/uaEvent?ts=1793234627000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCDA采集、OPCUA采集、MODBUS采集、MODBUS连接、点位分组、事件订阅、个人信息、修改密码、版本说明、授权信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-10 | PAGE-10 OPCUA发布页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_pub_opcua | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→OPCUA发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame610']]），URL: https://192.168.18.149/scwg/#/uaServerConfig?ts=1793234628000 |
| 2 | 读取 OPCUA 发布页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/uaServerConfig?ts=1793234628000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCUA发布、MQTT发布、MQTT发布规则、MODBUS发布、MODBUS发布规则、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-11 | PAGE-11 MQTT发布页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：mqttPublishConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MQTT发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame612']]），URL: https://192.168.18.149/iotweb/mqttPublishConfig?ts=1793234629000 |
| 2 | 读取 MQTT 发布页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/iotweb/mqttPublishConfig?ts=1793234629000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCUA发布、MQTT发布、MQTT发布规则、MODBUS发布、MODBUS发布规则、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-12 | PAGE-12 MODBUS发布页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusPublishConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MODBUS发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame629']]），URL: https://192.168.18.149/iotweb/modbusPublishConfig?ts=1793234630000 |
| 2 | 读取 MODBUS 发布页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/iotweb/modbusPublishConfig?ts=1793234630000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、OPCUA发布、MQTT发布、MQTT发布规则、MODBUS发布、MODBUS发布规则、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-13 | PAGE-13 报警事件页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmEventQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警事件。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame640']]），URL: https://192.168.18.149/scwg/#/alarmEventQuery?ts=1793234631000 |
| 2 | 读取报警事件页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/alarmEventQuery?ts=1793234631000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、报警事件、报警历史、报警规则、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-14 | PAGE-14 报警历史页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmHistoryQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警历史。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame641']]），URL: https://192.168.18.149/scwg/#/alarmHistoryQuery?ts=1793234632000 |
| 2 | 读取报警历史页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/alarmHistoryQuery?ts=1793234632000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、报警事件、报警历史、报警规则、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-15 | PAGE-15 报警规则页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警规则。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame642']]），URL: https://192.168.18.149/scwg/#/alarmRuleConfig?ts=1793234633000 |
| 2 | 读取报警规则页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/alarmRuleConfig?ts=1793234633000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、报警事件、报警历史、报警规则、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-16 | PAGE-16 操作日志页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→操作日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame609']]），URL: https://192.168.18.149/scwg/#/systemLog?ts=1793234634000 |
| 2 | 读取操作日志页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/systemLog?ts=1793234634000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、操作日志、业务日志、日志下载、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-17 | PAGE-17 业务日志页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_businesslog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→业务日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame616']]），URL: https://192.168.18.149/scwg/#/businessLog?ts=1793234635000 |
| 2 | 读取业务日志页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/businessLog?ts=1793234635000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、操作日志、业务日志、日志下载、个人信息、修改密码、版本说明、授权信息、退出登录  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-18 | PAGE-18 系统状态页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→系统状态。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame607']]），URL: https://192.168.18.149/scwg/#/historyData?ts=1793234636000 |
| 2 | 读取系统状态页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/historyData?ts=1793234636000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、系统状态、设备配置、基础配置、设备控制、平台配置、设备类型、备份还原、双机热备、访问控制、个人信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-19 | PAGE-19 基础配置页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_jcpz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→基础配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame615']]），URL: https://192.168.18.149/scwg/#/deviceManagement?ts=1793234637000 |
| 2 | 读取基础配置页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/deviceManagement?ts=1793234637000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、系统状态、设备配置、基础配置、设备控制、平台配置、设备类型、备份还原、双机热备、访问控制、个人信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-20 | PAGE-20 平台配置页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_platform | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→平台配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame620']]），URL: https://192.168.18.149/scwg/#/platform?ts=1793234638000 |
| 2 | 读取平台配置页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/platform?ts=1793234638000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、系统状态、设备配置、基础配置、设备控制、平台配置、设备类型、备份还原、双机热备、访问控制、个人信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-21 | PAGE-21 备份还原页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_reset | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→备份还原。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame633']]），URL: https://192.168.18.149/scwg/#/backupRestore?ts=1793234639000 |
| 2 | 读取备份还原页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/backupRestore?ts=1793234639000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、系统状态、设备配置、基础配置、设备控制、平台配置、设备类型、备份还原、双机热备、访问控制、个人信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-22 | PAGE-22 双机热备页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_hotbak | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→双机热备。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame636']]），URL: https://192.168.18.149/scwg/#/hotStandby?ts=1793234640000 |
| 2 | 读取双机热备页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/hotStandby?ts=1793234640000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、系统状态、设备配置、基础配置、设备控制、平台配置、设备类型、备份还原、双机热备、访问控制、个人信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

| ✅ PASS | PAGE-23 | PAGE-23 五元组规则页 |  |

<details><summary>步骤明细（2 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_fwkz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→访问控制。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame643']]），URL: https://192.168.18.149/scwg/#/accessControl?ts=1793234641000 |
| 2 | 读取五元组规则页控件清单 | `detect_page_structure` | ✅ | === 页面结构检测报告 === 框架: [未知] + ElementUI iframe: [存在] iframe[0]: [可见] 1366×928px — https://192.168.18.149/scwg/#/accessControl?ts=1793234641000 弹窗容器: [不存在] 菜单项: 系统概览、数据查询、采集配置、发布配置、报警管理、日志管理、设备管理、系统管理、个人中心、配置中心、系统状态、设备配置、基础配置、设备控制、平台配置、设备类型、备份还原、双机热备、访问控制、个人信息  === AI 建议 === [检测成功]：有 iframe，操作内容区前调用 switch_to_iframe index=0 [ElementUI 页面]，按钮使用 click_by_text，输入框使用 .el-input__inner  |

</details>

