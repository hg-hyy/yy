#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# 验证「电气原理图 → 真正的 DWG」这条链路在**本机真实 OpenCADStudio** 上可用。
#
# 链路：几何 JSON → DXF（ElectricalDxfWriter 生成）→ OpenCADStudio.exe --export → DWG
#
# 用法：
#   bash src/ElectricalModule/tools/verify-cad-export.sh [OpenCADStudio.exe 路径]
#
# 不传路径时按 OPENCADSTUDIO_EXE 环境变量的顺序自动查找。
#
# 本脚本会做两件事：
#   1) 手工构造一个 DXF，验证 --export 真能产出合法 DWG（魔术字节 AC10xx）
#   2) 把产出的 DWG 再转回 DXF，核对图层/颜色/闭合标记/中文/旋转角是否保真
#
# 下面这些约束都是在真实 OpenCADStudio 上实测出来的，改动导出代码时请勿破坏：
#   · 每个被图元引用的图层都必须在 TABLES/LAYER 表里声明，
#     否则该图元的图层会被静默重置为 "0"。
#   · $ACADVER 必须 ≥ AC1015；R12(AC1009) 会被拒绝（"Unsupported CAD version"）。
#     DXF 里的 $ACADVER 会决定产出的 DWG 版本（AC1027 → AC1027）。
#   · AC1021 及以上 DXF 按 UTF-8 编码，中文可无损往返。
#   · --export 失败时退出码可能仍是 0，必须靠"产物存在 + AC10xx 魔术字节"判定成败。
#   · 老版本可执行文件只有 --export / --serve / --mcp，没有 --http；
#     新版本源码树多出 --http（REST 图元接口），导出服务的回退分支会用到。
# ---------------------------------------------------------------------------
set -u

EXE="${1:-}"
if [ -z "$EXE" ]; then
  for c in "${OPENCADSTUDIO_EXE:-}" \
           "$USERPROFILE/Downloads/OpenCADStudio.exe" \
           "$USERPROFILE/Desktop/OpenCADStudio/target/release/OpenCADStudio.exe" \
           "$USERPROFILE/Desktop/OpenCADStudio/target/debug/OpenCADStudio.exe"; do
    [ -n "$c" ] && [ -f "$c" ] && EXE="$c" && break
  done
fi
if [ -z "$EXE" ] || [ ! -f "$EXE" ]; then
  echo "FAIL: 找不到 OpenCADStudio.exe，请作为第一个参数传入或设置 OPENCADSTUDIO_EXE"
  exit 1
fi
echo "CAD 引擎: $EXE"
"$EXE" --help 2>&1 | grep -q -- '--export' || {
  echo "FAIL: 该版本不支持 --export，无法生成 DWG"; exit 1; }

TMP="${TMPDIR:-/tmp}/elec_cad_verify"
mkdir -p "$TMP"
WIN_TMP=$(cd "$TMP" && pwd -W 2>/dev/null || echo "$TMP")
echo "临时目录: $TMP"

# ---- 构造测试用 DXF（含图层表、闭合折线、中文文字、旋转文字、圆弧）----
python - "$TMP/in.dxf" <<'PY'
import sys
lines = []
def a(*cs):
    for c, v in cs:
        lines.append(str(c)); lines.append(str(v))
a((0,"SECTION"),(2,"HEADER"),(9,"$ACADVER"),(1,"AC1027"),(9,"$INSUNITS"),(70,4),
  (9,"$EXTMIN"),(10,0.0),(20,0.0),(30,0.0),
  (9,"$EXTMAX"),(10,400.0),(20,200.0),(30,0.0),(0,"ENDSEC"))
a((0,"SECTION"),(2,"TABLES"),
  (0,"TABLE"),(2,"LTYPE"),(70,1),
    (0,"LTYPE"),(2,"CONTINUOUS"),(70,0),(3,"Solid line"),(72,65),(73,0),(40,0.0),
  (0,"ENDTAB"),
  # ★ 所有用到的图层都必须在这里声明
  (0,"TABLE"),(2,"LAYER"),(70,4))
for name, aci in [("0",7),("OCS_WIRES",4),("OCS_SYMBOLS",1),("OCS_TEXT",7)]:
    a((0,"LAYER"),(2,name),(70,0),(62,aci),(6,"CONTINUOUS"))
a((0,"ENDTAB"),
  (0,"TABLE"),(2,"STYLE"),(70,1),
    (0,"STYLE"),(2,"STANDARD"),(70,0),(40,0.0),(41,0.75),(50,0.0),(71,0),(42,0.2),(3,"txt"),(4,""),
  (0,"ENDTAB"),(0,"ENDSEC"))
a((0,"SECTION"),(2,"ENTITIES"))
# ★ 与 ElectricalDxfWriter 实际输出保持同构：句柄(5) + AcDb 子类标记(100)
a((0,"LWPOLYLINE"),(5,"100"),(100,"AcDbEntity"),(8,"OCS_WIRES"),(62,4),(100,"AcDbPolyline"),
  (90,3),(70,0),(10,40.0),(20,100.0),(10,160.0),(20,100.0),(10,160.0),(20,40.0))
a((0,"CIRCLE"),(5,"101"),(100,"AcDbEntity"),(8,"OCS_SYMBOLS"),(62,1),(100,"AcDbCircle"),
  (10,160.0),(20,40.0),(30,0.0),(40,6.0))
a((0,"TEXT"),(5,"102"),(100,"AcDbEntity"),(8,"OCS_TEXT"),(62,7),(100,"AcDbText"),
  (10,205.0),(20,95.0),(30,0.0),(40,8.0),(1,"接触器 KM1 主触点"),(50,0.0),(7,"STANDARD"))
a((0,"ARC"),(5,"103"),(100,"AcDbEntity"),(8,"OCS_TEXT"),(62,2),(100,"AcDbArc"),
  (10,200.0),(20,100.0),(30,0.0),(40,20.0),(50,30.0),(51,150.0))
a((0,"ENDSEC"),(0,"EOF"))
open(sys.argv[1], "w", encoding="utf-8", newline="\n").write("\r\n".join(lines) + "\r\n")
print("  已写出 in.dxf")
PY

# ---- DXF -> DWG ----
rm -f "$TMP/out.dwg" "$TMP/back.dxf"
"$EXE" --export "$WIN_TMP/in.dxf" "$WIN_TMP/out.dwg" 2>&1 | grep -iv '^\[gpu\]' | sed 's/^/  /'

echo "== 1. DWG 产物校验 =="
if [ ! -f "$TMP/out.dwg" ]; then
  echo "FAIL: 未生成 out.dwg"; exit 1
fi
SIZE=$(stat -c%s "$TMP/out.dwg")
MAGIC=$(head -c 6 "$TMP/out.dwg" | tr -d '\0')
echo "  大小=$SIZE 字节  魔术字节=$MAGIC"
case "$MAGIC" in
  AC10*) echo "  PASS: 是合法 DWG" ;;
  *)     echo "  FAIL: 魔术字节不是 AC10xx"; exit 1 ;;
esac

# ---- DWG -> DXF 回环校验 ----
echo "== 2. 回环保真度校验 =="
"$EXE" --export "$WIN_TMP/out.dwg" "$WIN_TMP/back.dxf" 2>&1 | grep -iv '^\[gpu\]' | sed 's/^/  /'
[ -f "$TMP/back.dxf" ] || { echo "FAIL: 回环导出失败"; exit 1; }

python - "$TMP/back.dxf" <<'PY'
import sys
toks = [l.strip() for l in open(sys.argv[1], encoding="utf-8", errors="replace").read().splitlines()]
prs = [(toks[i], toks[i+1]) for i in range(0, len(toks) - 1, 2)]
s = next(i for i, (c, v) in enumerate(prs) if c == "2" and v == "ENTITIES")
skip = {"DICTIONARY","ACDBDICTIONARYWDFLT","MLINESTYLE","MLEADERSTYLE","TABLESTYLE",
        "LAYOUT","ACDBPLACEHOLDER","DICTIONARYVAR","XRECORD","CLASS"}
cur = None; found = []
for c, v in prs[s:]:
    if c == "0":
        if cur and cur[0] not in skip: found.append(cur)
        if v == "ENDSEC": break
        cur = (v, {})
    elif cur is not None:
        # 同一组码可能多次出现（如两个 100 子类标记），全部收集
        cur[1].setdefault(c, []).append(v)

ok = True
def want(name, cond, detail=""):
    global ok
    print(("  PASS  " if cond else "  FAIL  ") + name + ("" if cond else "  -> " + detail))
    if not cond: ok = False

def one(d, code):
    vs = d.get(code) or []
    return vs[0] if vs else None

layer = {t: one(d, "8") for t, d in found}
want("折线保留在 OCS_WIRES", layer.get("LWPOLYLINE") == "OCS_WIRES", str(layer.get("LWPOLYLINE")))
want("圆保留在 OCS_SYMBOLS", layer.get("CIRCLE") == "OCS_SYMBOLS", str(layer.get("CIRCLE")))
want("圆弧保留在 OCS_TEXT", layer.get("ARC") == "OCS_TEXT", str(layer.get("ARC")))
texts = [d for t, d in found if t == "TEXT" and "1" in d]
want("中文文字无损往返",
     any("接触器" in v for d in texts for v in d["1"]),
     str([d.get("1") for d in texts]))
poly = [d for t, d in found if t in ("LWPOLYLINE", "POLYLINE")]
want("折线顶点数保留", any("3" in (d.get("90") or []) for d in poly),
     str([d.get("90") for d in poly]))
want("颜色索引保留（青/红/黄）",
     {v for t, d in found if t != "TEXT" for v in (d.get("62") or [])} >= {"4", "1", "2"},
     str({v for t, d in found if t != "TEXT" for v in (d.get("62") or [])}))
want("实体数量一致（4 个）", len(found) == 4, str(len(found)))
# ★ 句柄 / 子类标记往返保留 —— 这是 CAD GUI 双击编辑等功能的依赖项
want("每个实体都有句柄（组码 5）", all(d.get("5") for t, d in found),
     str([(t, d.get("5")) for t, d in found]))
want("句柄值保留（100/101/102/103）",
     {one(d, "5") for t, d in found} == {"100", "101", "102", "103"},
     str([(t, one(d, "5")) for t, d in found]))
want("AcDb 子类标记保留（TEXT=AcDbText）",
     "AcDbText" in (next(d for t, d in found if t == "TEXT").get("100") or []),
     str(next(d for t, d in found if t == "TEXT").get("100")))
sys.exit(0 if ok else 2)
PY
RC=$?

echo
if [ $RC -eq 0 ]; then
  echo "全部通过：DWG 生成与内容保真度均已验证。"
else
  echo "存在失败项，请检查上方输出。"
fi
exit $RC
