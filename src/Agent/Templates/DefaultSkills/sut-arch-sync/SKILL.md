---
name: sut-arch-sync
version: 1.0.0
description: 扫描被测系统（国产数采网关）的菜单结构并更新 systemarch.md 的自动生成块。SUT 升级后、用户说「菜单对不上/架构文档过时」、或 verify-prompt-menu-sync 报 FAIL 时使用。
license: MIT
compatibility: 需要能登录 SUT 的凭据与系统 Chrome；脚本在 tools/sut-menu-scan/，用 Playwright 驱动。
---
# sut-arch-sync —— 扫描 SUT 菜单并更新系统架构文档

## 什么时候用

- SUT（国产数采网关）**升级后**，菜单可能增删改 —— 提示词里的架构文档要跟着变。
- 用户说「菜单对不上」「架构文档过时」「新增了 XX 菜单」。
- 交付前自检：`verify-prompt-menu-sync` 报 FAIL 时。

## 它做什么

```
登录 SUT → 逐个点一级菜单 → 记录二级菜单
  → 只替换 systemarch.md 里 <!-- MENUS:BEGIN --> ... <!-- MENUS:END --> 块
  → 块外的人工说明（模块语义、差异标注）一律不动
```

**为什么不整体重写**：菜单是能扫出来的事实，模块语义不是。脚本只维护可取证的部分，
人工内容保留 —— 这样可反复跑、幂等、不会覆盖人写的判断。

## 怎么跑

```bash
cd tools/sut-menu-scan
npm i                      # 首次
SUT_USER=administrator SUT_PASS=*** node scan.mjs            # 只看差异，不写
SUT_USER=administrator SUT_PASS=*** node scan.mjs --update   # 写回 systemarch.md
```

- `SUT_URL` 可选，默认 `https://192.168.18.149/login`。
- 用**系统 Chrome**（`C:/Program Files/Google/Chrome/Application/chrome.exe`），
  不需要 `npx playwright install`；换机器用 `CHROME_PATH` 指定。
- 输出会列出「+ 新增 / - 删除 / ~ 二级变化」，先看差异再决定是否 `--update`。

## 跑完必须做

```bash
dotnet run --project src/ChatModule/tools/verify-prompt-menu-sync/verify-prompt-menu-sync.csproj
```

它比对 `systemarch.md` 的菜单块与 `postrule.md` 的 `menuTexts`：
**少一个就 FAIL**（少配 = 回放时点该菜单不切主帧，失败现场离根因很远）。

## 边界

- 只覆盖**菜单结构**。模块字段/差异（如"下位机侧为空"）仍需人工核对页面后手写。
- 点一级菜单会**整页跳转**（`?dt=195→200`），iframe 被重建；脚本已按"每次重新读主 frame"处理。
- 需要能登录的凭据；没有时不要猜，问用户要。
