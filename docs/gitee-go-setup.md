# Gitee Go 接入说明（2026-12-03）

## 1. 先说结论与边界

仓库里已经有 `.workflow/gitee-go-windows.yml`，但**不能保证粘贴即用**——原因不是猜的：

| 已核实 | 来源 |
|---|---|
| `.workflow/*.yml` 的结构：`version/name/displayName/triggers/stages/steps/commands/artifacts` | Gitee Go 官方帮助中心 + 多个真实仓库样例 |
| 云端编译插件只有 Maven / Gradle / Ant / Golang / Node.js / PHP / Python / GCC，**没有 .NET** | 官方「云端编译插件」页 |
| 云端插件的基础镜像是 CentOS / Ubuntu，**没有 Windows** | 同上 |
| Windows 构建需要**自托管 Runner**（`gitee-runner register --executor shell`） | 第三方迁移文章；**这一条未在官方文档核实** |
| 自托管 Windows 节点上「执行任意命令」的 step 标识（我写了 `build@general`） | **未核实** —— 需你在 UI 生成后替换 |

所以：**必须用自托管 Windows 节点**，且 YAML 里的 `step:` 值要按 Gitee Go UI 生成的为准。

## 2. 节点准备

1. Windows 10/11，装 **.NET 10 SDK**（`dotnet --version` 应输出 10.0.x）
2. 装 **Git for Windows**，确保 `bash` 在 PATH（30 套门禁是 `verify-all.sh`）
3. 内存 ≥ 16GB —— 并行构建在这套工程上触发过 `MSB4166 配额不足`，`ci.ps1` 固定 `-m:1`
4. 节点上**不要运行 TestStudio**：产品会锁住 `bin`，构建报 `MSB3027`
5. 注册 Runner（据第三方文章，命令细节以 Gitee Go 界面给出的为准）：

```powershell
.\gitee-runner register --url https://go.gitee.com --token <你的token> --name windows-builder --executor shell
```

## 3. 让 YAML 变成可运行

最稳的路径是**让 UI 生成 step 标识**，而不是照我猜的写：

1. Gitee Go → 项目 → 新建流水线 → 添加阶段 → 添加步骤 → 选「自定义命令 / Shell」
2. 命令填 `powershell -NoProfile -ExecutionPolicy Bypass -File ci.ps1`
3. 查看生成的 YAML，把其中 `step:` 的值复制到 `.workflow/gitee-go-windows.yml` 里那两处
   `step: build@general`（标了注释）
4. 删掉文件头的注意事项注释，提交

其余部分（`triggers` / `stages` / `commands` / `artifacts`）都是从真实样例抄的结构，
一般不用改。

## 4. 两条流水线

| Stage | 触发 | 做什么 | 耗时 |
|---|---|---|---|
| `build-test` | 自动（push 到 main / feature/agent-host-web） | `ci.ps1`：环境 → 还原 → 构建 → 112 条稳定单测 → 30 套门禁 | 热态 ~8 分钟 |
| `package` | 手动 | `publish-app.ps1`：单文件发布 + 11 项资产校验 | 增量 30 秒 / 冷 13 分钟 |

发布包约 400MB，已作为 `TESTSTUDIO_RELEASE` 暂存（Gitee Go 暂存产物 7 天）。

## 5. 失败排查

| 现象 | 原因 |
|---|---|
| `MSB3027 文件被占用` | 节点上有运行中的 TestStudio，关掉 |
| `NETSDK1004` | ci.ps1 会自动 restore；若还报，检查节点磁盘/网络 |
| 门禁报找不到 bash | Git for Windows 未装或 bash 不在 PATH |
| `已添加项。字典中的关键字 HTTPS_PROXY` | 老版本 ci.ps1 的 Start-Process 问题；当前版本已修 |
| 流水线根本没触发 | 检查 `triggers.push.branches.include` 是否包含你的分支 |
| step 类型报错 | 就是 §3 说的 `build@general` 未核实，换成 UI 生成的值 |
