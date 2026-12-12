#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
1) 生成一张"类真实电气原理图"的几何 JSON（结构与前端 exportCadEntities 输出完全一致）
2) 把回读的 DXF 渲染成 SVG，用来肉眼确认 DWG 里到底有什么
用法:
  python cad_preview.py gen  <out.json>
  python cad_preview.py draw <in.dxf> <out.svg>
"""
import json
import sys

# ACI -> 颜色。dark = 深色画布（贴近 CAD 模型空间）；light = 浅色画布（贴近打印/IDE 浅色主题）
THEMES = {
    "dark": {"bg": "#0B1020", "fg": "#64748B",
             "aci": {1: "#FF3B30", 2: "#FFD60A", 3: "#34C759", 4: "#32D4E6",
                     5: "#4C8DFF", 6: "#FF4CD2", 7: "#E8EDF5", 8: "#8C93A3"}},
    "light": {"bg": "#FFFFFF", "fg": "#94A3B8",
              "aci": {1: "#C81E1E", 2: "#B7791F", 3: "#1F7A3D", 4: "#0E7490",
                      5: "#1D4ED8", 6: "#A21CAF", 7: "#1F2937", 8: "#6B7280"}},
}


def poly(pts, layer, color, closed=False):
    return {"type": "LwPolyline", "layer": layer, "color": color,
            "closed": closed, "vertices": pts}


def line(x1, y1, x2, y2, layer, color):
    return {"type": "LwPolyline", "layer": layer, "color": color,
            "closed": False, "vertices": [[x1, y1], [x2, y2]]}


def circ(cx, cy, r, layer, color):
    return {"type": "Circle", "layer": layer, "color": color,
            "center": [cx, cy], "radius": r}


def text(value, x, y, h, layer, color, rot=0.0):
    return {"type": "Text", "layer": layer, "color": color, "value": value,
            "position": [x, y], "height": h, "rotation_deg": rot}


def gen(path):
    e = []
    # ---- A3 图框 + 标题栏 ----
    e.append(poly([[20, 20], [820, 20], [820, 560], [20, 560]], "OCS_FRAME", 7, True))
    e.append(poly([[740, 20], [820, 20], [820, 100], [740, 100]], "OCS_FRAME", 7, True))
    e.append(line(740, 20, 740, 100, "OCS_FRAME", 7))
    e.append(line(20, 500, 820, 500, "OCS_FRAME", 7))
    e.append(text("电气原理图  EPLAN-01", 40, 512, 16, "OCS_TEXT", 7))
    e.append(text("比例 1:1   图号 EL-2026-001", 560, 512, 10, "OCS_TEXT", 7))
    e.append(text("设计 / 2026-01-15", 748, 82, 8, "OCS_TEXT", 7))

    # ---- 2D 安装板底板 + DIN 导轨 + 线槽 ----
    e.append(poly([[60, 120], [700, 120], [700, 420], [60, 420]], "OCS_BACKPLATE", 8, True))
    for y in (160, 260, 360):
        e.append(line(80, y, 680, y, "OCS_BACKPLATE", 8))
    e.append(line(80, 210, 680, 210, "OCS_BACKPLATE", 8))
    e.append(line(80, 310, 680, 310, "OCS_BACKPLATE", 8))
    e.append(text("2D 安装板底板 / 600x400", 66, 424, 9, "OCS_BACKPLATE", 8))

    # ---- 主回路：L1/L2/L3 + PE ----
    ys = {"L1": 470, "L2": 452, "L3": 434}
    for name, y in ys.items():
        e.append(line(80, y, 700, y, "OCS_WIRES", 1))
        e.append(text(name, 66, y - 4, 9, "OCS_TEXT", 2))
    e.append(line(80, 416, 700, 416, "OCS_WIRES", 3))
    e.append(text("PE", 66, 412, 9, "OCS_TEXT", 3))

    # ---- 断路器 QF1（三极）----
    e.append(poly([[150, 470], [150, 434], [170, 434], [170, 470]], "OCS_SYMBOLS", 1, True))
    for y in ys.values():
        e.append(line(150, y, 170, y, "OCS_SYMBOLS", 1))
    e.append(text("QF1", 132, 480, 10, "OCS_TEXT", 7))
    e.append(text("iC65N-C16/3P", 108, 418, 7, "OCS_TEXT", 8))

    # ---- 接触器 KM1 主触点 ----
    e.append(poly([[300, 470], [300, 434], [320, 434], [320, 470]], "OCS_SYMBOLS", 1, True))
    for y in ys.values():
        e.append(line(300, y, 312, y - 6, "OCS_SYMBOLS", 1))
        e.append(line(312, y - 6, 320, y, "OCS_SYMBOLS", 1))
    e.append(text("KM1", 282, 480, 10, "OCS_TEXT", 7))
    e.append(text("LC1D18", 300, 418, 7, "OCS_TEXT", 8))

    # ---- 热继电器 FR1 ----
    e.append(poly([[440, 470], [440, 434], [470, 434], [470, 470]], "OCS_SYMBOLS", 1, True))
    for y in ys.values():
        e.append(line(440, y, 470, y, "OCS_SYMBOLS", 1))
    e.append(text("FR1", 424, 480, 10, "OCS_TEXT", 7))
    e.append(text("LRD21 16-24A", 410, 418, 7, "OCS_TEXT", 8))

    # ---- 电机 M1 + 端子 ----
    e.append(circ(600, 452, 26, "OCS_SYMBOLS", 1))
    e.append(text("M", 594, 448, 20, "OCS_TEXT", 7))
    e.append(text("M1  5.5kW", 566, 410, 9, "OCS_TEXT", 7))
    for i, y in enumerate(ys.values()):
        e.append(circ(530, y, 3, "OCS_SYMBOLS", 1))
        e.append(text("X1:%d" % (i + 1), 520, y + 6, 6, "OCS_TEXT", 8))

    # ---- 控制回路 ----
    e.append(line(80, 330, 700, 330, "OCS_WIRES", 1))
    e.append(line(80, 300, 700, 300, "OCS_WIRES", 5))
    e.append(poly([[200, 330], [200, 300], [230, 300], [230, 330]], "OCS_SYMBOLS", 5, True))
    e.append(text("SB1  启动", 186, 290, 8, "OCS_TEXT", 7))
    e.append(poly([[320, 330], [320, 300], [350, 300], [350, 330]], "OCS_SYMBOLS", 5, True))
    e.append(text("SB2  停止", 306, 290, 8, "OCS_TEXT", 7))
    e.append(circ(420, 315, 4, "OCS_WIRES", 4))
    e.append(line(420, 300, 420, 315, "OCS_WIRES", 4))

    # ---- 竖排中文标注（验证旋转文字）----
    e.append(text("动力回路", 46, 300, 11, "OCS_TEXT", 2, 90.0))
    e.append(text("控制回路", 46, 190, 11, "OCS_TEXT", 5, 90.0))

    # ---- 线号 ----
    for x, n in [(250, 1), (400, 2), (500, 3), (660, 4)]:
        e.append(text(str(n), x, 476, 7, "OCS_WIRES", 4))

    doc = {"entities": e, "bounds": None}
    with open(path, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False)
    print("已生成 %d 个图元 -> %s" % (len(e), path))


def read_dxf(path):
    lines = [l.rstrip("\r\n") for l in open(path, encoding="utf-8", errors="replace")]
    toks = [l.strip() for l in lines]
    prs = [(toks[i], toks[i + 1]) for i in range(0, len(toks) - 1, 2)]
    start = next(i for i, (c, v) in enumerate(prs) if c == "2" and v == "ENTITIES")
    skip = {"DICTIONARY", "ACDBDICTIONARYWDFLT", "MLINESTYLE", "MLEADERSTYLE",
            "TABLESTYLE", "LAYOUT", "ACDBPLACEHOLDER", "DICTIONARYVAR", "XRECORD", "CLASS"}
    ents, cur = [], None
    for c, v in prs[start:]:
        if c == "0":
            if cur and cur[0] not in skip:
                ents.append(cur)
            if v == "ENDSEC":
                break
            cur = (v, {})
        elif cur is not None:
            if c in ("10", "20", "40", "1", "50", "51", "70", "62", "8", "90", "42"):
                k = c
                if k in ("10", "20") :
                    # 顶点序列可能成对出现，用列表收集
                    cur[1].setdefault("_pts", []).append(float(v))
                else:
                    cur[1].setdefault(k, v)
    return ents


def draw(dxf_path, svg_path, theme="dark", target_w=1400.0):
    TH = THEMES.get(theme, THEMES["dark"])
    ACI = TH["aci"]
    ents = read_dxf(dxf_path)
    segs, circles, arcs, texts = [], [], [], []
    minx = miny = 1e18
    maxx = maxy = -1e18

    def upd(x, y):
        nonlocal minx, miny, maxx, maxy
        minx = min(minx, x); maxx = max(maxx, x)
        miny = min(miny, y); maxy = max(maxy, y)

    for t, d in ents:
        col = ACI.get(int(d.get("62", "7") or 7), "#E8EDF5")
        pts = d.get("_pts") or []
        pairs = [(pts[i], pts[i + 1]) for i in range(0, len(pts) - 1, 2)]
        if t in ("LWPOLYLINE", "POLYLINE") and len(pairs) >= 2:
            closed = str(d.get("70", "0")) in ("1", "129", "5", "9")
            segs.append((pairs, closed, col))
            for p in pairs:
                upd(*p)
        elif t == "CIRCLE":
            cx, cy = pairs[0] if pairs else (0, 0)
            r = float(d.get("40", "0"))
            circles.append((cx, cy, r, col))
            upd(cx - r, cy - r); upd(cx + r, cy + r)
        elif t == "ARC":
            cx, cy = pairs[0] if pairs else (0, 0)
            r = float(d.get("40", "0"))
            a0 = float(d.get("50", "0")); a1 = float(d.get("51", "180"))
            arcs.append((cx, cy, r, a0, a1, col))
            upd(cx - r, cy - r); upd(cx + r, cy + r)
        elif t == "TEXT":
            x, y = pairs[0] if pairs else (0, 0)
            texts.append((d.get("1", ""), x, y, float(d.get("40", "10")),
                          float(d.get("50", "0")), col))
            upd(x, y)

    PAD = max(20.0, (maxx - minx) * 0.04)
    W = (maxx - minx) + PAD * 2
    H = (maxy - miny) + PAD * 2
    S = min(target_w / W, (target_w * 0.72) / H)
    OW, OH = W * S, H * S

    def X(x): return (x - minx + PAD) * S
    def Y(y): return OH - (y - miny + PAD) * S

    out = []
    out.append('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 %.1f %.1f" width="%.1f" height="%.1f">'
               % (OW, OH, OW, OH))
    out.append('<rect width="100%%" height="100%%" fill="%s"/>' % TH["bg"])
    out.append('<g stroke-linecap="round" stroke-linejoin="round" fill="none">')
    for pairs, closed, col in segs:
        dstr = "M %.2f %.2f " % (X(pairs[0][0]), Y(pairs[0][1]))
        dstr += " ".join("L %.2f %.2f" % (X(x), Y(y)) for x, y in pairs[1:])
        if closed:
            dstr += " Z"
        out.append('<path d="%s" stroke="%s" stroke-width="1.1"/>' % (dstr, col))
    for cx, cy, r, col in circles:
        out.append('<circle cx="%.2f" cy="%.2f" r="%.2f" stroke="%s" stroke-width="1.1"/>'
                   % (X(cx), Y(cy), r * S, col))
    for cx, cy, r, a0, a1, col in arcs:
        import math
        steps = 24
        ptsarc = []
        for i in range(steps + 1):
            a = math.radians(a0 + (a1 - a0) * i / steps)
            ptsarc.append((X(cx + r * math.cos(a)), Y(cy + r * math.sin(a))))
        dstr = "M %.2f %.2f " % ptsarc[0] + " ".join("L %.2f %.2f" % p for p in ptsarc[1:])
        out.append('<path d="%s" stroke="%s" stroke-width="1.1"/>' % (dstr, col))
    out.append('</g>')
    out.append('<g font-family="Microsoft YaHei, Segoe UI, sans-serif">')
    for val, x, y, h, rot, col in texts:
        fs = h * S
        tr = ''
        if abs(rot) > 0.01:
            tr = ' transform="rotate(%.2f %.2f %.2f)"' % (-rot, X(x), Y(y))
        out.append('<text x="%.2f" y="%.2f" font-size="%.2f" fill="%s"%s>%s</text>'
                   % (X(x), Y(y), fs, col, tr,
                      val.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")))
    out.append('</g>')
    out.append('<text x="14" y="%.1f" font-size="%.1f" fill="%s" '
               'font-family="Segoe UI, sans-serif">OpenCADStudio 生成的 DWG 回读渲染 — %d 个图元 / %d 个文字</text>'
               % (OH - 10, 13 * (target_w / 1400.0) + 4, TH["fg"], len(ents),
                  sum(1 for t, _ in ents if t == "TEXT")))
    out.append('</svg>')

    with open(svg_path, "w", encoding="utf-8") as f:
        f.write("\n".join(out))
    print("已渲染 %d 个实体 -> %s  (%.0fx%.0f)" % (len(ents), svg_path, OW, OH))


if __name__ == "__main__":
    if sys.argv[1] == "gen":
        gen(sys.argv[2])
    elif sys.argv[1] == "draw":
        th = sys.argv[4] if len(sys.argv) > 4 else "dark"
        tw = float(sys.argv[5]) if len(sys.argv) > 5 else 1400.0
        draw(sys.argv[2], sys.argv[3], th, tw)
    else:
        raise SystemExit(__doc__)
