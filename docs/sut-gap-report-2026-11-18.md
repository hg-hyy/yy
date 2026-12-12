# 8 条共同失败的取证报告（2026-11-18，修正版 v2）

> **v2 修正**：v1 判定的「系统状态 / 点位分组**整页空白**」是**取证路线错误**，不是 SUT 缺陷。
> 用户指出这两页「系统状态是图表、点位分组是表格」后重新取证，证实 v1 的两条主结论作废。
> 本文件已按实测重写；v1 的「SUT 空页面」一节不再成立，勿再引用。

**背景**：同一批 55 条用例在两种引擎上跑，8 条两边都失败
（Chromium 156 = 47/55，moli 1.1.26 = 43/55）。
两边都不过 ⇒ 与执行引擎无关，属于**用例或被测系统（SUT）的真实差异**。

---

## 一、v1 错在哪（这条教训比结论重要）

| v1 的做法 | 实际发生的事 |
|---|---|
| 在真实 Chromium 里**直接打开** `https://192.168.18.136/#/sysState`、`/#/group_tags` | 这两个 hash 在**壳**上不存在。Vue Router 匹配不到 ⇒ `<router-view>` 只渲染一个注释节点，于是量到 `#app.innerHTML === "<!---->"`（7 字符） |
| 由「7 字符 + 正文 0」判「组件没产出节点 ⇒ SUT 整页空白」 | 页面其实好好的，是我开错地址了 |

**真实路由**（从 `localStorage['SPACESAFE_LOCAL_MENU_LIST']` 的 `resourceId/resourceUrl` 取得）：

| 菜单 | 真实路由 | 说明 |
|---|---|---|
| 设备管理→系统状态 | `/scwg/#/historyData` | 壳内 iframe（`radpFrame`）承载，6 个图表容器 |
| 采集配置→点位分组 | `/scwg/#/uaClientCollect` | 同上，el-table 12 行 |

> 附带教训：**壳的 hash 与业务路由的 hash 是两套**。`#/sysState` 是业务路由名，
> 必须落在 `/scwg/` 子应用里（`/scwg/#/historyData`），直接拼到壳根上必然 404 式空白。
> 取证一律走 `radp::jumpMenu` + `resourceId`，或走真实菜单点击，**不要手拼 hash**。

## 二、两个页面的真实形态（实测）

**设备管理→系统状态（`#/historyData`）** —— 图表页，Highcharts 10.3.3，**SVG 渲染**：

```
chart-view × 6 个容器（h=270 每个）
  chart[0]  svg=1  path=13  text=12  → "CPU使用率(%) 上位机 下位机 11-18 15:26 16:08 0 25 50 75 100"
  chart[1..5] svg=0                → 空（当前环境无数据）
```

- `canvas` 数量 **0**，文字（标题/图例/轴刻度）**全部是 `<text>` 节点** ⇒ 用文本断言是可测的；
- 当前环境**只有 CPU 一张图**：正文 99 字，`内存使用率` / `磁盘使用率` / `磁盘写入总量` **都不出现**。
  历史基线（2026-10-29）有 CPU/内存/磁盘 三张 ⇒ 是**数据依赖**，不是页面缺陷、也不是用例写错。
- 6 个容器按固定顺序排列（CPU 在首位），其余 5 个等有数据才渲染。

**采集配置→点位分组（`#/uaClientCollect`）** —— 表格页，正常：

```
.el-table × 1，12 行，8 列表头：
序号 / 分组id / 分组名称 / 原始时间戳 / 点数 / 采集类型 / 采集周期(s) / 操作
正文 699 字
```

## 三、逐条结论（8 条）

| # | 用例 | v1 结论 | **v2 结论** | 处理 |
|---|---|---|---|---|
| 1 | AL-05 | 用例写「分钟」，SUT 是秒 | **成立**。字段实际为 `防抖时间(秒)` | ✅ 已改用例（按秒） |
| 2 | AL-06 | SUT 无「发布状态」业务报警 | **成立**（暂不做） | ⏸ 待业务确认 |
| 3 | DM-01 | SUT 页面空白 + `(%)` 不符 | **都不成立**。页面正常；`CPU使用率(%)` 就在图里。真因：用例断言了 `内存`/`磁盘写入总量`，当前环境这几个容器没数据 | ✅ 已收窄为「SVG 已渲染 + path 存在 + CPU/上位机 图例 + 下位机 序列」 |
| 4 | DQ-08 | 用例拿 body 文本查 placeholder | **成立**。检索框 `placeholder=请输入标签点`，正文与表头都没有「名称」（表头是「标签点」） | ✅ 已改 `input[placeholder*='标签点']` + `exists` |
| 5 | PB-06 | SUT 无 Windows 兼容端 / OPC DA | **成立**（暂不做） | ⏸ 待业务确认 |
| 6 | SC-02 | 发布页无运行状态列 | **成立**（暂不做） | ⏸ 待业务确认 |
| 7 | SC-03 | 两个页面空白 + `(%)` 不符 | **都不成立**。真因：断言了 `内存`（当前无数据） | ✅ 已把 `内存` 换成 `下位机`（该场景要的是双机负载差值） |
| 8 | SC-04 | 概览页无「采集状态」指标 | **成立**（暂不做） | ⏸ 待业务确认 |

**净结论**：8 条里 **4 条是用例自身要改**（已改）、**4 条是 SUT 缺功能/缺指标**（用户决定暂不做）、
**0 条是「整页空白」**。

## 四、顺带查出来的引擎缺陷（moli）

改完用例后 moli 仍有 3 条独有失败，其中一条是**真差异**，两条待查：

### 1. `innerText` 不含 SVG `<text>`（已修，影响 DM-01/DM-02/SC-03）

同一张 Highcharts 图：

| 引擎 | `document.body.innerText` |
|---|---|
| Chromium 156 | `... CPU使用率(%) 上位机 下位机 11-18 15:26 ...` |
| moli 1.1.26 | `时间范围 - 间隔取数 最近1小时 ...`（**图例/轴刻度全丢**） |

Chromium 的 `innerText` 会走进 SVG 子树，moli 不会。表现极易误判：
`.chart-view svg` / `svg path` 的 `exists` 断言**通过**（图确实渲染了），
但图例文本断言失败 ⇒ 看起来像"SUT 图表没画出来"。

**修法**（`PlaywrightTools.ReadTextWithFallbackAsync` 第 ③ 级）：
在 innerText 之外补 `svg text` 的内容；**只补 SVG，不用 textContent 全局**
（后者会把 `script/style/noscript` 源码混进正文，制造假绿）。

同时修掉一个同源问题：`SmartAssert` 的 **`regex` 分支原来直取 `locator.InnerTextAsync`**，
绕过了全部三层兜底 ⇒ 同一条用例里 `text` 断言通过、`regex` 断言失败的怪象（DM-01 实测）。

### 2. 操作日志表头少渲染 1 个 `th`（LG-01，未修，作为引擎差异保留）

`LG-01` 断言 `.el-table__header th` = 8 格（7 个文案列 + 1 个无文案的操作格）：
Chromium 8、moli **7**。**暂不改用例** —— 这正是"引擎保真度差异"的证据，
改成文案断言会把差异掩盖掉。

### 3. `DM-08` / `SM-01` 步骤工作流无输出（未查）

`click_by_text('安全规则')`、`quick_navigate('系统管理→租户→租户列表')` 在 moli 上无输出。
疑似与下面第 4 条的"语言协商"同源，留待下一轮。

### 4. `navigator.language` 硬编码 en-US（**已修进产品：`SiteProfile.Language`**）

| 探针 | moli 1.1.26 | Chromium 156 |
|---|---|---|
| `navigator.language` | **`en-US`** | `zh-CN` |
| `navigator.languages` | `["en-US","en"]` | `["zh-CN"]` |
| `Intl.DateTimeFormat().resolvedOptions().locale` | zh-CN | zh-CN |
| SUT 登录页 placeholder | `Please enter your username` | `请输入登录名` |

**不是"moli 不支持中文"**——中文渲染、字体、编码都正常（内页 `防抖时间(秒)`/`点数`/`上位机`
断言本来就靠它通过）。只是**语言协商默认 en-US**，让按 `navigator.language` 做 i18n 的页面走了英文分支。

**修复路径（实测）**：语言有两个源头，**只改前者无效**。

| 手段 | 作用域 | 效果 |
|---|---|---|
| CDP `Network.setUserAgentOverride({acceptLanguage})` | **本连接**（跑批期间） | `navigator.language` → `zh-CN`；用后即 detach 会失效，必须保留会话 |
| `localStorage['lang']='zh-CN'` | **跨进程持久** | 登录页 placeholder → `请输入登录名` **✅ 决定性** |

原因：SUT 把首次探测到的语言**缓存进 `localStorage['lang']`**，之后只认它。

**产品落点**：`SiteProfile.Language` + `SiteProfile.LanguageStorageKey`（默认 `lang`），
`LoginService.EnsureSiteLanguageAsync` 在**任何"是否已登录"判断之前**执行，
值真的变了才 reload（语言本来就对时零开销）。`sut136.json` 已写 `"language": "zh-CN"`。
实测：把 moli 的 `lang` 重置回 `en-US`（页面变英文）后再跑批，日志出现
`站点语言已对齐为 zh-CN（lang），重新加载页面`，5 条用例全绿。

## 五、通过率（改后，同一批 55 条）

| 引擎 | 改前 | **改后** | 剩余失败 |
|---|---|---|---|
| Playwright Chromium 156 | 47/55 | **51/55（92.7%）** | AL-06 / PB-06 / SC-02 / SC-04（SUT 缺功能） |
| moli 1.1.26 | 43/55 | **48/55（87.3%）** | 上面 4 条 + DM-08 / LG-01 / SM-01（引擎差异） |

保真度（moli 相对真浏览器）：**48 / 51 = 94.1%**（改前 43/47 = 91.5%）。

> 用法提醒：**先把两边都失败的清掉，剩下的差异才是引擎差异**。
> 现在两边共同的失败只剩 4 条 SUT 缺功能项，引擎对比才有意义。

## 六、跑批必须带站点 profile（否则静默全红）

moli 上登录页是**英文**（`Please enter your username`），中文系统的真 Chromium 上是中文（`请输入登录名`）。
产品默认选择器是按中文文案写的 ⇒ moli 上找不到登录表单，报「未检测到登录表单且页面状态不明」，
整批 5 条全部「步骤工作流未产生输出」，报告只说"登录/前置阶段终止"。

现在 `run-sut-suite` **未传 `--site-profile` 时自动加载工程自带的 `sut136.json`**（csproj 已加 Copy），
其选择器全部与语言无关：

```json
"userSelector":       "input.el-input__inner[type='text']",
"passwordSelector":   "input[type='password']",
"loginButtonSelector": "button.login-button"
```

## 七、moli 随产品分发（可选组件）

| 项 | 值 |
|---|---|
| 形态 | 单文件 `moli.exe`，**110.6 MB**，无运行时依赖 |
| 许可 | Apache-2.0 / MIT 双许可 ⇒ 可随产品再分发（连同 LICENSE 一起） |
| 落点 | `<输出>/TestStudio/Tools/moli.exe`（与手工工具 `OpenCADStudio.exe` 同目录） |
| 构建 | `TestStudio.csproj` → `CopyMoliToOutput`，**`Exists` 条件**：源不存在就完全跳过 |
| 版本库 | `.gitignore` 排除（110MB 不进 git 历史） |
| 启用 | `logs/browser-engine.txt` 写 `engine=moli` + `moliPath=Tools/moli.exe` |

**为什么默认不内置**：产品主路径是内置 WebView2（51/55、语言与用户一致、与交付形态同源）。
moli 只在「无人值守 / 无桌面」场景需要，属于 110MB 的可选增强，不该让所有用户为体积买单。

**`moliPath` 的相对路径按两个基点解析**（2026-11-18 修）：

1. 程序目录 —— 便携分发时写 `tools/moli.exe`；
2. **配置目录的上级**（即 `<程序目录>/TestStudio/`）—— 配置本身就在 `TestStudio/logs/` 下，
   用户写 `Tools/moli.exe` 最自然。

> 只按程序目录找会得到"配置明明写了却报找不到"，而错误信息不会提示基点不对（实测踩过）。

## 八、复现命令

```bash
# ── 引擎 A：真 Chromium（基线对照）
chrome.exe --remote-debugging-port=9222 --user-data-dir=<tmp> --ignore-certificate-errors \
  --no-sandbox --headless=new about:blank
#   注意：profile 里有旧 session 时会跳过登录，但页面仍在 about:blank ⇒ 菜单扫描为空
#   ⇒ 55 条全"步骤工作流未产生输出"。先让页面停在 SUT 主界面再跑批。

# ── 引擎 B：moli
moli.exe serve --port 9222 --layout --insecure-disable-tls-host-verification --remote-allow-origins *

# ── 跑批（会自动加载 sut136.json）
run-sut-suite.exe --url https://192.168.18.136/login \
  --cases cases --out report/sut-report.md
```

> ⚠ 引擎切换后别忘 `TestStudio/logs/browser-engine.txt`：`engine=webview2` 走内置浏览器/真 Chromium，
> `engine=moli` 走 moli；两者都占 9222，且 `EnsureReadyAsync` 会因"端口上不是 moli"直接报冲突。

---

## 七、版本契约（2026-12-02）

这份报告的所有数字（moli 48/51 = **94.1%**、Chromium 51/55）都是**按 moli 1.1.26** 测的。
版本一变，这些数字就不适用 —— 而现象只是"用例莫名其妙失败"，没人会往引擎版本上想。

所以产品侧加了版本契约（`BrowserEngineManager`）：

| 项 | 值 / 行为 |
|---|---|
| 实测基准 | `TestedMoliVersion = "1.1.26"`（代码里的常量，与本文件同源） |
| 探测时机 | 拉起 moli 前跑一次 `moli --version`（3 秒超时） |
| 低于基准 | **只提示不阻断**：启动消息里带 `⚠ moli 版本 vX.Y.Z 低于实测基准 1.1.26，本报告的保真度结论不适用` |
| 探不到 | 当"没探到"（不判失败）：`--version` 不支持/超时/权限都不该让执行跑不起来 |
| 跑批记录 | `run-sut-suite` 的环境指纹段打印 `moli 1.1.26（实测基准 1.1.26）`，报告才能回答"这批结论对应哪个引擎" |

**仍未做**：本机没有 `moli.exe`（`browser-engine.txt` 是 `engine=webview2`，PATH 里也没有），
所以"升到 1.1.26 并重跑 55 条"这一步没有执行 —— 需要先装 moli 1.1.26 并具备 SUT 环境。
契约先立住：装好之后，版本不对会当场被说出来，而不是又跑出一批无法解释的失败。
