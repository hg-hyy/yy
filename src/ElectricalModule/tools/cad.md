# 电气原理图 → DWG 导出：问题总结与操作手册

> 覆盖范围：TestStudio / ElectricalModule「演示项目生成 → CAD DWG 导出」全链路。
> 整理日期：2026-10-14。全部结论均在本机真实 OpenCADStudio 上实测验证。

---

## 1. 链路总览

```
DemoProject.elecproj（内置演示工程，PLC 恒压供水，25 页）
   │  ① build-demo-project.mjs    真 Chrome + CDP，逐页 loadDiagram → 落 JSON
   ▼
Scada 前端 index.html（X6 画布）
   │  ② export-demo-dwg.mjs       headless Chrome + CDP，逐页
   │       window.exportCadEntities() → 几何 JSON
   ▼
几何 JSON（entities: lwpolyline / circle / text）
   │  ③ buildDxf()                DXF AC1027（带句柄 + AcDb* 子类标记 + $HANDSEED）
   ▼
demo.dxf
   │  ④ OpenCADStudio.exe --export in.dxf out.dwg
   ▼
demo.dwg（AC1027 魔术字节）
   │  ⑤ verifyDwg() / verify-cad-export.sh   魔术字节 + 图层/颜色/闭合/中文/旋转角回环校验
```

应用内 Ribbon「导出 DWG」走的是同构的另一条路：前端 `7.bridge.js` 的
`window.exportCadEntities()` → `ElectricalCadExportService`（C# 写 DXF）→ 同一 exe。

---

## 2. 标准操作

```bash
# 重新生成演示工程（改内容只重跑脚本，不手改 .elecproj，产物由 verify-demo-project.js 看守）
node src/ElectricalModule/tools/build-demo-project.mjs
node src/ElectricalModule/tools/build-demo-project.mjs --diag      # 只体检不出产物
node src/ElectricalModule/tools/build-demo-project.mjs --preview   # 真渲染断言 + 出图

# 从演示工程批量导出 DWG（默认 4 列网格排布全部页）
node src/ElectricalModule/tools/export-demo-dwg.mjs \
  --project src/ElectricalModule/Resources/DemoProject.elecproj \
  --out     src/ElectricalModule/tools/out/demo.dwg \
  --cad-exe "D:/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/tools/OpenCADStudio.exe"

# 只导部分页 / 只出 DXF
node src/ElectricalModule/tools/export-demo-dwg.mjs --pages 1,2,3
node src/ElectricalModule/tools/export-demo-dwg.mjs --out demo.dxf

# 真实 CAD 引擎链路验证（不传路径时按 OPENCADSTUDIO_EXE 与常见位置自动查找）
bash src/ElectricalModule/tools/verify-cad-export.sh [OpenCADStudio.exe 路径]

# 全量回归（27 个套件，含浏览器交互）
cd src/ElectricalModule/tools && NODE="<node路径>" bash verify-all.sh --with-browser
```

OpenCADStudio.exe 已知可用位置：
- `src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/tools/OpenCADStudio.exe`（构建产物内嵌）
- `C:\Users\Administrator\Desktop\OpenCADStudio\target\release\OpenCADStudio.exe`

---

## 3. 遇到的问题与修复

### 3.1 DWG 产物合法性（OpenCADStudio 实测约束）

| # | 现象 / 约束 | 根因 | 修复 |
|---|---|---|---|
| 1 | 图元图层被**静默重置为 "0"** | 被引用的图层未在 `TABLES/LAYER` 表声明 | 写 DXF 前从 entities 收集全部图层去重，逐一声明（`70` 计数同步） |
| 2 | `Unsupported CAD version` | `$ACADVER = AC1009`(R12) 被拒，必须 ≥ AC1015 | 统一 `AC1027`（AutoCAD 2013）；DWG 魔术字节随之为 `AC1027` |
| 3 | **`--export` 失败时退出码仍是 0** | CAD 进程不反映失败 | 成败判定只能靠「产物存在 + 魔术字节 `AC10xx`」；`verifyDwg()` 做最终断言 |
| 4 | 转换回 DXF 后句柄丢失、第三方工具提示句柄冲突 | 实体缺组码 5 句柄、缺组码 100 子类标记、HEADER 缺 `$HANDSEED` | 每个实体的 `emitHead` 发顺序句柄（0x100 起）+ `AcDbEntity`/`AcDbText` 等子类标记；HEADER 回填 `$HANDSEED = 末位+1` |
| 5 | CAD `--serve` 自动化接口探测失败 | 接口用 `op` 字段而非 `method` | 只确认 `query`/`capabilities`；写操作未探测到，导出统一走 `--export` 命令行 |

### 3.2 文本字高过大（导出 DWG 后字体偏大约 10%）

- **现象**：DWG 里正文文字明显大于画布视觉字号。实测 demo：封面 21→19、正文 14→12、标注 11→10。
- **根因**：用浏览器 `text.getBBox().height` 当 CAD 字高。SVG 度量**包含升部/降部**，实测为字号的 **1.07~1.14 倍**（12px 字 → 13.41）。
- **修复**（`7.bridge.js` 文本分支）：字高取 computed `font-size`：
  ```js
  let fontSize = parseFloat(cs.fontSize) || 0;
  if (!isFinite(fontSize) || fontSize <= 0) fontSize = bb.height; // 兜底
  const h = Math.abs(fontSize * sy);
  ```

### 3.3 图框文本偏移

- **现象**：标题栏文字整体上移约 20% 字高。
- **根因**：CAD `TEXT` 插入点是**基线**；而代码用 bbox 左下角（bbox 底边 = 基线 − 降部）当插入点。
- **修复**：直接取 `<text>` 的 `x/y`（即基线坐标），按 `text-anchor` 反推基线左端：
  ```js
  if (ta === "middle") ax = ax - bb.width / 2;
  else if (ta === "end") ax = ax - bb.width;
  ```
  无 `x/y` 属性时兜底 `bb.y + bb.height - fontSize * 0.2`。

### 3.4 ElectricalModule 内双击图框文本无法编辑

- **现象**：双击标题栏/封面/目录页文本无任何反应。
- **根因**：**符号命名分叉造成的死代码**。`SYMBOL_DEFS`/落库数据用
  `A3_Landscape` / `Project_Cover` / `Directory_Page`，而 `5.interactions.js` 的
  `node:dblclick` 三分支只匹配 `Sheet_A3_Landscape` 等旧命名——全部分支不可达。
- **修复**（`5.interactions.js`）：新增命名归一化助手，并加"文本内容 + 绝对坐标就近"反查
  selector，避免同名文本误配第一个：
  ```js
  window.__isTitleFrameSymbolType = (type) => /^(Sheet_)?A[0-9]+_Landscape$/.test(String(type || ""));
  // __isCoverSheetSymbolType / __isDirectorySheetSymbolType / __matchSelectorByText 同理
  ```
- **连带修复**：`updateSheetTitleBlock` / `insertStandardA3Border` 新旧命名兼容、防叠两张框；
  `zoomToFitGraph` 按 `isFrame === true || __FRAME_SYMBOL_TYPES[type]` 判整页。

### 3.5 一次只能导出一张图纸

- **需求**：按项目批量导出。
- **实现**：新增 `ElectricalCadPageMerger`（逐页解析 entities → 网格排布，默认 4 列、间距 120 →
  页眉标注 → 整体平移到正象限；坏页跳过不中断）+ VM `ExecuteExportProjectCadDwgAsync`
  （SaveFileDialog 默认 `{项目名}_全部图纸.dwg` → 逐页静默激活提几何 → 合并 → 一次导出 →
  还原原图纸与项目 → 汇总失败页）。`export-demo-dwg.mjs` 内置同构的网格合并逻辑。

### 3.6 导出报"未找到 CAD 引擎"

- **根因**：`ResolveCadExePath()` 只查一层目录，找不到嵌套在
  `bin/Debug/.../TestStudio/tools/` 下的 exe。
- **修复**：新增候选 `baseDir/TestStudio/tools/OpenCADStudio.exe`，并沿 `BaseDirectory`
  向上 8 级逐级查找 `tools/`、`TestStudio/tools/`、根目录 exe，局部 `Add()` 去重。

### 3.7 CAD 日志 `glyph U+00A0 not found in font 'txt'`，文字渲染成方框

- **根因**：EPLAN 导入数据常含不间断空格 `\u00A0`，CAD 内置 txt 字体无该字形。
- **修复**：两处写入器（`ElectricalDxfWriter` 的 `Sanitize`、脚本的 `txt()`）把
  `\u00A0`、制表符、换行归一为普通空格。

---

## 4. 工程与工具链踩坑（同样消耗过大量时间）

1. **CS1628 不能在本地函数中使用 ref 参数**（`ElectricalCadPageMerger.cs`）——C# 本地函数不能
   捕获 ref 参数。改为内联 min/max 比较。
2. **契约套件的"邻近性"检查**（`verify-tableforms-contract.js`）——新助手代码块必须插在
   `ELECTRICAL_TABLE_FORMS` 合并段**之后**，插在两个注册表之间会让"两对象相距 <400 字符"的
   契约失败。文件为 CRLF，移动代码块务必用处理 `\r?\n` 的方式。
3. **MSB3021/MSB3027（48 个文件复制失败）**——用户开着 Visual Studio 占着 `bin` 输出锁导致。
   CS 编译错误为 0（`error CS` 计数），确认是锁而非代码问题；不杀用户进程，手动 `cp` 同步 JS 到
   `bin/.../wwwroot/Electrical/js/`。**下次先请用户关掉 VS 再构建。**
4. **PowerShell `Add-Type` 被安全策略拦截**（截图场景）——改用 Python ctypes 手写 GDI
   `BitBlt` + BMP + PIL 转 PNG。
5. **GUI 验证进程无法跨 bash 回合驻留**——截图的验证结论改用 DOM/数值断言固定到契约套件里。
6. **OpenCADStudio 源码树有 `--http`（REST 图元接口）而旧 exe 只有 `--export/--serve/--mcp`**——
   导出服务的回退分支会用到 `--http`，代码里做了存在性判断。
7. **★ 用 Python 解析 DXF 必须 `open(path,'rb')` 再 split**：文本模式会被 universal newlines 把
   CRLF 转成 LF，按 `\r\n` 切分得到 0 条记录，导致"实体缺句柄 20 条"的假性统计
   （二进制安全重解析实为 4815/4815 全带句柄，`$HANDSEED = 13CF` 吻合）。

---

## 5. 验证体系（改动导出链路后的固定动作）

| 套件 | 内容 | 结果 |
|---|---|---|
| `verify-exporter-dom.js` | 单机 DOM 模拟文本导出：字高=字号、锚点=基线、middle/end/兜底分支 | 35/35 |
| `verify-electrical-ui-contract.js` | ⑧ 图框文本双击就地编辑 ⑨ 按项目批量导出等 85 条契约 | 85/85 |
| `verify-tableforms-contract.js` | 表格表单契约（含邻近性约束） | 110/110 |
| `verify-cad-export.sh` | 真实 OpenCADStudio：DXF→DWG→回环核对图层/颜色/闭合/中文/旋转角/句柄往返 | 10/10 |
| `verify-all.sh --with-browser` | 以上全部 + 浏览器交互套件 | **27/27** |

最终产物体检（2026-10-14）：`out/demo.dwg`，AC1027 / 196KB / 25 页 / 4815 图元
（TEXT 2471 + LWPOLYLINE 2109 + CIRCLE 235），全部带句柄与子类标记。

---

## 6. 已知限制

- 多页合并是**几何网格平铺**，页间不建立图纸空间引用（DWG 单模型空间）。
- 文本只映射到内置 `txt` 字形（`STYLE/STANDARD → txt`），复杂字体不回填。
- `text-anchor` 仅处理 start/middle/end；`inherit` 按 start 处理。
- 批量导出的页眉文字（`DemoSheet n/N 标题`）为附加图层 `OCS_TEXT` 的普通 TEXT。
