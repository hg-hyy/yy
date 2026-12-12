# QUICKSTART

先定位技能根目录（含本文件与 `scripts/`）：

```bash
# Qoder 用户级
SKILL_DIR="$HOME/.qoder/skills/mindflow-diagram"
# TestStudio 内置（示例，按实际工作区替换 <ws>）
# SKILL_DIR="$PWD/Workspaces/<ws>/Templates/SkillTemplates/mindflow-diagram"
```

在 TestStudio 仓库根目录执行（PowerShell / Git Bash 均可）。

```bash
# 1) 先跑模板，确认环境可用（会产出 PNG + JSON）
node "$SKILL_DIR/scripts/draw.mjs" \
  "$SKILL_DIR/templates/swimlane.mjs" --name "环境自检"

# 2) 照模板写自己的 spec，先只做静态体检
node "$SKILL_DIR/scripts/draw.mjs" tmp-mindflow-demo.mjs --dry

# 3) 渲染 + 校验；四项全 0 才算过
node "$SKILL_DIR/scripts/draw.mjs" tmp-mindflow-demo.mjs --name "示例图"

# 4) 要交付 Visio / 通用矢量时（可选，也可在第 3 步直接加 --vsdx --svg）
node "$SKILL_DIR/scripts/vsdx.mjs" docs/mindflow-diagrams/示例图.mindflow.json --out docs/mindflow-diagrams
#    （图已经在产品里打开时，直接 ribbon「文件 · 导出」组里的 Visio 按钮，与这条命令同源）
node "$SKILL_DIR/scripts/svg.mjs" docs/mindflow-diagrams/示例图.mindflow.json

# 5) 想在浏览器里看图、甚至直接改图（无需产品）：双击这个入口，再导入/拖放 JSON
#    功能区与产品同源，拖拽 / 连线 / 改字 / Ctrl+S 下载全都可用
#    $SKILL_DIR/runtime/MindFlow/viewer.html

# 6) 产品在跑，想接着手工改图：一条命令把产物推回 TestStudio 画布
#    推第二张不会顶掉第一张 —— ribbon 下方的文档页签会各自占一格，
#    双击空白页签新建、右键批量关闭（关闭左侧 / 右侧 / 所有）
#    curl -s -X POST http://127.0.0.1:5568/mindflow/import \
#      -H "Content-Type: application/json" -d "{\"path\":\"C:/绝对路径/示例图.mindflow.json\"}"
```

最小 spec：

```js
export default function ({ Diagram, C }) {
  const d = new Diagram({ title: "示例", width: 1240, height: 700 });
  d.frame(6, 6, 1228, 684);
  d.title("示例");
  const a = d.shape("terminator", "开始", 540, 96, { w: 160, h: 46 });
  const b = d.shape("process", "处理", 535, 220, { w: 170, h: 56 });
  d.link(a, b);
  return d;
}
```

预期输出：`斜线段 0 · 文字出框 0/N · 越界 0 · JS 错误 0`，文件在 `docs/mindflow-diagrams/`。

重开校验：`node "$SKILL_DIR/scripts/verify.mjs" docs/mindflow-diagrams/示例.mindflow.json`
