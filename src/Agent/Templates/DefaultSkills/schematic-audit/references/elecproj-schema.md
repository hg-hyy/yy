# .elecproj 提取 schema（audit-local.mjs 用）

## 文件结构

```
.elecproj (JSON, 可能有 BOM)
├─ Id / ProjectName / ProjectFilePath
├─ Pages[]                       ← 每页一份
│  ├─ Id / Title / PageName / PageIndex
│  ├─ SheetKind: "schematic" | "system" | "graphic"   ← 决定用哪套铁律口径
│  ├─ HigherLevel / Location / DocType                ← 结构标识符 =高层代号+位置代号&文档类型
│  └─ JsonContent: string                              ← X6 graph JSON（图元真正在这里）
│       └─ { cells: [ ... ] }
└─ StructureManager / ProjectProperties / IsBuiltIn ...
```

## cell 分类（cells 内）

| 类型 | 判定 | 关键字段 |
| :--- | :--- | :--- |
| 边（导线/电缆） | 有 `source` 或 `target` | 见下 |
| 节点（器件/图框/文本） | 无 source/target 且 `shape !== "edge"` | 见下 |

## 边（导线）

```jsonc
{
  "shape": "edge",
  "id": "w1",
  "source": { "cell": "m_ip_a1", "port": "out", "connectionPoint": { "name": "anchor" } },
  "target": { "cell": "m_km1",  "port": "L1",  "connectionPoint": { "name": "anchor" } },
  // source/target 也可能是裸字符串（只有 cell id，无 port）——老数据兼容
  "vertices": [ { "x": 355, "y": 136.25 } ],   // 途经点；共线途经点 ≠ 折弯（判据看方向变化）
  "data": {
    "wireNumber": "L1",        // 线号（schematic 页必需）
    "potential": "L1",         // 电位标识（若有）
    "cableSpec": "5*10mm²",    // 系统页电缆规格（铁律⑤）
    "cableUsage": "主电源进线",  // 系统页电缆用途（铁律⑤）
    "isIndustrialCable": true,
    "manualRouting": true
  }
}
```

## 节点（器件）

```jsonc
{
  "shape": "...",              // 非 "edge"
  "id": "m_km1",
  "position": { "x": 335, "y": 225 },
  "size": { "width": 120, "height": 60 },
  "data": {
    "symbolType": "KM_Contactor_Main",   // 符号类型；"A3_Landscape"+isFrame=true = 图框（非器件）
    "isFrame": true,                     // 图框标记
    "label": "KM1",                      // 位号
    "attributes": { "型号": "LC1D25", "额定电流": "25A" },  // 属性（AI 选型判断用）
    "portBase": { "L1": {"x":20,"y":0}, "T1": {"x":20,"y":60} } // 端口基准坐标（节点坐标系）
  },
  "ports": {
    "groups": { "top": { "position": "absolute", ... } },  // absolute = args 相对节点原点
    "items": [
      { "id": "L1", "group": "top_port", "args": { "x": 20, "y": 0 }, "attrs": {...}, "label": {...} }
    ]
  }
}
```

## 端口世界坐标（铁律判定的唯一真源）

```
world = node.position + ports.items[].args        （group=absolute）
```

- `ports.items[].args` 是节点坐标系内的偏移；`position` 是页内坐标；
- items 缺失时回退 `data.portBase[portId]`（同口径）；
- 两者都拿不到 → 跳过对齐判定（不要猜）。

## 页面口径

| SheetKind | 对齐铁律 | 弯折/斜线 | 电缆标识 | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| `schematic` | 适用（铁律①） | 适用（铁律②④） | 不适用 | 电气原理图 |
| `system` | **豁免**（天然不对齐，允许正交弯折） | 禁斜线 | **必须**（铁律⑤） | 系统电缆连接图 |
| `graphic` | 不适用 | 不适用 | 不适用 | 安装板/前面板布置（通常无导线） |

## 器件白名单外节点

`data.isFrame`（A3 图框）、TextNote、Panel_*、Corner、TNode、InterruptionPoint、Ground_Busbar 等结构件：算"节点"参与结构检查，但列器件清单时图框要排除（母排/中断点保留——审图要看它们的悬空端子）。

## 与产品 semantic 导出的差异

产品画布侧 `window.exportSemanticDiagram()` 导出的是运行时语义层（含运行态派生字段）；
.elecproj 文件侧只有持久化字段。脚本只用持久化字段（上表所列）——这也是本 skill
"离线可审"的边界：需要运行时才有的信息（如临时高亮态）不在事实里，AI 判断时不得假设。
