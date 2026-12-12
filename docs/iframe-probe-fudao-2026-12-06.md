# 富岛平台 iframe 结构与定位实测（2026-12-06）

> 探测对象：`https://192.168.18.149/login`（账号 administrator）。
> 目的：回答"iframe 切换/表单输入能否优化、为什么找不到一级/二级菜单和内部按钮"。
> 方法：Playwright 1.65 + 本机 Chrome，headless，脚本逐层 dump frame 与 DOM。

## 1. 真实结构（三层，但只有两层是 frame）

```
主 frame  /index/appframe?dt=239&ts=...
├─ 顶部一级菜单（el-menu--horizontal，12 项）
│    系统概览 / 数据查询 / 采集配置 / 发布配置 / 报警管理 / 日志管理 /
│    设备管理 ×2 / 运行配置 / 系统管理 / 个人中心 / 配置中心
├─ 二级菜单（点一级后**在主 frame 追加**）
│    点位查询 / 历史查询 / UA标签点测试 / DA标签点测试 / 标签扫描
└─ <iframe name="radpFrame239" id="sframe239" src="/scwg/#/generalize">
      └─ 内容区（SPA，hash 路由）：表格 3 个 / 50 行、按钮「查询」「结果导出」、
         输入框「请选择采集源」「请输入标签点」「请选择质量」
```

## 2. 三个决定性事实

### 2.1 点一级菜单 = 主页面整页跳转 + iframe 重建

| | 点「数据查询」前 | 点后 |
|---|---|---|
| 主 frame URL | `?dt=239&ts=…` | **`?dt=244&ts=…`** |
| iframe name | `radpFrame239` | **`radpFrame244`** |
| iframe id | `sframe239` | **`sframe244`** |
| iframe src | `/scwg/#/generalize` | `/scwg/#/tagsSnapshot` |

**name 与 id 都变了。** 任何"记住 frame name / 缓存 frame 对象"的做法，在这一步之后全部失效 ——
这是"找不到二级菜单和内部按钮"的第一原因。

### 2.2 二级菜单在**主 frame**，不在 iframe 里

点一级后，`点位查询` 等 5 项作为 `li.el-menu-item` 出现在**主 frame**。
如果工具此时上下文停在 iframe 内去找二级菜单，必然找不到 —— 第二原因。

### 2.3 同名文字跨层冲突

穿透查找「查询」时，最先命中的是 **主 frame 的二级菜单** `li.el-menu-item`，
而不是 iframe 里的「查询」按钮。按文字点击会点错层 —— 第三原因。

（「导出」正确命中 `radpFrame244 > button.el-button--primary`，说明穿透本身可行，
但必须带 tag 约束。）

## 3. 结论：不要"切换 iframe"，要"每次动态解析 + 自动穿透"

### 3.1 为什么显式切换是错的

现有 `BrowserSwitchFrame` 要求显式 `enter / main / byUrl`，等于把"我知道目标在哪一层"
这个判断推给模型。而实测结构是：

- 一级菜单 → 主 frame（跳转后 iframe 重建）
- 二级菜单 → 主 frame
- 功能按钮/表格/输入 → iframe（每点一次二级就换 `ts`，可能重建）

模型无法可靠维护"我现在在第几层"，而且**任何缓存都会因为 `radpFrame{N}` 变化而失效**。

### 3.2 建议的定位算法（按序尝试，命中即执行）

```
1) 当前上下文（若已在目标 frame）
2) 主 frame            ← 一级/二级菜单、顶部导航
3) 所有子 frame 深度优先 ← 内容区按钮/表格/输入
```

约束：
- **每次操作都重新 `page.frames()`**，禁止缓存 frame 对象与 name；
- 命中后把 `framePath`（如 `(main) > radpFrame244`）回给模型 —— 它需要知道结果来自哪一层；
- **tag 优先于文字**：`button`/`input`/`a` 的精确匹配优先于 `li`/`span` 的包含匹配，
  否则「查询」会点到菜单上（实测已复现）。

### 3.3 表单输入的两个缺口

1. **Element UI 下拉框不是 input**：`请选择采集源` 是 `el-select`，
   需要"点 input → 等弹层 → 点选项"三步，现有 `BrowserType` 做不了。
2. **定位语法要模型记**：现有 `BrowserType` 要求 `placeholder:` / `label:` / CSS 前缀。
   建议改成 `target` 自动识别：含「请选择/请输入」→ placeholder；`#`/`.` 开头 → CSS；
   其他 → label 模糊匹配。

## 4. 落地优先级

| 顺序 | 改动 | 收益 | 风险 |
|---|---|---|---|
| 1 | `BrowserClick`/`BrowserType` 加"自动穿透 + tag 优先" | 直接消除三类"找不到" | 中（要动 `PlaywrightTools` 的定位核心） |
| 2 | `BrowserSwitchFrame` 改"按内容定位"（`contains` 参数） | 保留手动入口，但不再靠 name | 低 |
| 3 | 新增 `BrowserSelect(placeholder, option)` | 覆盖 Element UI 下拉 | 低 |
| 4 | `_boundPage` 缓存加"iframe 已 detach ⇒ 重绑"判据 | 一级菜单跳转后不失败 | 低 |

第 1 项需要完整回归（功能测试全链路依赖定位），建议单独排期；
第 2/3/4 项可以在半天内完成并单独验收。

## 5. 复现脚本要点（已清理，需要时重建）

- `chromium.launch({ executablePath: 'C:/Program Files/Google/Chrome/Application/chrome.exe' })`
  —— 本机 Playwright 未下载 chromium，复用系统 Chrome 即可；
- `newContext({ ignoreHTTPSErrors: true })` —— 站点是自签证书；
- 登录：`input[type=text]` / `input[type=password]` / `button:has-text("登录")`；
- 判断 frame 是否重建：比较 `document.querySelector('iframe').name/id` 前后值。
