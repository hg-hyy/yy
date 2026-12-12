# 被测系统（https://192.168.3.246/login）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**1**　全通过：**0**　有失败项：**1**
- 步骤总数：**2**　通过：**1**　失败：**1**
- 生成时间：2026-10-29 11:36:46

## 用例结果

| 结果 | 用例编号 | 用例名称 | 失败摘要 |
|------|----------|----------|----------|
| ❌ FAIL | PCF-01 | PCF-01 网关监视-在线列与状态列形态 | 步骤1 切换页签：scwg_sbgl → [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：录制步骤失败: 错误：在导航地图中找不到名为 [网关监视] 的菜单。 |

<details><summary>步骤明细（2 步，失败 1 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 切换页签：scwg_sbgl | `quick_navigate` | ❌ | [人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：录制步骤失败: 错误：在导航地图中找不到名为 [网关监视] 的菜单。 |
| 2 | 取证在线列渲染形态 | `evaluate` | ✅ | 行数=4   行1 列数=17     列8 text="102" 图标数=0 class=el-table_1_column_8 is-center  el-table_     列9 text="2026-10-16 09:16:49" 图标数=0 class=el-table_1_column_9 is-center  el-table_     列10 text="1.6 \| --" 图标数=0 class=el-table_1_column_10 is-center  el-table     列11 text="43.1 \| --" 图标数=0 class=el-table_1_column_11 is-center  el-table     列12 text="19.2 \| --" 图标数=0 class=el-table_1_column_12 is-center  el-table     列13 text="721.0 \| 0" 图标数=0 class=el-table_1_column_13 is-center  el-table     列14 text="79.9 \| --" 图标数=0 class=el-table_1_column_14 is-center  el-table     列15 text="0.0 \| --" 图标数=0 class=el-table_1_column_15 is-center  el-table     列16 text="0.0 \| --" 图标数=0 class=el-table_1_column_16 is-center  el-table     列17 text="乐研2U PVE 1、USB隔离卡(250114) 2、银河麒麟+银河麒麟 3、上下位机均为富岛工控机ICPC03（4核） 上位机16G内存 下位机8G内存 4、25年7月15日安全隔离网关V3.0.250625版本升级后重新进行稳定性跟踪" 图标数=0 class=el-table_1_column_17 is-center  el-table   行2 列数=17     列10 text="\|" 图标数=0 class=el-table_1_column_10 is-center  el-table     列11 text="\|" 图标数=0 class=el-table_1_column_11 is-center  el-table     列12 text="\|" 图标数=0 class=el-table_1_column_12 is-center  el-table     列13 text="\|" 图标数=0 class=el-table_1_column_13 is-center  el-table     列14 text="\|" 图标数=0 class=el-table_1_column_14 is-center  el-table     列15 text="\|" 图标数=0 class=el-table_1_column_15 is-center  el-table     列16 text="\|" 图标数=0 class=el-table_1_column_16 is-center  el-table     列17 text="USB" 图标数=0 class=el-table_1_column_17 is-center  el-table   行3 列数=17     列1 text="1" 图标数=0 class=el-table_1_column_1 is-center  el-table_     列2 text="网关136#" 图标数=0 class=el-table_1_column_2 is-center  el-table_     列4 text="异常" 图标数=0 class=el-table_1_column_4 is-center  el-table_     列5 text="异常" 图标数=0 class=el-table_1_column_5 is-center  el-table_     列6 text="13" 图标数=0 class=el-table_1_column_6 is-center  el-table_     列7 text="192.168.18.136" 图标数=0 class=el-table_1_column_7 is-center  el-table_ 表头=\|\|\|\|\|\|\|采集点数\|启动时间\|CPU使用(%)\|内存使用(%)\|磁盘使用(%)\|磁盘通电(天)\|磁盘写入(TB)\|接收速度(MB/s)\|发送速度(MB/s)\|备注\|\|序号\|设备名称\|在线\|发布状态\|采集状态\|运行天数\|IP地址\|\|\|\|\|\|\|\|\|\| |

</details>

