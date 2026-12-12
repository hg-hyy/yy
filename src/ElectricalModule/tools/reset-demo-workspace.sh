#!/usr/bin/env bash
# 重置「内置演示项目」的运行时快照，让应用下次启动时从 DLL 内嵌模板重新播种。
#
# ── 背景（为什么重跑 build 之后应用还是旧图）────────────────────────────
#   DemoProjectService.EnsureSeeded 的三级优先级：
#     1) 工作区里已有 IsBuiltIn 项目          → 什么都不做（保留用户的全部修改）
#     2) ElectricalProjects/_closed/ 等处的「关闭快照」→ 从快照恢复
#     3) 嵌入资源模板                         → 播种一份全新的演示工程
#
#   于是「重跑 build-demo-project.mjs + dotnet build」之后，应用**仍然**会打开旧的
#   工作区快照 —— 因为第 1)/2) 条把新模板挡住了。必须先把持久化文件挪走，第 3) 条才生效。
#
#   ★ 2026-10-18 新布局（每项目独立文件夹）：持久化 = ElectricalProjects/<项目名>/，
#     模板缓存 = ElectricalProjects/_templates/。本脚本把这两类都挪走。
#
# ── 用法 ──────────────────────────────────────────────────────────────
#   bash tools/reset-demo-workspace.sh
#   （会先把旧文件备份到 ElectricalProjects/_backup_<时间戳>/，可随时找回）
#
#   ★ 应用必须在关闭状态执行；执行后重启应用即可看到最新演示工程。
set -eu

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$DIR/../../.." && pwd)"

PROJ_DIR="$(find "$ROOT/src/TestStudio/bin" -maxdepth 3 -type d -name ElectricalProjects 2>/dev/null | head -1)"
if [ -z "$PROJ_DIR" ] || [ ! -d "$PROJ_DIR" ]; then
  echo "✘ 未找到运行目录 src/TestStudio/bin/**/ElectricalProjects"
  echo "  （先跑一次应用或 dotnet build，让 exe 与 ElectricalProjects 生成）"
  exit 1
fi

echo "运行目录：$PROJ_DIR"

STAMP="$(date +%Y%m%d-%H%M%S)"
BACKUP="$PROJ_DIR/_backup_$STAMP"
mkdir -p "$BACKUP"

moved=0
# 旧布局遗留：散在根下的 workspace.json / *.elecproj
for f in "$PROJ_DIR/workspace.json" "$PROJ_DIR"/*.elecproj; do
  [ -e "$f" ] || continue
  mv "$f" "$BACKUP/" && { echo "  → $(basename "$f")"; moved=$((moved + 1)); }
done
# 新布局：每项目独立文件夹 + 模板缓存目录
for d in "$PROJ_DIR"/*/; do
  [ -d "$d" ] || continue
  name="$(basename "$d")"
  case "$name" in
    _backup_*) continue ;;   # 别动刚建的备份目录
  esac
  mv "$d" "$BACKUP/" && { echo "  → $name/"; moved=$((moved + 1)); }
done

echo ""
if [ "$moved" -eq 0 ]; then
  echo "✔ 没有需要重置的持久化文件 —— 应用下次启动会直接播种内嵌模板。"
else
  echo "✔ 已移走 $moved 个持久化文件 → $BACKUP"
fi

# 顺带报一下当前内嵌模板（源产物）的页数，便于对照
SRC="$ROOT/src/ElectricalModule/Resources/DemoProject.elecproj"
if [ -f "$SRC" ]; then
  PAGES="$(grep -o '"Title"' "$SRC" 2>/dev/null | wc -l | tr -d ' ')"
  echo "  当前演示工程产物：$SRC"
  echo "  （Title 出现 $PAGES 次；25 页蓝图应约 25 次，若明显偏少说明产物未重跑）"
fi

echo ""
echo "现在重启应用即可看到最新演示工程。"
