# 数采网关（192.168.18.149）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**1**　全通过：**1**　有失败项：**0**
- 步骤总数：**3**　通过：**3**　失败：**0**
- 生成时间：2026-10-29 10:29:29

## 用例结果

| 结果 | 用例编号 | 用例名称 | 失败摘要 |
|------|----------|----------|----------|
| ✅ PASS | PL-P02 | PL-P02 用真实点击打开网关监视 |  |

<details><summary>步骤明细（3 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 点击顶部菜单项 | `click_by_text` | ✅ | [主页面] [ClickByText] [点击成功]: 网关监视 |
| 2 | 等待内容加载 | `wait_for_timeout` | ✅ | [SmartWaitForTimeout] [等待成功] 2500 毫秒 |
| 3 | 探测点击后的内容区 | `evaluate` | ✅ | URL=https://192.168.3.246/index/appframe?dt=230&ts=1793240969000 iframe数量=1   iframe[0] name=radpFrame230 src=https://192.168.3.246/scwg/#/deviceStatus?ts=1793240969000 size=1532x928 body=富岛安全数采网关管控平台 / 网关监视 / 设备管理 / 运行配置 / 系统管理 / 个人中心 / 配置中心 / 超级管理员  / 消息 |

</details>

