# MindFlow 文件格式

MindFlow 文档（`.mindflow.json`）是：

```json
{ "cells": [ ...X6 cells... ], "mfDoc": { ...画布元数据... } }
```

打开方式：TestStudio → MindFlow → 打开 JSON；或调用前端 `MF_RESTORE({cells, mfDoc})`。

## 1. 节点 cell

```json
{
  "id": "a001",
  "shape": "rect",
  "x": 170, "y": 226, "width": 160, "height": 46,
  "zIndex": 10,
  "attrs": {
    "body":  { "fill": "#FFFFFF", "stroke": "#8FA9C8", "strokeWidth": 1 },
    "label": {
      "text": "提交需求",
      "fill": "#1F2937",
      "fontSize": 10.5,
      "fontFamily": "Microsoft YaHei",
      "fontWeight": "normal",
      "refX": "50%", "refY": "50%",
      "textAnchor": "middle",
      "textVerticalAnchor": "middle",
      "lineHeight": 13,
      "textWrap": { "width": -12, "ellipsis": false }
    }
  },
  "data": { "kind": "flow", "text": "提交需求" }
}
```

要点：

- 位置/尺寸用 `x/y/width/height`。前端 `graph.toJSON()` 会吐成 `position/size`，`draw.mjs` 已统一转回，X6 两种都接受。
- `data.kind` 决定归属：`"flow"` 流程图元，`"mind"` 思维导图元。跨模式时前端按它隐藏对方图元。
- `attrs.body.rx/ry` 圆角；`strokeDasharray` 虚线；`strokeWidth` 线宽。
- `attrs.label.textWrap.width` 为负数表示"在框内宽减 N"，需要多行时保留；单行文字建议 `wrap:false` 去掉它。
- `zIndex`：背景带 0~2，连线 5，图元 9~13，标签 30~41，框 40。

## 2. 连线 cell（flow 专用）

```json
{
  "id": "e12",
  "shape": "edge",
  "source": { "x": 330, "y": 249 },
  "target": { "x": 370, "y": 249 },
  "vertices": [ { "x": 350, "y": 249 } ],
  "connector": { "name": "flowStraight" },
  "zIndex": 5,
  "attrs": {
    "line": {
      "stroke": "#4472C4",
      "strokeWidth": 1.1,
      "targetMarker": { "name": "block", "size": 6 },
      "sourceMarker": null
    }
  },
  "data": { "kind": "flow-edge", "text": "" }
}
```

`flowStraight` 把 `source → vertices… → target` 原样连成折线，**不做任何正交修正**，所以每段必须水平或垂直（builder 的 `edge()` 已强制）。

- 删除 `targetMarker` 或设为 `null` 得到无箭头连线（分隔线、泳道线、图例）。
- `strokeDasharray: "5 4"` 虚线。
- 连线的绝对坐标不随节点移动；编辑器拖动节点时会调用 `reflowFlowEdge` 重算，所以要保住端口语义就使用标准矩形。

## 3. 活动组 id 约定

编辑器拖动判定（`3.flowchart.js / flowGroupOf`）：

- 后缀 `_t` / `_num` → 去掉后缀即根节点 id。
- 前缀 `tag_` / `rv_` → 去掉前缀即根节点 id。
- 一组固定是：`root`、`root_num`、`root_t`、`tag_root`、`rv_root`。

因此：

| 图元 | id | 说明 |
|---|---|---|
| 活动盒根 | `a001` | `act()` 默认 |
| 编号条 | `a001_num` | 高 15 |
| 标题 | `a001_t` | 根盒下方 |
| 阶段门胶囊 | `tag_a001` | `gateTag()` |
| 评审胶囊 | `rv_a001` | `reviewTag()` |
| 横向条 | `b021` / `b021_t` / `b021_num` | `bar()` |
| 竖向条 | `v030` / `v030_t` / `v030_num` | `vbar()` |
| 输入输出盒 | `io1` / `io1_num`（表头）/ `io1_t` | `ioBox()` |

> 自建复合图元必须遵守后缀；否则拖动时编号条、胶囊会留在原地。

## 4. 流程图图形

`shape()` 生成 `shape:"rect"`，靠 `markup` 换成多边形/椭圆：

| kind | markup | body 关键属性 |
|---|---|---|
| `terminator` | `rect` | `rx/ry=23`，绿底 |
| `process` | `rect` | `rx/ry=6` |
| `decision` | `polygon` | `points:"0,h/2 w/2,0 w,h/2 w/2,h"` |
| `data` | `polygon` | `points:"0.14w,0 w,0 0.86w,h 0,h"` |
| `circle` | `ellipse` | `refCx/refCy:"50%"`, `refRx/refRy:"50%"` |
| `note` | `rect` | 虚线、米黄底 |

`data.shape` 记录原始 kind，便于再次编辑时识别。`shape()` 不接受 `id` 之外的定位语义变化；端口仍按外接矩形算。

## 5. 思维导图 cell

```json
{
  "id": "mind-root-1",
  "shape": "rect",
  "x": 0, "y": 0, "width": 120, "height": 36,
  "zIndex": 100,
  "attrs": { "body": { "fill": "none", "stroke": "none" }, "label": { "text": "需求与规划" } },
  "data": {
    "kind": "mind",
    "text": "需求与规划",
    "parentId": "mind-root",
    "side": "R",
    "branch": 0,
    "folded": false
  }
}
```

- 根节点 `parentId: null`，`side:"R"`。
- 一级分支 `side` 取 `"R"`/`"L"`，前端布局会左右交替；更深层继承父级 side。
- `branch` 是配色索引（0 起），同一分支内保持一致。
- 坐标由 `MF_LAYOUT_MIND` 覆盖，写 0 即可。
- 思维导图的连线由前端按父子关系动态生成，**不写进 cells**；保存时会序列化出 `mind-edge`，重开后重建。

## 6. mfDoc 字段

| 字段 | 取值 | 作用 |
|---|---|---|
| `id` | 随机串 | 文档 id |
| `title` | string | 标题（导出名） |
| `mode` | `"flow"` / `"mind"` | 打开时的模式 |
| `mindLayout` | `"mindmap"`/`"logic"`/`"org"` | 思维导图布局 |
| `mindEdgeType` | `"curve"`/`"straight"` | 思维导图连线样式 |
| `theme` | `"ocean"` 等 | 主题 |
| `panelCollapsed` / `ribbonCollapsed` | bool | 侧栏/功能区折叠 |
| `gridVisible` / `gridType` | bool / `"dot"` | 网格 |
| `mouseMode` | `"select"` | 鼠标模式 |
| `outlineVisible` | bool | 大纲 |
| `flowManualLayout` | `true` | **关键**：打开时不自动重排流程图 |
| `flowEdgeStyle` | `"straight"` | 连线风格 |
| `flowSnap` | bool | 吸附 |
| `settings` | object | 其余设置 |
| `baseStyle` | `{bg, summaryColor, summaryWidth, linkColor, linkWidth}` | 画布背景与默认线色 |
| `arch` | `null` | 架构覆盖层；本技能不使用 |

> flow 图必须 `flowManualLayout:true`，否则打开时会被自动布局打散坐标。
