# 数采网关（192.168.18.149）Web 自动化测试报告

- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）
- 浏览器：TestStudio 内置 WebView2（CDP 9222）
- 用例总数：**2**　全通过：**2**　有失败项：**0**
- 步骤总数：**2**　通过：**2**　失败：**0**
- 生成时间：2026-10-29 10:32:41

## 用例结果

| 结果 | 用例编号 | 用例名称 | 失败摘要 |
|------|----------|----------|----------|
| ✅ PASS | PL-REC-01 | PL-REC-01 导出管控平台菜单树 |  |

<details><summary>步骤明细（1 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 导出本地缓存里的菜单树清单 | `evaluate` | ✅ | count=6 网关监视 \| scwg_sbgl \| rt=1 \| url=/scwg/#/deviceStatus \| 230 设备管理 \| configuration \| rt=1 \| url= \| 237   网关状态 \| historyData \| rt=2 \| url=/scwg/#/historyData \| 231   设备配置 \| deviceManage \| rt=2 \| url=/scwg/#/deviceManage \| 233   设备类型 \| productManage \| rt=2 \| url=/iotweb/productManage \| 234   采集发布历史 \| cjState \| rt=2 \| url=/scwg/#/cjState \| 236 运行配置 \| iotpSysConfig \| rt=1 \| url= \| 238   查询设置 \| querySetting \| rt=2 \| url=/iotweb/queryConfig \| 232   点位设置 \| pointSetting \| rt=2 \| url=/iotweb/pointConfig \| 235 系统管理 \| SUPERXTGL \| rt=1 \| url= \| 1   使用日志 \| AUDITLOG \| rt=2 \| url=/index/audit \| 17   系统日志 \| SYSTEMMONITOR \| rt=3 \| url= \| 25     在线用户 \| ONLINEUSER \| rt=2 \| url=/index/onlineUser \| 26     用户登录分析 \| userStatistics \| rt=2 \| url=/index/userStatistics \| 137     反馈管理 \| feedbackManagement \| rt=2 \| url=/index/feedbackManagement \| 135   资源管理 \| RESOURCEMANAGE \| rt=3 \| url= \| 11     产品管理 \| PRODUCT \| rt=2 \| url=/index/product \| 12     页面资源 \| PAGERES \| rt=2 \| url=/index/pages \| 13     接口资源 \| INTERFACERES \| rt=2 \| url=/index/interface \| 14     数据资源 \| DATARES \| rt=2 \| url=/index/data \| 15   用户管理 \| userManage \| rt=2 \| url=/index/userManage \| 5   组织管理 \| departmentManage \| rt=2 \| url=/index/departmentManage \| 140   角色管理 \| ROLEMANAGER \| rt=2 \| url=/index/roleManage \| 10   权限审计 \| permissionAudit \| rt=2 \| url=/index/permissionAudit \| 141   定时任务 \| TIMETASK \| rt=3 \| url= \| 18     任务列表 \| TASKLIST \| rt=2 \| url=/index/task \| 19     任务执行记录 \| TASKRECORD \| rt=2 \| url=/index/record \| 20   设置 \| SETCONTROL \| rt=3 \| url= \| 21     主题设置 \| SETTHEME \| rt=2 \| url=/index/theme \| 23     系统设置 \| SYSTEMSET \| rt=2 \| url=/index/system \| 22     自定义工具栏 \| SETTHETOOLBAR \| rt=2 \| url=/index/toolbar \| 24     水印设置 \| watermarkSet \| rt=2 \| url=/index/watermark \| 146     公告设置 \| bulletinSet \| rt=2 \| url=/index/bulletin \| 229   应用管理 \| appManage \| rt=2 \| url=/index/appManage \| 201   租户 \| ZHGL \| rt=3 \| url= \| 2     租户列表 \| ZHLB \| rt=2 \| url=/index/lessee \| 3 个人中心 \| person_center \| rt=1 \| url= \| 130   个人信息 \| personal-info \| rt=2 \| url=/index/personalCenter \| 131   消息中心 \| notice_center \| rt=2 \| url=/index/noticeCenter \| 132   用户设置 \| settingsUsers \| rt=2 \| url=/index/settingsUsers \| 133   用户反馈 \| userFeedback \| rt=2 \| url=/index/userFeedback \| 138   在线用户 \| SHOWONLINE \| rt=2 \| url=/index/showOnlineUser \| 139   授权信息 \| licenseInfo \| rt=2 \| url=/index/licenseInfo \| 144 配置中心 \| sysconfigcenter \| rt=1 \| url=/nacos/ \| 134 |

</details>

| ✅ PASS | PL-REC-02 | PL-REC-02 读取管控平台首页正文 |  |

<details><summary>步骤明细（1 步，失败 0 步）</summary>

| # | 步骤 | 工具 | 状态 | 实际结果 |
|---|------|------|------|----------|
| 1 | 读取首页正文 | `get_text` | ✅ | 设备类型 设备名称 查询 新增删除 	序号	设备名称	设备类型	在线状态	创建时间	备注	操作 	 1 	网关136#	数采网关	 	2025-08-06 08:51:17	 乐研2U PVE 1、USB隔离卡(250114) 2、银河麒麟+银河麒麟 3、上下位机均为富岛工控机ICPC03（4核） 上位机16G内存 下位机8G内存 4、25年7月15日安全隔离网关V3.0.250625版本升级后重新进行稳定性跟踪 	 编辑 删除   	 2 	网关170#	数采网关	 	2024-11-18 18:48:53	 USB 	 编辑 删除 共 2 条 1 前往页 |

</details>

