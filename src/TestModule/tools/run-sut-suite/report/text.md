# 数采网关（192.168.18.149）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**15**　全通过：**15**　有失败项：**0**
- 步骤总数：**31**　通过：**31**　失败：**0**
- 生成时间：2026-10-29 09:13:05

## 用例结果

| 结果 | 用例编号 | 用例名称 | 失败摘要 |
|------|----------|----------|----------|
| ✅ PASS | TXT-01 | TXT-01 历史查询页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sjcx_historySearch | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→历史查询。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame623']]），URL: https://192.168.18.149/scwg/#/history?ts=1793236356000 |
| 2 | 读取历史查询页正文 | `get_text` | ✅ | 查询选项 时间范围 - 间隔取数 最近1小时 最近8小时 最近1天 最近1周 查询 显示数值 图形 |

</details>

| ✅ PASS | TXT-02 | TXT-02 报警规则页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmRuleConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警规则。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame642']]），URL: https://192.168.18.149/scwg/#/alarmRuleConfig?ts=1793236357000 |
| 2 | 读取报警规则页正文 | `get_text` | ✅ | 系统监控阈值配置  CPU告警阈值(%) 内存告警阈值(%) 磁盘告警阈值(%) 防抖时间(秒) 接收流量告警阈值(MB/s) 发送流量告警阈值(MB/s) 是否启用 防抖启用 保存  业务报警配置  OPC UA采集报警 OPC DA采集报警 保存 |

</details>

| ✅ PASS | TXT-03 | TXT-03 访问控制页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_fwkz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→访问控制。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame643']]），URL: https://192.168.18.149/scwg/#/accessControl?ts=1793236358000 |
| 2 | 读取访问控制页正文 | `get_text` | ✅ | 导航至 https://192.168.18.149/login |

</details>

| ✅ PASS | TXT-04 | TXT-04 OPCDA采集页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcdaColl | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→OPCDA采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame611']]），URL: https://192.168.18.149/scwg/#/daClientConnection?ts=1793236366000 |
| 2 | 读取 OPCDA 采集页正文 | `get_text` | ✅ | 新建查询 序号	客户端id	客户端名称	状态	操作 1 	 DAServer 	 DA 	 启用 	 停用 点位关联 编辑 删除 |

</details>

| ✅ PASS | TXT-05 | TXT-05 OPCUA采集页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_cjpz_opcuaColl | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→OPCUA采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame614']]），URL: https://192.168.18.149/scwg/#/uaClientConnection?ts=1793236367000 |
| 2 | 读取 OPCUA 采集页正文 | `get_text` | ✅ | AE下载新建查询 序号	客户端id	客户端名称	服务发现url	状态	操作 1 	 UAkepware 	 UAkepware 	 	 启用 	 停用 点位关联 事件关联 编辑 删除   2 	 wincc 	 wincc177 	 	 启用 	 停用 点位关联 事件关联 编辑 删除 |

</details>

| ✅ PASS | TXT-06 | TXT-06 MODBUS采集页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusAcquisition | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→MODBUS采集。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame622']]），URL: https://192.168.18.149/iotweb/modbusAcquisition?ts=1793236369000 |
| 2 | 读取 MODBUS 采集页正文 | `get_text` | ✅ | 名称 查询 新建删除 	序号	名称	采集频率(s)	备注	操作 	 1 	 Modbus1 	 15 	 	 编辑 查看 删除 共 1 条 1 前往页 |

</details>

| ✅ PASS | TXT-07 | TXT-07 事件订阅页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：ua-event | `quick_navigate` | ✅ | [快速导航成功]: 已进入 采集配置→事件订阅。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame638']]），URL: https://192.168.18.149/scwg/#/uaEvent?ts=1793236372000 |
| 2 | 读取事件订阅页正文 | `get_text` | ✅ | 新建查询 序号	名称	节点id	操作 1 	 WINCC 	 ns=0;i=2253 	 编辑 查看 删除   2 	 omc 	 ns=0;i=22531 	 编辑 查看 删除 |

</details>

| ✅ PASS | TXT-08 | TXT-08 OPCUA发布页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_pub_opcua | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→OPCUA发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame610']]），URL: https://192.168.18.149/scwg/#/uaServerConfig?ts=1793236373000 |
| 2 | 读取 OPCUA 发布页正文 | `get_text` | ✅ | 新建查询 序号	服务端名称	开启发现服务	最大连接数	最大监听数	最大session数	最大订阅数	操作 1 	 OPCServer 	 是 	 10 	 	 10 	 	 点位关联 编辑 删除 |

</details>

| ✅ PASS | TXT-09 | TXT-09 MODBUS发布页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：modbusPublishConfig | `quick_navigate` | ✅ | [快速导航成功]: 已进入 发布配置→MODBUS发布。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame629']]），URL: https://192.168.18.149/iotweb/modbusPublishConfig?ts=1793236374000 |
| 2 | 读取 MODBUS 发布页正文 | `get_text` | ✅ | 名称 查询 新建 	序号	名称	IP	端口号	发布规则	状态	启动	备注	操作 	 1 	 Modbus 	 192.168.18.149 	 502 	 Modbus发布 	 	 	 	 编辑 删除 共 1 条 1 前往页 |

</details>

| ✅ PASS | TXT-10 | TXT-10 操作日志页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_rzsj_optlog | `quick_navigate` | ✅ | [快速导航成功]: 已进入 日志管理→操作日志。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame609']]），URL: https://192.168.18.149/scwg/#/systemLog?ts=1793236376000 |
| 2 | 读取操作日志页正文 | `get_text` | ✅ | 时间范围 - 功能模块 对象名称 操作类型 消息内容状态 查询重置导出 序号	时间	功能模块	对象名称	操作类型	状态	消息内容 暂无数据 共 0 条 1 |

</details>

| ✅ PASS | TXT-11 | TXT-11 系统状态页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_sys_state | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→系统状态。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame607']]），URL: https://192.168.18.149/scwg/#/historyData?ts=1793236378000 |
| 2 | 读取系统状态页正文 | `get_text` | ✅ | 时间范围 - 间隔取数 最近1小时 最近8小时 最近1天 最近1周 查询 CPU使用率(%) 上位机 下位机 10-29 08:12:58 10-29 08:29:38 10-29 08:46:18 10-29 09:02:58 0 25 50 75 100 内存使用率(%) 上位机 下位机 10-29 08:12:58 10-29 08:29:38 10-29 08:46:18 10-29 09:02:58 0 25 50 75 100 磁盘使用率(%) 上位机 下位机 10-29 08:12:58 10-29 08:29:38 10-29 08:46:18 10-29 09:02:58 0 25 50 75 100 磁盘写入总量(TB) 上位机 下位机 10-29 08:12:58 10-29 08:29:38 10-29 08:46:18 10-29 09:02:58 0 50 100 150 200 250 上位机网络流量(MBps) 接收 发送 10-29 08:12:58 10-29 08:29:38 10-29 08:46:18 10-29 09:02:58 0 25 50 75 100 下位机网络流量(MBps) 接收 发送 10-29 08:12:58 10-29 08:29:38 10-29 08:46:18 10-29 09:02:58 0 25 50 75 100 |

</details>

| ✅ PASS | TXT-12 | TXT-12 基础配置页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl_jcpz | `quick_navigate` | ✅ | [快速导航成功]: 已进入 设备管理→基础配置。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame615']]），URL: https://192.168.18.149/scwg/#/deviceManagement?ts=1793236380000 |
| 2 | 读取基础配置页正文 | `get_text` | ✅ | 设备名称 上位机网络配置 下位机网络配置 本机时间 时钟同步设置 其他 上位机计算机名称: 保存 下位机计算机名称: 保存 |

</details>

| ✅ PASS | TXT-13 | TXT-13 概览页正文 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sysgailang | `quick_navigate` | ✅ | [快速导航成功]: 已展开目录 系统概览 |
| 2 | 切回主框架 | `switch_to_main_frame` | ✅ | [SwitchToMainFrame] [切换到主页面成功] |
| 3 | 读取概览页正文 | `get_text` | ✅ | 设备信息 产品名称： 富岛工控安全数采网关 系統版本： V3.4.250124 开机时间： 2026-07-29 10:10:09 运行时间： 91天22小时57分钟2秒 系统时间： 2026-10-29 09:07:12 上位机系统状态 CPU使用率 -- 0% 内存使用率 -- 0% 总内存 0G 已使用 0G 磁盘使用率 -- 0% 总磁盘 0G 已使用 0G 通电时间 -- 写入总量 -- 下位机系统状态 CPU使用率 -- 0% 内存使用率 -- 0% 总内存 0G 已使用 0G 磁盘使用率 -- 0% 总磁盘 0G 已使用 0G 通电时间 -- 写入总量 -- 采集发布状态 UA 发布 1 OPCServer 当前连接数: 0 当前会话数: 0 当前发布点数: 50000 上次更新时间: 2026-10-29 09:07:10 Mqtt 发布 1 数采网关Mqtt 当前发布点数: -- 上次推送时间: -- Mqtt 发布 2 wf 当前发布点数: -- 上次推送时间: -- Modbus 发布 1 Modbus 当前发布点数: 100 上次接收时间: 2026-10-29 09:06:57 UA 采集 1 UAkepware 当前采集点数: 25000 Good: 25000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 09:07:09 UA 采集 2 wincc177 当前采集点数: 0 Good: 0 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: -- DA 采集 1 DA 当前采集点数: 10000 Good: 10000 Bad: 0 Uncertain: 0 不存在: 0 上次发送采集时间: 2026-10-29 09:07:00 Modbus 采集 1 安全数采网关modbus 当前采集点数: 500 Good: 100 Bad: -- Uncertain: -- 不存在: 400 上次发送采集时间: 2026-10-29 09:06:56 |

</details>

| ✅ PASS | TXT-14 | TXT-14 报警事件页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_alarmEventQuery | `quick_navigate` | ✅ | [快速导航成功]: 已进入 报警管理→报警事件。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame640']]），URL: https://192.168.18.149/scwg/#/alarmEventQuery?ts=1793236382000 |
| 2 | 读取报警事件页正文 | `get_text` | ✅ | 报警时间范围 - 报警类型 描述报警状态 查询导出重置 序号	发生时间	规则名称	描述	类型	级别	状态 暂无数据 共 0 条 1 |

</details>

| ✅ PASS | TXT-15 | TXT-15 标签点测试页文案 |  |

<details><summary>步骤明细（2 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：pointtest | `quick_navigate` | ✅ | [快速导航成功]: 已进入 数据查询→标签点测试。状态: [SwitchToIframe] 已切换（选择器 [iframe[name='radpFrame630']]），URL: https://192.168.18.149/scwg/#/pointtest?ts=1793236383000 |
| 2 | 读取标签点测试页正文 | `get_text` | ✅ | UA服务器地址： 是否输入用户名、密码 用户名： 密码： 模板下载 导入采集点 开始测试 结果导出 清空 统计结果 : Good点数 0 个, Bad点数 0 个, Not_Exist点数 0 个 标签点名称： 查询 序号	标签点名称 	是否存在	数值 	质量 	错误信息 暂无数据 共 0 条 1 前往页 |

</details>

