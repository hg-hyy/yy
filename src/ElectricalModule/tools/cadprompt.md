# cadprompt.md —— 用 AI 测试「根据输入 → 输出 DWG」全流程

> 目标：把一段自然语言需求（“给我画一张 380V 主电源进线图，三相五线，经断路器
> 到接触器再到电机”）直接变成可导入应用的 `.elecproj` 和 CAD 可读的 `.dwg`。
> 本文档是整个流程的**唯一权威说明**：AI 读它就知道怎么写 spec、怎么跑、
> 怎么算通过。测试过程中发现的新问题，请把结论补回本文档与
> `skill: electrical-demo-dwg-export`（见文末“反馈循环”）。

---

## 1. 全流程一图

```
用户自然语言需求
   │  ① AI 解析需求 → 选符号 / 定图框 / 摆坐标 / 连导线
   ▼
spec JSON（第 2 节格式）
   │  ② gen-electrical-dwg.mjs --spec spec.json --out x.dwg
   │     · headless Chrome 加载前端（SYMBOL_DEFS 真源补齐尺寸/端口）
   │     · 报表引擎回填表格页 → 关联参考 → 逐页审计
   ▼
<name>.elecproj  ← 可手工导入应用核对
   │  ③ 逐页 loadDiagram + exportCadEntities → 几何 JSON
   ▼
<name>.dxf（AC1027，带句柄 + AcDb* 子类标记 + $HANDSEED）
   │  ④ OpenCADStudio.exe --export
   ▼
x.dwg（魔术字节 AC10xx 校验）
```

应用内 Ribbon「导出 DWG」走的是同构的另一条路（前端 `7.bridge.js` →
`ElectricalCadExportService` → 同一 exe），规则与本文档一致。

---

## 2. spec JSON 格式（AI 的产出物）

```json
{
  "projectName": "工程名（会进 .elecproj 与 DWG 页眉）",
  "projectNo": "可选，工程编号",
  "author": "可选",
  "pages": [
    {
      "id": "p1",
      "title": "页标题（进图框标题栏）",
      "pageIndex": 1,
      "sheetKind": "schematic | graphic | system",
      "pageType": "多线原理图 (交互式)",
      "pageDesc": "一句话描述",
      "docType": "EFS1",
      "higher": "GP", "location": "GPDB",
      "frame": "A3_Landscape",
      "tableForm": "Table_PartSummary（表格页才填，否则删掉该行）",
      "nodes": [
        { "id": "g_qf1", "type": "Breaker_3P", "x": 270, "y": 190,
          "label": "QF1",
          "attributes": { "型号": "NSX100F", "额定电流": "100A" } }
      ],
      "edges": [
        { "from": "g_pdp_l1", "fromPort": "1", "to": "g_qf1", "toPort": "1",
          "wireNumber": "L1", "potential": "L1", "vertices": [[290, 152.5]] }
      ]
    }
  ]
}
```

### 页面布局硬约束（审计不过会退出码 4）

- 图幅：`A3_Landscape` = 1050×740；**可用绘图区 x 35..1030，y 36..660**
  （y≥660 是标题栏，压线会报“压标题栏”）。
- 节点坐标是该符号的**左上角**。尺寸不用填（SYMBOL_DEFS 真源补齐），
  但摆位时要考虑真实尺寸，避免重叠/越界。
- 每条边必须连到**已声明端口的真实端口组名**（见第 3 节）；连错 =
  “端口不存在”，连到不存在的节点 = “孤儿边”。
- 一页放不下就拆页（pageIndex 递增），不要硬塞。

### 导线 vertices 三种写法

| 写法 | 含义 |
|---|---|
| `null` / 省略 | 交给全局正交路由器自动避障（默认） |
| `[[x,y], …]` | 显式折线：严格穿过这些点（router=normal + manualRouting） |
| `"auto"` | 自动正交折线：生成期按两端端口真实坐标算拐点 |

- 器件间短连接（十几像素）优先给显式 `vertices`，否则路由器
  会让每个元件净空，折出小台阶造成线段重叠。
- 导线要声明 `potential`（L1/L2/L3/PE/+24V/0V…），否则跨器件边界的那段
  会掉回默认蓝色，出现“颜色断档”。

---

## 3. 可用符号（151 项，摘自 SYMBOL_DEFS）

> ⚠ **端口名以 `dump-symbols.mjs <符号名>` 输出为准**，本文只列常用器件的
> 端口速查。写 spec 前必须对每个用到的符号跑一次 dump：

```bash
node src/ElectricalModule/tools/dump-symbols.mjs Breaker_3P KM_Contactor_Main
```

常用器件端口速查：

| 符号 | 尺寸 | 端口 |
|---|---|---|
| `Potential_Definition_Point` | 20×20 | `1`（圆心） |
| `Breaker_1P / 2P / 3P` | 3P=120×60 | 3P: top 1/3/5, bottom 2/4/6 |
| `KM_Contactor_Main` | 120×60 | top L1/L2/L3, bottom T1/T2/T3 |
| `KM_Contact_NO/NC`、`KM_Aux_LADN02/11/20` | — | dump 为准 |
| `KA_Relay_Coil`、`KT_*`、`FR_ThermalRelay`(120×50) | — | FR: top L1/L2/L3, bottom T1/T2/T3 |
| `Motor_3P` | 80×60 | top U/V/W, bottom PE |
| `Terminal` / `Terminal_PE` | — | dump 为准 |
| `TNode` / `Line_Splitter_Cross/T` / `Corner` / `Diagonal_Cross_Joint` | — | 布线辅件 |
| `PLC_CPU_SR30` / `PLC_Distributed_DI/DQ/AI/AQ` / `PLC_EM_AE08` | — | dump 为准 |
| `Fuse_1P/3P` / `PowerSupply_24V` / `Transformer_CT` | — | dump 为准 |

图框与表单：

| 用途 | 值 |
|---|---|
| A3 横板图框 | `A3_Landscape` |
| 封面 | `Project_Cover` / `Table_Cover` |
| 图纸目录 | `Directory_Page` / `Table_DrawingDirectory` |
| 部件汇总表 | `Table_PartSummary` |
| 电缆总览 / 电缆图表 | `Table_CableOverview` / `Table_CableDiagram` |
| 端子排总览 / 端子图表 | `Table_TerminalStripOverview` / `Table_TerminalDiagram` |
| 材料规格 / 结构标识符 | `Table_MaterialSpec` / `Table_StructureOverview` |

> 表格页（tableForm）的行数据由报表引擎**扫描全工程自动生成**，spec 里
> 不用填；一页放不下报表引擎自动续页。

---

## 4. 跑法

```bash
cd D:/TestStudio/src/ElectricalModule/tools
NODE="/c/Users/Administrator/.workbuddy-ai/binaries/node/versions/22.22.2-6/node.exe"

# 先体检（不出产物，3~10 秒起）
"$NODE" gen-electrical-dwg.mjs --spec my-spec.json --diag

# 全流程 → DWG
"$NODE" gen-electrical-dwg.mjs --spec my-spec.json --out out/my.dwg

# 只出 DXF / 保留 elecproj / 导部分页
"$NODE" gen-electrical-dwg.mjs --spec my-spec.json --out out/my.dxf
"$NODE" gen-electrical-dwg.mjs --spec my-spec.json --out out/my.dwg --elecproj keep.elecproj
"$NODE" gen-electrical-dwg.mjs --spec my-spec.json --out out/my.dwg --pages 1,2
```

依赖：Node 18+、Chrome 或 Edge、`OpenCADStudio.exe`
（默认找 `src/TestStudio/bin/Debug/.../TestStudio/tools/OpenCADStudio.exe`，
可用 `--cad-exe` 或 `OPENCADSTUDIO_EXE` 覆盖）。

### 退出码

| 码 | 含义 | AI 该做什么 |
|---|---|---|
| 0 | 成功 | 校验 DWG 魔术字节，汇报 |
| 2 | 参数/路径错误 | 检查命令行 |
| 3 | spec 有符号库未定义的类型 | 对照第 3 节换符号 |
| 4 | 有页审计不过（越界/压标题栏/孤儿边/端口不存在） | 按输出逐页修坐标/端口/连线 |
| 1 | 其它运行期错误（含 CAD 未产出合法 DWG） | 看 stderr |

---

## 5. 通过标准（AI 自检清单）

1. `--diag` 全页 `✓`：`越界:0 压标题栏:0 孤儿边:0`，无“端口不存在”。
2. 输出里出现 `DWG 已生成: … AC1027 / …KB`（魔术字节 `AC10xx` 已由脚本校验）。
3. `<out>.elecproj` 生成成功（应用可导入：文件 → 打开工程）。
4. DXF 抽查（二进制安全解析，**不要用文本模式**）：

```python
raw = open("out/my.dxf", "rb").read().decode("utf-8", errors="replace")
lines = raw.split("\r\n")
# …断言：每个实体有组码 5（句柄）与 100（AcDb* 子类标记）；
#   $HANDSEED 存在；字高=字号（TEXT 组码 40）
```

5. （可选）真实 CAD 回环：`bash verify-cad-export.sh [OpenCADStudio.exe]`
   → 10/10。

---

## 6. 已知坑（写 spec 前必读）

1. **端口名必须 dump 出来再写**：同名器件端口可能完全不同
   （Breaker_3P 用 1/3/5+2/4/6；KM_Contactor_Main 用 L1/L2/L3+T1/T2/T3）。
2. **别用 `getBBox().height` 概念排版**：前端字高按 font-size；
   导出到 CAD 的 TEXT 插入点是**基线**（SVG `<text>` 的 x/y 即基线）。
3. **NBSP/制表符/换行不要进文本**：CAD txt 字体无 `\u00A0` 字形，
   会渲染成方框（写入器会归一，但 spec 里保持干净更好）。
4. **多页合并是几何网格平铺**（默认 4 列、间距 120），DWG 是单模型空间；
   页眉文字追加在 `OCS_TEXT` 图层。
5. **图幅只有 1050×740**，可用区 995×624；大需求请拆页，别缩符号。
6. 关联参考（中断点 / 继电器-接触器跨页参考）由前端自动算，
   spec 不用管；但它只对中断点与 EPLAN_XREF_DEVICE_TYPES 表里的器件生效。

---

## 7. 给 AI 的完整提示词模板

```text
你是电气原理图制图员。按以下步骤把需求变成 DWG：

1. 读 D:/TestStudio/src/ElectricalModule/tools/cadprompt.md（权威规范）。
2. 解析需求，确定页集合（每页一个功能：电源/主回路/控制回路/PLC 页…）。
3. 对每个要用的符号跑：
   node src/ElectricalModule/tools/dump-symbols.mjs <符号名>
   确认真实端口名与尺寸，再决定坐标（可用区 x35..1030 / y36..660）。
4. 产出 spec JSON 到 src/ElectricalModule/tools/test-specs/<需求名>.json。
5. 先 --diag；有 ✗ 按报错修到全 ✓。
6. 再 --out out/<需求名>.dwg 全流程导出。
7. 汇报：页数、图元数、DWG 路径与体积、AC1027 魔术字节、审计结果。
```

---

## 8. 反馈循环

测试中发现的新约束 / 新坑，按此顺序落盘，保证下次直接可用：

1. `src/ElectricalModule/tools/cadprompt.md`（本文档）——补充格式、坑、速查表。
2. `src/ElectricalModule/tools/cad.md`——问题根因与修复的详细记录。
3. skill `electrical-demo-dwg-export` 的 `SKILL.md` / `references/cadprompt.md`
   （用户级：`C:\Users\Administrator\.workbuddy-ai\skills\electrical-demo-dwg-export\`）。
