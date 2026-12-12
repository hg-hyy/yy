# AWVS 扫描 fdcsb.fudao.cn 扫不出漏洞 —— 验证报告

- 日期：2026-12-03 12:00 GMT+8
- 验证方式：直接调用 AWVS REST API（与 SecurityModule 的 `AwvsApiService` 同一条链路）
- 结论：**问题属实**。AWVS 对 `https://fdcsb.fudao.cn` 的 Full Scan 稳定返回 0 漏洞，但根因是**目标为 Vue SPA + JSON API 架构，AWVS 传统爬虫抓不到可测内容**，不是安全模块的缺陷。

## 1. 环境核实

| 项 | 值 |
|---|---|
| AWVS 主机 | `https://192.168.3.38:3443`，版本 **25.1.250204093** |
| 认证 | `test01@richisland.com` 口令登录成功（sha256 + Origin/Referer + GraphQL loginUser） |
| 目标域名 | `https://fdcsb.fudao.cn`，nginx，标题「测试部管理系统」 |
| 目标技术栈 | Vue SPA，入口 `/assets/index-BL1sq650.js`（1.3 MB），业务全走 `/api/v1/*` JSON API |
| 站点登录 | `POST /api/v1/auth/login` → 返回 Bearer token 存 `localStorage.dr_token`；`administrator/111111` 实测有效（platform_admin） |

## 2. 复现证据

### 2.1 AWVS 上原本没有该目标
- 目标总数 95、扫描总数 226，**均无 `fdcsb.fudao.cn`**。
- 用户所述"手动在服务器上扫"在本次验证前没有留下任何目标/扫描记录。

### 2.2 两组对照扫描（均为 Full Scan 策略 `11111111-…-111111111111`）

| 组 | target_id | scan_id | 扫描耗时 | 结果 |
|---|---|---|---|---|
| 不带登录凭据 | `d93ccb44-2459-4971-bd09-f749c7daf161` | `a767c941-ff34-4bfe-9f11-733c8c5adc3c` | **15 秒** | Threat Level 0，0 告警，`threat=0` |
| 带登录凭据（form 改 automatic） | `93a01dd1-0ca6-45a8-b148-d91643b25f0b` | `81a2751f-fe31-46c2-936a-ce7b652668a1` | 约 20 秒 | 同样 0 漏洞 |

- 漏洞端点 `/api/v1/scans/{id}/vulnerabilities` 在这套 25.1 上返回 **404**；改走 `/api/v1/scans/{id}/results/{session}/vulnerabilities` 同样返回空数组。
  - 这与项目记忆一致：该版本需走目标维度 `/vulnerabilities?q=target_id:` 取数，`AwvsApiService.GetVulnerabilitiesAsync` 的双路径兜底逻辑本身是对的。
- Executive Summary 报告：`Total alerts found 0`，`No vulnerabilities have been discovered by the scanner`。

### 2.3 目标站点侧探测
- 首页 HTML 仅 **498 字节**，只有 `<div id="app"></div>`，内容全靠 JS 渲染。
- nginx 开启 SPA fallback：`/actuator/env`、`/.env`、`/swagger-ui.html`、`/api-docs`、`/v3/api-docs`、`/druid/index.html` 一律返回同一个 `index.html`（**假 200**，非真实内容）。
- 安全响应头：`X-Content-Type-Options: nosniff`、`X-Frame-Options: SAMEORIGIN`；未见 HSTS/CSP。
- `/api/v1/auth/login` 空 POST 返回 422「请输入账号与密码」（API 本身工作正常）。

## 3. 根因分析

1. **SPA 空壳**：AWVS 传统爬虫不执行 JS 渲染，抓到的只有 498 字节空 HTML，没有链接、表单、参数可供注入测试 → 15 秒扫完、0 漏洞。
2. **SPA fallback 放大假象**：任意路径都返回同一个 `index.html`，爬虫误以为"全站就一个空页面"。
3. **登录配置不适配**：AWVS 的 `automatic` 登录面向传统表单（提交后跳转）；该站是 AJAX 登录（JSON token + localStorage），AWVS 登录后仍停留在空壳页，拿不到登录后的 API 面。凭据本身有效，问题在认证方式不匹配。

## 4. 判定

- **"扫不出漏洞"这个现象确实存在**，可稳定复现。
- **不是 TestStudio 安全模块的 bug**：模块的连通、口令认证、建目标、起扫描、取数兜底链路都工作正常；换任何工具对纯 SPA 做传统爬取都会得到同样的空结果。
- 真正决定扫描覆盖率的是目标的渲染/API 架构与扫描器的爬取方式。

## 5. 建议（若要让 AWVS 真正测到该站）

1. 目标站植入 **AcuSensor** 探针，或开启 **AJAX Crawling / JS 渲染** 能力。
2. 导入 **OpenAPI/Swagger 定义** 做 API 专项扫描，直接覆盖 `/api/v1/*` 接口。
3. 用 Burp/ZAP 抓取登录后的真实流量/URL 列表，再导入 AWVS 作为种子。
4. 安全模块侧可增强提示：检测到入口为空壳 SPA 时，提醒改用 API 扫描模式，避免用户误判"系统很安全"。

## 6. 清理

验证过程中临时创建的目标/扫描/报告（含一条带明文口令的登录配置）已在验证结束后删除，不污染 AWVS 生产数据。

---

# 复核修订（同日第二轮，用 192.168.3.39 做交叉对照）

> **重要**：第一轮的结论（"根因是 SPA 空壳"）经第二轮交叉验证后被推翻。保留原文以呈现证据演进；**以本节为最终结论**。

## 6.1 为什么复查

用户要求：用另一台 AWVS `192.168.3.39:3443`（同凭据）测试其他域名，判断是"网站问题 / 域名问题 / AWVS 问题"。

## 6.2 关键对照实验（同一时刻、同一 Full Scan 策略）

| # | 目标 | 3.38 结果 | 3.39 结果 |
|---|---|---|---|
| 1 | `fdcsb.fudao.cn`（问题目标） | **0 漏洞，8~15 秒秒退** | **7 漏洞**：HSTS 未启用、TLS 弱加密套件、(Possible) XSS×3、CSP 缺失、Permissions-Policy 缺失 |
| 2 | `xolpa-ftest01.fudao.cn`（同类 SPA 对照） | **0 漏洞，21 秒秒退** | 2 漏洞：CSP 缺失、Permissions-Policy 缺失 |
| 3 | `192.168.3.236`（内网，3.38 历史曾扫出 16 漏洞） | 正在跑时已出 3 漏洞（Prometheus 未授权访问等） | —（未测） |

补充事实：
- 3.39 历史共 50 个目标，其中 **42 个扫出过漏洞**（含 `scyyth`/`aqrapstest`/`yyyh` 等多个 `fudao.cn` 域名，最高 11 个），证明该 AWVS 引擎、策略、许可均正常。
- 两台 AWVS 均为 **25.1.250204093**、19 项许可功能完全一致、独立 installation_id。
- 域名解析：`fdcsb.fudao.cn → 192.168.6.53`、`xolpa-ftest01.fudao.cn → 192.168.6.150`（内网 DNS 192.168.6.2），本机直连 https 均 200。

## 6.3 最终判定

**责任方：3.38 这台 AWVS 实例的当前扫描引擎状态异常，不是网站问题，也不是域名问题。**

判据链（排除法）：
1. **排除网站问题**：同一 `fdcsb.fudao.cn` 在 3.39 上扫出 7 个漏洞（含中危 + 可能的 XSS）。网站能被测出漏洞。
2. **排除域名问题**：多个 `*.fudao.cn` 域名在 3.39 与 3.38 历史上都扫出过漏洞；DNS 解析正常、直连 200。
3. **排除"SPA 一定扫不出"（推翻第一轮）**：同为 Vue SPA 的 `xolpa` 在 3.39 扫出 2 个漏洞。
4. **锁定 3.38**：3.38 扫 fdcsb（8 秒）和 xolpa（21 秒）都秒退 0 漏洞；但扫内网 `192.168.3.236` 时正常发现漏洞 ⇒ 引擎没有整体失效，而是**对这一类公网域名目标**出现"秒退、不产出"的异常。
5. 3.38 的历史数据证明它过去能扫出漏洞（95 个目标里大量非 0），所以这是**当前状态**的问题而非实例固有缺陷。

## 6.4 3.38 异常的可能原因（按优先级排查建议）

1. **扫描引擎/服务状态**：重启 AWVS 服务或引擎（Acunetix Scanner Service），观察秒退是否消失。
2. **DNS / 出口连通**：3.38 主机是否能解析 `192.168.6.x` 段域名、是否路由可达；本机与 3.39 能直连 200，需在 3.38 主机上 `nslookup` + `curl` 实测。
3. **扫描队列/并发**：检查是否有卡住的旧任务占用引擎槽位（本次观察 3.38 队列只有新建任务，可能性较低）。
4. **目标配置残留**：3.38 上 `fdcsb`/`xolpa` 的历史目标带过登录配置或排除规则；新建干净目标已排除该因素，仍秒退。
5. **许可/维护过期**：两侧功能一致，可能性低，但可核对 maintenance 状态。

## 6.5 对用户问题的直接回答

- Q：其他域名是否也有这问题？A：**在 3.38 上，是的**——连历史上能扫出漏洞的 `xolpa` 现在也 0 漏洞秒退，说明不是 fdcsb 独有。
- Q：网站问题 / 域名问题 / AWVS 问题？A：**AWVS（3.38 实例当前状态）问题**，最可能是引擎服务或该主机到公网域名段的 DNS/路由异常。
- Q：3.39 呢？A：**正常**，同一批域名在 3.39 上都能扫出漏洞，可直接用于复测。
