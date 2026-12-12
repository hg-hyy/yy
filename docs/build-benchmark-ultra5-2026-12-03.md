# 本机全量编译性能基准（2026-12-03）

> 代码版本：`65f18665`（测量期间未改动源码；仅工作记忆文件有未提交修改）。
> 用途：确定本机完整解决方案全量编译的最快可执行配置，记录硬件/软件基线与测量口径，供后续同机对比。

## 1. 结论

**本机最快完整解决方案全量编译：中位 36.64 s，最好 33.96 s（0 error / 13 warning）。**

```bash
dotnet build TestStudio.slnx -c Debug --no-restore -t:Rebuild -p:FastDevBuild=true -m:8
```

| 参照 | 耗时 | 相对最快 |
|---|---|---|
| 串行档 `-m:1 -v:m`（默认档） | 128.46 s | 约 3.5× 慢 |
| 默认并行 14 节点（默认档，冷/热） | 62.80 s / 45.54 s | 约 1.7× / 1.2× 慢 |
| **最快档 `FastDevBuild=true -m:8`** | **36.64 s（中位）** | 1× |
| 无改动增量（对照） | 6.19 s | — |

FastDev 档屏蔽分析器与 SourceLink，警告由 238 条降为 13 条，**仅用于本地验证**；提交前必须用默认档复验 0 warning 门禁。

## 2. 本机配置

| 项 | 值 |
|---|---|
| 操作系统 | Windows 11 家庭版 中文版，10.0.26300（Build 26300），64 位 |
| CPU | Intel(R) Core(TM) Ultra 5 225H，14 物理核 / 14 逻辑线程 |
| 内存 | 31.43 GB 物理（测量时可用约 18.5 GB）；提交上限 36.18 GB，余量约 20.1 GB |
| 系统盘 | C: 952.4 GB，剩余 180.5 GB |
| .NET SDK | 10.0.402（`C:\Program Files\dotnet\sdk`） |
| 解决方案 | `TestStudio.slnx`，17 工程（16 产品 + `Tests/StudioTest`），TFM `net10.0-windows10.0.19041.0` |
| 构建入口 | 仓库根 `build.ps1`（固定 `-m:1 -v:m`，TEMP/TMP 重定向到 `.build-tmp`）；测速时按需要直接调 `dotnet build` |

历史基线 `docs/build-optimization-2026-11-30.md` §11 的 159 s 出自旧机（可用物理内存仅 0.8 GB、物理总量 11.76 GB）。本机 159 s → 36 s 的差主要来自硬件与并行度，**不能归因于代码优化**。

## 3. 测量口径

- 目标：`TestStudio.slnx` 完整解决方案；全量定义为 `-t:Rebuild`（先 Clean 再 Build），`--no-restore` 排除 NuGet 还原。
- 计时：以 dotnet 自报的「已用时间」为准；外层秒表含 `dotnet build-server shutdown` 与临时目录清理，通常高 0.3~1 s。
- 环境控制：构建期间 `TEMP`/`TMP` 指向仓库 `.build-tmp`（bash 需转 Windows 路径），结束后 shutdown 构建节点并删除该目录，避免强杀残留。
- 无干扰前提：构建前确认无 `TestStudio.exe` / 常驻 `dotnet` 进程；测量期间不并行 `dotnet run`（会触发 `CS2012`）。
- 统计规则：单次波动达 ±6~15 s，结论取中位数；最快值仅作观测极值。

## 4. 测量结果

### 4.1 配置扫描（首轮，dotnet 自报）

| 配置 | 耗时 | 结果 |
|---|---:|---|
| `-m:1 -v:m` 默认档（经 `build.ps1`） | 128.46 s | 0 error / 238 warning |
| 默认并行 14 节点 + 默认详细度 | 62.80 s | 0 error / 238 warning |
| `-p:FastDevBuild=true` + 默认并行 | 56.89 s | 0 error / 13 warning |
| `FastDevBuild` + `RunAnalyzers=false` + `EnableNETAnalyzers=false`（默认并行） | 43.34 s | 0 error / 13 warning |
| **`FastDevBuild` + `-m:8`** | **36.64 s** | 0 error / 13 warning |
| `FastDevBuild` + `-m:8` + 全关分析器 + `DebugType=None` | 37.29 s | 0 error / 13 warning |
| 全关分析器 + `-m:8` | 52.87 s | 0 error / 13 warning |
| 全关分析器 + `-m:6` | 43.66 s | 0 error / 13 warning |
| 全关分析器 + `-m:4` | 43.13 s | 0 error / 13 warning |

### 4.2 交错重复验证（抵消负载漂移）

| 配置 | 三次耗时 | 中位 | 最好 |
|---|---|---:|---:|
| A = `FastDevBuild=true -m:8` | 36.64 / 46.80 / 33.96 s | **36.64 s** | **33.96 s** |
| B = A + 全关分析器 + `DebugType=None` + `DebugSymbols=false` | 37.29 / 42.92 / 38.85 s | 38.85 s | 37.29 s |

B 相对 A 无稳定收益，且改变产物（无 PDB），不采用。

### 4.3 参考测量

| 场景 | 耗时 |
|---|---:|
| 仅产品 16 工程（临时 slnx 排除测试工程）+ `FastDevBuild -m:8` | 44.90 s |
| 探索结束后默认档完整 Rebuild（恢复产物，热态） | 45.54 s |
| 无改动增量（默认档） | 6.19 s |

## 5. 判读

1. **并行度是本机最大可控变量**：14 节点下 12 个 WPF 项目的 `_wpftmp` 二次编译互相争用；`-m:8` 反而比默认并行快约 1.3~1.7×，比串行快约 3.5×。
2. **分析器只能省一部分**：`FastDevBuild` 从默认并行 62.8 s 降至 56.9 s；再叠加 `RunAnalyzers=false` / `EnableNETAnalyzers=false` / 去 PDB，中位反而略高，属噪声范围。
3. **测试工程不是主要成本**：排除 `Tests/StudioTest` 的 44.9 s 落在完整方案的波动区间内；238 条警告全来自该工程的 xUnit1031/1051/1013 与 CS8601/8602 存量，产品工程 0 warning。
4. **不可尝试的项**：`SkipGetTargetFrameworkProperties` 已在 `docs/build-optimization-2026-11-30.md` §11.4 证伪并回退；关闭 `GenerateTemporaryTargetAssembly` 会使 XAML Pass2 编译不完整。

## 6. 使用建议

- 日常修改后本地验证：`-p:FastDevBuild=true -m:8`（约 34~37 s），注意此时警告被屏蔽。
- 提交前：`dotnet build TestStudio.slnx -c Debug --no-restore -m:1`（默认档，要求 0 warning）；本轮探索后已用默认档 Rebuild 恢复产物。
- 需要稳定可比的数字时，至少跑两次取中位；不要拿单次冷启动与单次热启动比较。
- 不要把 `-t:Rebuild` 的耗时与无改动增量（6 s）混为一谈；后者 `CoreCompile` 几乎不执行，时间在项目评估与引用解析。

## 7. 附录

日志均位于 `logs/build-timing-2026-12-03-*.log`：`full-rebuild`、`incremental`、`parallel-rebuild`、`FASTDEV`、`NOANALYZERS`、`FASTDEV_M8`、`NA_M8`、`NA_M6`、`NA_M4`、`NA_M8_NOPDB`、`REP_A1`/`REP_B1`/`REP_A2`/`REP_B2`、`PRODONLY_FASTDEV_M8`、`RESTORE_DEFAULT`。

清理状态：临时 `TestStudio-product-only.slnx` 与 `.build-tmp` 均已删除；构建节点已 shutdown。测量结论同步记入 `.workbuddy/memory/2026-12-03.md`。

## 8. 后续变化（同日，供读表时校正）

本文数据是 `65f18665` 时点的快照，之后发生了两件与"警告数"相关的变化，读表时请按此校正：

1. **警告基线已归零**：`66fc092d` 修复了 `Tests/StudioTest` 的 238 条存量（xUnit1031 28 条改 async、CS8601/8602 13 条、xUnit1013 1 条、xUnit1051 196 条按规则抑制）。因此文中"238 warning / FastDev 降至 13"只描述当时状态；现在默认档同样是 **0 warning**，`FastDevBuild` 不再有"少 225 条警告"的表象差异，它的收益只剩分析器与 SourceLink 的执行时间。
2. **默认档实测重现性**：修复后默认档完整 Rebuild 实测 **1m07s（0 warning）**，与文中 62.80 s 同一量级但不同时点。本机单次波动可达 ±15 s，跨时点比较无意义——要比就同一次会话内连跑两次取中位。

结论不变：`-p:FastDevBuild=true -m:8` 仍是本机最快的本地验证档，提交前仍应用默认档（现在的要求是 0 warning）。
