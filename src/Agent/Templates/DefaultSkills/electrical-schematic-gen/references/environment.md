# 环境真源（自包含 · 换机器 / 首次运行先看）

> **本 skill 完全自包含（2026-10-23 起）**：所有运行时资产都在 skill 目录的 `runtime/` 下，
> 不依赖 TestStudio 仓库、不需要 `C:/TestStudio`、**不要去本机找源码**。
> 早期版本假设的 `C:\TestStudio\...\scripts\build-electrical.mjs`、`page-catalog.json`、
> `symbolLibrary.js` **都不存在，也不需要**。下面每条都是实测路径与命令；照此执行。

## 1. skill 目录布局（整份拷贝即用，约 2.3 MB）

```
<skill>/
├── SKILL.md                        # 主说明（工作流六步）
├── SKILL-CALL-SUMMARY.md           # 一次完整调用的复盘（照抄流程与避坑）
├── references/                     # symbol-ports / wire-iron-rules / page-layout
│                                   # / build-pipeline / environment（本文）
├── scripts/
│   ├── scaffold.mjs                # 从 runtime/blueprint.mjs 生成 build 骨架（--out 指定产物目录）
│   ├── check-coords.mjs            # 蓝图静态同轴校验（符号真源取 runtime/Electrical/js）
│   └── deliver-to-studio.mjs       # 交付进产品（需 TestStudio 运行，127.0.0.1:5567）
└── runtime/                        # ★ 自包含运行时（缺任何文件都会在第一步明确报错）
    ├── blueprint.mjs               # 已验证蓝本：15 页电机正反转（scaffold 的底本，也可直接跑）
    ├── report-engine.mjs           # 报表引擎（9 张表单自动回填）
    ├── page-builder-inject.js      # 共享注入器（toPageSpec / INJECT_* / applyCrossRefsToPageJson）
    ├── Electrical/                 # 前端渲染运行时：index.html + x6.min.js + dagre.min.js
    │   ├── index.html              #   + css/ + js/1..16（符号库/铁律/表格/交叉引用真源）
    │   └── js/2.symboldef.js       # 符号端口/尺寸真源（3.graphdef.js 布置页、13.systemdef.js 系统图）
    ├── probe-wire-clearance.mjs    # 审图探针（20 类检查）
    ├── verify-contract.js          # 契约套件
    └── dump-symbols.mjs            # 离线符号表导出
```

**没有** `page-catalog.json`、**没有** `scripts/build-electrical.mjs`、**没有** `symbolLibrary.js`。
坐标真源 = `references/symbol-ports.md` + `runtime/Electrical/js/` 下的 `SYMBOL_DEFS`
（`check-coords.mjs` 与 `dump-symbols.mjs` 就是这么算的）。

## 2. 运行前提（只有两条）

1. **node ≥ 18**（脚本用 ESM + fetch，无第三方依赖，不需要 npm install）。
2. **一个 Chromium 内核浏览器**（Chrome 或 Edge）：脚本按 `CANDIDATES` 列表自动探测，
   找不到时用 `EDGE_PATH=<浏览器可执行文件>` 覆盖。无头启动 + CDP，**不需要启动 TestStudio**。

出图页面 = `file:///<skill>/runtime/Electrical/index.html`（蓝本内已写好，随 skill 走）。

## 3. 标准执行链（在任意工作目录执行，不需要在仓库里）

```bash
SKILL=<skill 目录>          # 例如 C:/Users/you/.workbuddy/skills/electrical-schematic-gen
WORK=<你的工作目录>          # build 脚本、产物（out/）、截图都落这里

# 1) 生成骨架（--out 指定产物目录，默认 <cwd>/out）
node $SKILL/scripts/scaffold.mjs $WORK/build-xxx.mjs --name "项目名" --no "PRJ-001"

# 2) 填 PAGES（坐标照 references/symbol-ports.md + page-layout.md + wire-iron-rules.md）

# 3) 静态预检：schematic 页必须 0 不同轴；system/graphic/table 页豁免
node $SKILL/scripts/check-coords.mjs $WORK/build-xxx.mjs

# 4) 真 Chromium + CDP 逐页生成
node $WORK/build-xxx.mjs --diag        # 体检：符号白名单/越界/压标题栏/孤儿边/铁律/报表（不出产物）
node $WORK/build-xxx.mjs               # 正式生成（铁律终检不过不写 .elecproj）
node $WORK/build-xxx.mjs --preview     # 出 PNG 目检

# 5) 两道验证
node $SKILL/runtime/verify-contract.js $WORK/out/<产物>.elecproj
PROJ_PATH=$WORK/out/<产物>.elecproj node $SKILL/runtime/probe-wire-clearance.mjs

# 6) 交付进产品（仅此步需要 TestStudio 在跑，5567）
node $SKILL/scripts/deliver-to-studio.mjs $WORK/out/<产物>.elecproj
```

## 4. 产物与工作目录约定

- 产物：`<cwd 或 --out 指定目录>/out/<SLUG>.elecproj`（+ `.pages.json` + `shots/` 截图）。
- 想随 TestStudio 发布：把 .elecproj 放进产品 `src/ElectricalModule/Resources/`
  并在 `DemoProjectService` 模板清单加一项（固定 Id/资源名/缓存名三件套）——
  **这只是可选的产品化动作，与生成链路无关**。

## 5. 实测基线（可作为"通路正常"的对照）

- `node runtime/blueprint.mjs --diag` → **15 页 / 136 节点 / 109 连线 / 异常 0 / 铁律 0**（Edge，约 46 秒）。
- `node scripts/check-coords.mjs runtime/blueprint.mjs` → **107 条边 0 不同轴**，
  另豁免 2 条（graphic/system 页，铁律⑥）。
- 2026-10-23 隔离环境复测：skill 目录拷贝到**无 TestStudio 源码**的干净目录，
  scaffold → check-coords → build → probe 全链路通过（`STUDIO_REPO` 置为不存在路径也不受影响）。
- 若 `--diag` 卡在"等待 CDP 超时"：确认浏览器可执行文件存在、且没有残留的
  `--user-data-dir` 临时目录被占用；必要时用 `EDGE_PATH` 覆盖探测结果。
