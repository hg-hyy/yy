# 提示词同步与架构文档合并（2026-12-06）

> 范围：`src/Agent/Resources/Prompts/`
> 触发：工具收敛（安全 18→7、SOS 22→8、浏览器统一入口）+ 富岛平台菜单实测。

---

## 1. `systemarch.md` 重写（合并 024 系统构成）

### 1.1 实测取证（2026-12-06，Playwright 逐级点击）

**一级菜单 11 项**：

```
系统概览 | 数据查询 | 采集配置 | 发布配置 | 报警管理 | 日志管理
| 设备管理 | 运行配置 | 系统管理 | 个人中心 | 配置中心
```

**二级菜单（实测，按一级分组）**：

| 一级 | 二级 |
|---|---|
| 数据查询 | 点位查询 / 历史查询 / **UA标签点测试** / **DA标签点测试** / **标签扫描** |
| 采集配置 | OPCDA采集 / OPCUA采集 / MODBUS采集 / MODBUS连接 / 点位分组 / 事件订阅 |
| 发布配置 | OPCUA发布 / MQTT发布 / MQTT发布规则 / MODBUS发布 / MODBUS发布规则 |
| 报警管理 | 报警事件 / 报警历史 / 报警规则 |
| 日志管理 | 操作日志 / 业务日志 / 日志下载 |
| 设备管理 | 系统状态 / 基础配置 / 设备配置 / 平台配置 / 设备控制 / 设备类型 / 备份还原 / 双机热备 / 访问控制 |
| 运行配置 | 查询设置 |
| 系统管理 | 租户列表 / 使用日志 / 用户管理 / 组织管理 / 角色管理 / 应用管理 / 权限审计 |
| 个人中心 | 个人信息 / 消息中心 / 用户设置 / 在线用户 / 用户反馈 / 授权信息 |

### 1.2 024 的两处错误（已订正）

| # | 024 的写法 | 实测 |
|---|---|---|
| 1 | 「运行配置在网关侧**不存在**，那是管控平台的」 | **存在**，二级为「查询设置」 |
| 2 | 数据查询 = 实时查询 / 点位查询 / 历史查询 / 标签点测试 | 无「实时查询」；标签点测试**拆成 UA/DA 两个**，另有「标签扫描」 |

> 024 的其余校订（双值缺失、无名称检索、防抖单位、六元组、无 Windows 兼容端）**全部保留**，
> 因为它们来自逐页取证，本次菜单取证无法推翻。

### 1.3 合并后的结构

`systemarch.md`（约 150 行）：
§1 页面架构（三层 + 整页跳转警告）→ §2 十个功能模块 → §3 硬件架构 → §4 运行环境
→ §5 已知差异与缺口（6 条，测试重点）→ §6 自动化测试抓手

**024 已删除**：内容全部合并，且它无代码引用（`{{SYSTEM_ARCH}}` 读的是 `systemarch.md`），
留着只会与 systemarch 漂移。

---

## 2. `execution.md` 同步

它是 **AI 修复**用的（PlaywrightTools 的 MCP 风格工具名，如 `switch_to_iframe` / `click_by_text`），
工具名**没有过时**（实测这些方法仍在 `PlaywrightTools` 里）。本次补两条实测判据：

1. **输入框定位优先级改为 label 优先**（原为 placeholder 优先），理由：
   实机「新建连接配置」两个 input 都是 `type=text`、y 相同，第一个的 placeholder 是**格式提示**
   （"支持数字、字母、下划线、横杠、#"），按它找只能命中第二个 ⇒ 两次输入进了同一个框。
2. **点一级菜单会整页跳转**（`?dt=195 → ?dt=200`），iframe 被重建（`radpFrame239 → radpFrame244`）：
   跳转后必须重新 `wait_for_load_state` + `switch_to_iframe index=0`，不要缓存 iframe name。

---

## 3. `role.md`：SOS 工具名同步（22 → 8 合并）

原文有 8 处引用已合并的旧名，全部替换：

| 旧 | 新 |
|---|---|
| `SosGetProjectTree` / `SosGetFileList` / `SosGetDatabases` | `SosBrowse(action="tree"/"filelist"/"databases")` |
| `SosSearchFiles` / `SosSearchContent` / `SosBuildTextIndex` | `SosSearch(scope="files"/"content"/"index")` |
| `SosGetFileHistory` / `SosGetProjectHistory` | `SosHistory(scope="file"/"project")` |
| `SosGetFileInfo` | `SosReadFile(infoOnly=true)` |
| `SosGetFile` | `SosReadFile` |
| `SosCheckInFile` | `SosCheckin(scope="file")` |
| `SosDelete(permanent=true)` | `SosModify(action="delete", permanent=true)` |

> 为什么必须改：旧名已不再注册给模型，提示词点名一个不存在的工具，
> 模型照着调只会拿回"不存在"——这类"点名了却没有"的坑最难查（2026-11-20 踩过）。

---

## 4. `postrule.md`：菜单列表补「运行配置」

```diff
- "menuTexts": [...,"设备管理","系统管理","个人中心","配置中心","超级管理员"]
+ "menuTexts": [...,"设备管理","运行配置","系统管理","个人中心","配置中心","超级管理员"]
```

缺了它，用户点「运行配置」时不会自动补 `switch_to_main_frame`，回放会失败。

---

## 5. 检查过但**不需要改**的

| 文件 | 结论 |
|---|---|
| `chat.md` | 引用 `Browser*` / `AskUser` / `TodoWrite` / `RunPythonSandbox`，均仍有效 |
| `control.md` | 引用 `load_skill` / `RunShellCommand` / `read_file(category=...)`，均仍有效 |
| `generation.md` | 无工具名过时（生成类工具未变） |
| `enhance.md` | 用 `switch_to_iframe`/`switch_to_main_frame`（PlaywrightTools，正确）；`{{SYSTEM_ARCH}}` 自动吃到新版 systemarch |

---

## 6. 验证

| 项 | 结果 |
|---|---|
| `build.bat -strict` | 0 warning / 0 error（1:39） |
| `verify-agent-discipline` | 21 / 0 |
| `verify-tool-gap` | 54 / 0 |
| `verify-tool-routing-coverage` | 28 / 0 |
| 全量单测 | 3015 / 34 失败（同一批并行冲突，无新增） |

> 提示词文件是嵌入资源（`Agent.Resources.Prompts.{type}.md`），改完必须重新构建才生效。

---

## 7. 自动化：不再手动更新菜单

### 7.1 脚本 `tools/sut-menu-scan/scan.mjs`

```bash
cd tools/sut-menu-scan && npm i
SUT_USER=administrator SUT_PASS=*** node scan.mjs            # 只看差异
SUT_USER=administrator SUT_PASS=*** node scan.mjs --update   # 写回
```

流程：登录 → 逐个点一级菜单 → 记录二级 → **只替换 systemarch.md 的标记块**：

```
<!-- MENUS:BEGIN 由 tools/sut-menu-scan 自动生成，勿手改 -->
（菜单表）
<!-- MENUS:END -->
```

**块外的人工内容一律不动**（模块语义、差异标注）。这是"可反复跑、幂等、不覆盖人写的东西"的关键。

用**系统 Chrome**（`executablePath`），不需要 `npx playwright install`。

**实测**：跑一次输出「与现有文档一致，无需更新」——说明渲染格式与文档完全对齐（幂等）。

### 7.2 门禁 `verify-prompt-menu-sync`

| 断言 | 内容 |
|---|---|
| M1 | systemarch.md 有菜单标记块（否则脚本无法维护） |
| M2 | 块内有「一级菜单」代码块 |
| M3 | 一级菜单数量合理（5~20） |
| M4 | postrule.md 有 menuTexts 数组 |
| M5 | **menuTexts 覆盖全部一级菜单（少一个就 FAIL）** |

方向是单向的：menuTexts 可以多（「超级管理员」是账号下拉文字），**但不能少**——
少了就是漏配，回放点该菜单不会切主帧，失败现场离根因很远。

实测 5 PASS / 0 FAIL，INFO 正确识别「超级管理员」为允许的额外条目。

### 7.3 技能 `sut-arch-sync`

`src/Agent/Templates/DefaultSkills/sut-arch-sync/SKILL.md`：告诉 Agent 什么时候跑、
怎么跑、跑完必须跑哪个门禁、以及**边界**（只覆盖菜单结构，模块字段仍需人工核对）。

### 7.4 设计取舍：为什么不自动生成整个文档

菜单是**能扫出来的事实**，模块语义（"下位机侧数据为空"、"防抖单位是秒"）**不是**——
那是逐页取证 + 人工判断的产物。全自动生成只会得到一份"看起来完整但全是废话"的文档。

所以拆成两层：
- **可取证**（菜单结构）→ 脚本自动维护，标记块隔离；
- **需判断**（模块说明、差异）→ 人工撰写，脚本不碰。

### 7.5 验证

| 项 | 结果 |
|---|---|
| 脚本实测 | 11 个一级菜单，与文档一致（幂等） |
| `verify-prompt-menu-sync` | 5 PASS / 0 FAIL |
| `DefaultSkillsIntegrityTests` | 5/5（新技能 frontmatter 合规） |
| `build.bat -strict` | 0 warning / 0 error（1:00） |
| 全量单测 | 3015 / 34 失败（并行冲突，无新增） |
