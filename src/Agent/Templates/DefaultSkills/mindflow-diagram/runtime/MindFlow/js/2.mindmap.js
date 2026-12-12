// MindFlow - 思维导图引擎
// 布局（逻辑结构 / 左右导图 / 组织结构）+ XMind 式交互（Tab/Enter/Delete/F2/Space、拖拽挂接、折叠）
(function () {
    "use strict";

    const GAP_X = 64, GAP_Y = 12;        // 兄弟间距
    const SUB_GAP_X = 90;                 // 层级间距（组织结构用垂直间距）

    function doc() { return window.MF_DOC; }
    function themeColors() { return window.MF_THEMES[doc().theme] || window.MF_THEMES.ocean; }
    function graph() { return window.graph; }

    // ══════════════ 树查询 ══════════════
    function allMindNodes() {
        return graph().getNodes().filter(n => {
            const d = n.getData();
            return d && d.kind === "mind";
        });
    }
    function nodeById(id) {
        return graph().getCellById(id);
    }
    function childrenOf(id) {
        return allMindNodes().filter(n => (n.getData() || {}).parentId === id);
    }
    function isDescendant(node, maybeAncestorId) {
        let p = (node.getData() || {}).parentId;
        while (p) {
            if (p === maybeAncestorId) return true;
            const pn = nodeById(p);
            p = pn ? (pn.getData() || {}).parentId : null;
        }
        return false;
    }
    function rootNode() {
        return allMindNodes().find(n => !(n.getData() || {}).parentId) || null;
    }
    function subtreeIds(id, acc) {
        if (!acc) acc = [];
        acc.push(id);   // ★ 每层递归都必须把自己加入结果（否则后代全部丢失）
        childrenOf(id).forEach(c => subtreeIds(c.id, acc));
        return acc;
    }
    // 以文字定位于主题的公开通道（Markdown 互转的路径解析用；也方便探针做断言）
    window.MF_CHILDREN_OF = childrenOf;
    window.MF_NODE_BY_ID = nodeById;
    window.MF_ROOT_NODE = rootNode;
    window.MF_ALL_MIND_NODES = allMindNodes;

    // 尺寸规格（按深度）
    function spec(depth) {
        if (depth === 0) return { h: 48, font: '16px "Microsoft YaHei"', fontSize: 16, weight: "bold", padX: 26 };
        if (depth === 1) return { h: 38, font: '14px "Microsoft YaHei"', fontSize: 14, weight: 600, padX: 18 };
        return { h: 30, font: '13px "Microsoft YaHei"', fontSize: 13, weight: 400, padX: 12 };
    }
    function depthOf(node) {
        let d = 0, cur = node;
        while (cur) {
            const pid = (cur.getData() || {}).parentId;
            if (!pid) break;
            cur = nodeById(pid); d++;
        }
        return d;
    }

    // ══════════════ 节点呈现（data 内容/样式 → markup + attrs + 尺寸） ══════════════
    // 支持：备注(📝)、代码(</>)、图标(emoji)、标签、图片；节点样式覆盖
    //（文字 B/I/U/字号/颜色、背景、边框颜色/宽度/圆角/虚线、形状、连线颜色）
    window.MF_PALETTE = ["#EF4444", "#F97316", "#EAB308", "#22C55E", "#14B8A6", "#0EA5E9",
        "#3B82F6", "#6366F1", "#8B5CF6", "#A855F7", "#EC4899", "#F43F5E",
        "#0F172A", "#64748B", "#E2E8F0", "#FFFFFF"];
    window.MF_ICON_LIST = ["💡", "⚠️", "✅", "❌", "🔥", "⭐", "❓", "📌", "🚀", "🎯", "📅", "🔍"];

    function resolvedStyle(d, depth) {
        const colors = themeColors();
        const isRoot = depth === 0, isBranch = depth === 1;
        const branch = d.branch != null ? d.branch : 0;
        const sp = spec(depth);
        const s = d.style || {};
        const bc = colors.branches[branch % colors.branches.length];
        return {
            fill: s.fill != null ? s.fill : (isRoot ? colors.root : isBranch ? bc : "#16213A"),
            color: s.color != null ? s.color : (isRoot ? colors.rootText : isBranch ? "#FFFFFF" : "#E2E8F0"),
            fontSize: s.fontSize != null ? s.fontSize : sp.fontSize,
            bold: s.bold != null ? !!s.bold : (isRoot || isBranch),
            italic: !!s.italic,
            underline: !!s.underline,
            stroke: s.borderColor != null ? s.borderColor : (isRoot ? colors.root : isBranch ? "transparent" : bc),
            strokeWidth: s.borderWidth != null ? s.borderWidth : (isRoot ? 0 : 1.4),
            borderDash: !!s.borderDash,
            radius: s.radius != null ? s.radius : (isRoot ? 12 : isBranch ? 8 : 5),
            shape: s.shape || "rounded",
            lineColor: s.lineColor || null
        };
    }

    window.MF_DEPTH_OF = depthOf;
    window.MF_RESOLVED_STYLE = resolvedStyle;
    window.MF_SPEC = spec;

    // ══════════════ 富文本 run 列表 ══════════════
    // data.rich = [{ t, b, i, u, s, c, bg, sz, sup, sub }]，run.t 中的 \n 表示换行。
    // 返回"行 → run"二维数组；无富文本数据时返回 null（退回单 text 渲染，兼容旧存档）。
    // 不用 X6 的 annotations/tspan：本 min 包里 tspan 无法自绘背景块，而"背景高亮"必须垫 rect，
    // 自绘 run 元素才能完全掌控布局（也避免 refX/refY 与 tspan dy 的叠加坑）。
    function richLinesOf(d) {
        const raw = Array.isArray(d.rich) ? d.rich : null;
        if (!raw || !raw.length) return null;
        const lines = [[]];
        raw.forEach(r => {
            if (!r || typeof r.t !== "string") return;
            const parts = r.t.split("\n");
            parts.forEach((p, i) => {
                if (i > 0) lines.push([]);
                if (p) lines[lines.length - 1].push(Object.assign({}, r, { t: p }));
            });
        });
        while (lines.length > 1 && !lines[lines.length - 1].length) lines.pop();
        if (!lines.some(l => l.length)) return null;
        return lines;
    }
    window.MF_RICH_LINES = richLinesOf;

    // 纯文本折行：按"中文逐字 / 连续西文单词整块"切 token 累加，超过可用宽度即换行。
    //（节点文本自动换行宽度设置项用；折行结果走与富文本相同的逐行渲染）
    function wrapPlainText(text, fontCss, maxW) {
        const out = [];
        String(text == null ? "" : text).split("\n").forEach(para => {
            if (!para) { out.push(""); return; }
            const tokens = para.match(/[A-Za-z0-9_'".:@#%+\/\\-]+|\s+|[\s\S]/g) || [para];
            let line = "";
            tokens.forEach(tk => {
                const cand = line + tk;
                if (line && window.MF_MEASURE_TEXT(cand, fontCss).width > maxW) {
                    out.push(line.replace(/\s+$/, ""));
                    line = /^\s+$/.test(tk) ? "" : tk;
                } else {
                    line = cand;
                }
            });
            out.push(line);
        });
        while (out.length > 1 && !out[out.length - 1]) out.pop();
        return out;
    }

    function buildNodePresentation(d, depth) {
        const sp = spec(depth);
        const st = resolvedStyle(d, depth);
        const padX = sp.padX;
        const fontCss = (st.italic ? "italic " : "") + (st.bold ? "700" : "400") + " " + st.fontSize + 'px "Microsoft YaHei"';
        const text = d.text || "";
        const m = window.MF_MEASURE_TEXT(text, fontCss);
        const icons = Array.isArray(d.icons) ? d.icons : [];
        // 前导图标（emoji）带宽：按真实字体度量取，"20/个" 只作下限（emoji + 空格实际约 22）
        const iconsW = icons.length
            ? Math.max(icons.length * 20,
                Math.ceil(window.MF_MEASURE_TEXT(icons.join("  "), '15px "Microsoft YaHei"').width))
            : 0;
        const ICON_GAP = iconsW ? 4 : 0;              // 前导图标与正文之间的间距
        // ★ 附件图标（备注 📄 / 代码 </>）带宽：note 在左、code 在右，两者之间留 ATT_IC_GAP。
        //   正文可用区右界 = attX0 - ATT_GAP —— 这是"备注压字"的根治点（见下方 boxL / boxR）。
        const NOTE_IC_W = 20, CODE_IC_W = 24, ATT_IC_GAP = 4, ATT_GAP = 8;
        const hasNote = !!d.note, hasCode = !!d.code;
        const attW = (hasNote ? NOTE_IC_W : 0) + (hasCode ? CODE_IC_W : 0)
            + (hasNote && hasCode ? ATT_IC_GAP : 0);
        const contentGap = window.MF_S ? (+window.MF_S("contentGap") || 0) : 2;
        const tagGap = Math.max(3, contentGap + 4);     // 标签之间的间距
        // 富文本：拆行 + 逐 run 量宽（每个 run 的字体可能不同）
        const richLines = richLinesOf(d);
        let richLayout = null, richLineH = 0, richTextW = m.width;
        if (richLines) {
            let maxSz = st.fontSize;
            richLines.forEach(line => line.forEach(r => { const z = r.sz || st.fontSize; if (z > maxSz) maxSz = z; }));
            richLineH = Math.max(sp.h, maxSz + 14);
            richLayout = richLines.map(line => {
                let w = 0;
                const runs = line.map(r => {
                    const sz = r.sz || st.fontSize;
                    const css = (r.i ? "italic " : "") + (r.b ? "700" : "400") + " " + sz + 'px "Microsoft YaHei"';
                    const rw = window.MF_MEASURE_TEXT(r.t, css).width;
                    const item = { r: r, w: rw, x: w };
                    w += rw;
                    return item;
                });
                return { runs: runs, w: w };
            });
            richTextW = richLayout.reduce((a, l) => Math.max(a, l.w), 0);
        }
        // 正文带 = [boxL, boxR]：左界让开前导图标，右界让开附件图标带（单行 / 多行共用同一套）
        const iconBandW = iconsW ? iconsW + ICON_GAP : 0;
        const attBandW = attW ? attW + ATT_GAP : 0;
        const mainRowW = iconBandW + richTextW + attBandW;
        // 标签行宽
        const tagFont = '12px "Microsoft YaHei"';
        const tagList = Array.isArray(d.tags) ? d.tags : [];
        const tagWs = tagList.map(t => Math.ceil(window.MF_MEASURE_TEXT((t && t.text) || "", tagFont).width) + 14);
        const tagsRowW = tagWs.reduce((a, b) => a + b, 0) + Math.max(0, tagWs.length - 1) * tagGap;
        // 图片（保持比例，最大 200×100）
        let imgW = 0, imgH = 0;
        if (d.image && d.image.url) {
            const iw = d.image.w || 120, ih = d.image.h || 80;
            imgW = Math.max(24, Math.min(200, iw));
            imgH = Math.round(imgW * (ih / iw));
            if (imgH > 100) { imgH = 100; imgW = Math.max(24, Math.round(imgH * (iw / ih))); }
        }
        const innerW = Math.max(mainRowW, tagsRowW, imgW, depth === 0 ? 80 : 36);
        // 节点最大宽度 = 设置项「节点文本自动换行宽度」
        const maxW = Math.round(window.MF_S ? Math.max(120, +window.MF_S("maxTextWidth") || 500) : 520);
        const W = Math.round(Math.max(depth === 0 ? 120 : 60, Math.min(maxW, innerW + padX * 2)));
        const singleTextH = Math.max(sp.h, st.fontSize + 14);
        const imgGap = window.MF_S ? Math.max(0, +window.MF_S("imgTextGap") || 0) : 8;
        // 纯文本自动换行：超过可用宽度就折行（折行后走与富文本相同的"逐行 <text>"渲染）
        let textLines = richLayout;
        if (!textLines) {
            const avail = Math.max(48, maxW - padX * 2 - iconBandW - attBandW);
            const wrapped = wrapPlainText(text, fontCss, avail);
            if (wrapped.length > 1) {
                textLines = wrapped.map(l => {
                    const lw = window.MF_MEASURE_TEXT(l, fontCss).width;
                    return { runs: [{ r: null, t: l, w: lw, x: 0 }], w: lw };
                });
                if (!richLineH) richLineH = Math.max(sp.h, st.fontSize + 14);
            }
        }
        if (textLines) richTextW = textLines.reduce((a, l) => Math.max(a, l.w), 0);
        const textH = textLines ? richLineH * textLines.length : singleTextH;
        const H = Math.round((imgH ? imgH + imgGap : 0) + textH + (tagWs.length ? 26 : 0));
        // 多行文本时，图标/附件图标对齐到整个文本块的垂直中心
        const textY = Math.round((imgH ? imgH + imgGap : 0) + (textLines ? textH / 2 : singleTextH / 2));
        const tagY = H - (tagWs.length ? 22 : 0);

        // ★ 正文可用区（节点局部坐标）：左界让开前导图标，右界让开附件图标带。
        //   单行 / 多行正文、附件图标定位、图标命中区全部以这三个量为唯一基准 ——
        //   否则"无前导图标 + 有附件图标"时正文按 refX:50% 居中于**整节点**，会压到图标上。
        const attX0 = W - padX - attW;                       // 附件带左边界
        const boxL = padX + iconBandW;                       // 正文左边界
        const boxR = Math.max(boxL, W - padX - attBandW);     // 正文右边界
        const noteIcX = attX0 + NOTE_IC_W;                    // 📄 右对齐点（note 靠左）
        const codeIcX = W - padX;                             // </> 右对齐点（code 贴右内边距）

        const isEllipse = st.shape === "ellipse";
        const isPill = st.shape === "pill";
        const isUnderline = st.shape === "underline";
        const rx = isUnderline ? 0 : st.shape === "rect" ? 0 : isPill ? Math.min(Math.round(H / 2), 40) : st.radius;
        const startMode = icons.length;   // 有图标 → 文字左对齐排版

        // ★ 纵向一律用 refY 百分比字符串定位，绝不混用绝对 y —— X6 中 refY 与 y 是叠加关系，
        //   两者共存会把文字推到节点底边外（第 10/11 轮踩坑）。
        //   注意：本 x6 构建里 refY 传**数字**会按像素处理，只有 "50%" 这种百分比才是比例。
        const refTextY = (textY / H * 100).toFixed(2) + "%";
        const refTagY = (tagY / H * 100).toFixed(2) + "%";

        const markup = [];
        const attrs = {};
        if (isEllipse) {
            markup.push({ tagName: "ellipse", selector: "body" });
            attrs.body = { refCx: "50%", refCy: "50%", refRx: "50%", refRy: "50%",
                fill: st.fill, stroke: st.stroke, strokeWidth: st.strokeWidth, class: "mf-body" };
        } else {
            markup.push({ tagName: "rect", selector: "body" });
            attrs.body = { refWidth: "100%", refHeight: "100%", fill: st.fill,
                stroke: isUnderline ? "none" : st.stroke, strokeWidth: isUnderline ? 0 : st.strokeWidth,
                rx: rx, ry: rx, class: "mf-body",
                strokeDasharray: st.borderDash ? "5 3" : "none" };
        }
        if (isUnderline) {
            markup.push({ tagName: "path", selector: "uline" });
            attrs.uline = { refWidth: "100%", refHeight: "100%",
                d: "M 2 " + (H - 2) + " L " + (W - 2) + " " + (H - 2),
                stroke: st.stroke === "transparent" ? st.fill : st.stroke,
                strokeWidth: Math.max(2, st.strokeWidth || 2), fill: "none" };
        }
        markup.push({ tagName: "image", selector: "image" });
        attrs.image = (d.image && d.image.url)
            ? { width: imgW, height: imgH, x: Math.round((W - imgW) / 2), y: 4,
                href: d.image.url, "xlink:href": d.image.url,
                preserveAspectRatio: "xMidYMid meet", display: "block" }
            : { display: "none" };
        markup.push({ tagName: "text", selector: "icons" });
        attrs.icons = icons.length
            ? { x: padX, refX: 0, refY: refTextY, text: icons.join(" "), fontSize: 15, fill: st.color,
                textAnchor: "start", textVerticalAnchor: "middle", display: "block" }
            : { display: "none" };
        markup.push({ tagName: "text", selector: "label" });
        // 单行正文：在 [boxL, boxR] 内定位（有前导图标 → 左对齐；否则居中于正文带，而非整节点）
        const labelX = startMode
            ? boxL
            : Math.round(boxL + Math.max(0, (boxR - boxL - m.width) / 2));
        attrs.label = textLines
            ? { display: "none" }
            : { x: labelX, refX: 0, refY: refTextY, text: text, fontSize: st.fontSize,
                fontWeight: st.bold ? 700 : 400, fontStyle: st.italic ? "italic" : "normal",
                textDecoration: st.underline ? "underline" : "none", fill: st.color,
                textAnchor: "start", textVerticalAnchor: "middle", fontFamily: "Microsoft YaHei" };
        // ── 节点附件图标：备注 📄 / 代码 </>（贴右内边距，与文本行垂直居中）──
        //   右侧为它们预留了 图标宽 + ATT_GAP 的硬留白，正文永远不会压到图标上。
        markup.push({ tagName: "text", selector: "noteIc" });
        attrs.noteIc = hasNote
            ? { x: noteIcX, refX: 0, refY: refTextY, text: "\uD83D\uDCC4", fontSize: 13,
                fill: "#93C5FD", textAnchor: "end", textVerticalAnchor: "middle", display: "block" }
            : { display: "none" };
        markup.push({ tagName: "text", selector: "codeIc" });
        attrs.codeIc = hasCode
            ? { x: codeIcX, refX: 0, refY: refTextY, text: "</>", fontFamily: "Consolas, monospace", fontSize: 10,
                fill: "#7DD3FC", textAnchor: "end", textVerticalAnchor: "middle", display: "block" }
            : { display: "none" };
        // ── 多行文本（富文本 / 自动换行）：每行每 run 一个 <text>；──
        //    横向绝对 x 累加，纵向只用 refY 百分比；带背景色的 run 先垫 rect。
        if (textLines) {
            const align = d.richAlign === "center" || d.richAlign === "right"
                ? d.richAlign : (startMode ? "left" : "center");
            const blockTop = imgH ? imgH + imgGap : 0;
            const startOf = (lineW) => align === "center" ? Math.round(boxL + Math.max(0, (boxR - boxL - lineW) / 2))
                : align === "right" ? Math.round(Math.max(boxL, boxR - lineW))
                : boxL;
            textLines.forEach((line, li) => {
                const startX = startOf(line.w);
                const cy = blockTop + richLineH * (li + 0.5);
                line.runs.forEach((item, ri) => {
                    const bg = item.r && item.r.bg;
                    if (!bg) return;
                    markup.push({ tagName: "rect", selector: "hb" + li + "_" + ri });
                    attrs["hb" + li + "_" + ri] = {
                        x: Math.round(startX + item.x) - 2,
                        refY: ((cy - richLineH / 2 + 1) / H * 100).toFixed(2) + "%",
                        width: item.w + 4, height: Math.max(10, Math.round(richLineH) - 4),
                        rx: 3, ry: 3, fill: bg, stroke: "none", display: "block"
                    };
                });
            });
            textLines.forEach((line, li) => {
                const startX = startOf(line.w);
                const cy = blockTop + richLineH * (li + 0.5);
                line.runs.forEach((item, ri) => {
                    const r = item.r;
                    const sz = (r && r.sz) || st.fontSize;
                    const sup = !!(r && r.sup), sub = !!(r && r.sub);
                    // 上下标：不用 dy（会与 textVerticalAnchor 打架），直接把基线挪几个像素
                    const baseY = cy + (sup ? -sz * 0.30 : sub ? sz * 0.18 : 0);
                    const deco = [(r ? r.u : st.underline) ? "underline" : "", r && r.s ? "line-through" : ""]
                        .filter(Boolean).join(" ");
                    markup.push({ tagName: "text", selector: "rt" + li + "_" + ri });
                    attrs["rt" + li + "_" + ri] = {
                        x: Math.round(startX + item.x), refX: 0,
                        refY: (baseY / H * 100).toFixed(2) + "%",
                        text: r ? r.t : item.t,
                        fontSize: sup || sub ? Math.max(8, Math.round(sz * 0.72)) : sz,
                        fontWeight: (r ? r.b : st.bold) ? 700 : 400,
                        fontStyle: (r ? r.i : st.italic) ? "italic" : "normal",
                        textDecoration: deco || "none",
                        fill: (r && r.c) || st.color,
                        textAnchor: "start", textVerticalAnchor: "middle",
                        fontFamily: "Microsoft YaHei", display: "block"
                    };
                });
            });
        }
        // 附件图标的命中区（节点局部坐标）：1.core 的 node:click 用它判定"点到了图标"
        //   几何与上面的 noteIcX / codeIcX 同源，改定位不会漂移
        const textTop = imgH ? imgH + imgGap : 0;
        const textBottom = textTop + textH;
        const att = [];
        if (hasNote) att.push({ kind: "note", x0: attX0 - 2, x1: noteIcX + 2,
            y0: textTop - 4, y1: textBottom + 4 });
        if (hasCode) att.push({ kind: "code", x0: codeIcX - CODE_IC_W - 2, x1: codeIcX + 2,
            y0: textTop - 4, y1: textBottom + 4 });
        let tx = (W - tagsRowW) / 2;
        tagList.forEach((t, i) => {
            const tw = tagWs[i];
            markup.push({ tagName: "rect", selector: "tagbg" + i });
            attrs["tagbg" + i] = { x: Math.round(tx), refY: refTagY, width: tw, height: 18, rx: 4, ry: 4,
                fill: (t && t.bg) || "#334155", stroke: "none" };
            markup.push({ tagName: "text", selector: "tag" + i });
            attrs["tag" + i] = { x: Math.round(tx + tw / 2), refX: 0, refY: ((tagY + 9) / H * 100).toFixed(2) + "%",
                text: (t && t.text) || "", fontSize: 11, fill: "#FFFFFF",
                textAnchor: "middle", textVerticalAnchor: "middle" };
            tx += tw + tagGap;
        });
        return { markup: markup, attrs: attrs, w: W, h: H, att: att };
    }

    function setMarkupSafe(node, markup) {
        try {
            if (typeof node.setMarkup === "function") node.setMarkup(markup);
            else node.store.set("markup", markup);
        } catch (err) { /* ignoring */ }
    }
    // ══════════════ 呈现属性统一落地 ══════════════
    // ★★ 铁律（第 17 轮踩坑，与 rebuildNode 同一处理）：
    //   `graph.addNode({ attrs })` 会把 **X6 对 <text> 的默认属性合并进来**（关键是 refX = 0.5）。
    //   X6 的 refX/refY 不是"可选补充"，而是 transform: translate(refX×W, refY×H)，**与绝对 x/y 叠加**。
    //   于是任何"运行中新建、之后没被 rebuild 过的"主题，label 都会被右移 W/2 —— 文字半截出框。
    //   整篇文档加载时 restoreGraph 会跑一遍 MF_REBUILD_ALL_NODES 所以看不出来，只在
    //   「Tab 新建主题 / AI 生成 / 空图起步」时暴露。这里统一用整体替换把形状默认值挡在门外。
    function applyPresentationAttrs(node, pres) {
        try { node.store.set("attrs", pres.attrs, { overwrite: true }); }
        catch (err) { node.attr(pres.attrs); }
    }
    function rebuildNode(node) {
        const d = node.getData() || {};
        const pres = buildNodePresentation(d, depthOf(node));
        setMarkupSafe(node, pres.markup);
        // ★ attrs 必须整体替换：node.attr() 是按路径深合并，旧格式节点（升级前存档）
        //   残留的 label.refY:"50%" 与新写入的 y:textY 叠加（X6 中 ref 与 x/y 相加），
        //   文字被推到 y = H/2 + H/2 = H —— 正好压在节点底边外（文字出框 bug）。
        applyPresentationAttrs(node, pres);
        node.resize(pres.w, pres.h);
        // 附件图标的命中几何缓存（node:click 判定用；带节点尺寸兜底重算）
        try {
            node.__mfAtt = { list: pres.att || [], w: pres.w, h: pres.h };
        } catch (err) { /* ignoring */ }
    }
    // 节点局部坐标 → 命中的附件图标类型（"note" | "code" | null）
    window.MF_ATT_HIT = function (node, lx, ly) {
        if (!node) return null;
        let geo = node.__mfAtt;
        try {
            const size = node.getSize();
            if (!geo || Math.abs(geo.w - size.width) > 1 || Math.abs(geo.h - size.height) > 1) {
                const pres = buildNodePresentation(node.getData() || {}, depthOf(node));
                geo = { list: pres.att || [], w: pres.w, h: pres.h };
                node.__mfAtt = geo;
            }
        } catch (err) { return null; }
        for (const g of geo.list) {
            if (lx >= g.x0 && lx <= g.x1 && ly >= g.y0 && ly <= g.y1) return g.kind;
        }
        return null;
    };
    // 旧存档自愈：fromJSON 恢复后把全部主题节点按当前呈现格式重建一次
    //（清除旧格式 attrs 残留、补齐新增 markup 选择器、按最新测量重算尺寸）
    window.MF_REBUILD_ALL_NODES = function () {
        allMindNodes().forEach(n => {
            try { rebuildNode(n); } catch (err) { /* ignoring */ }
        });
    };

    // 内容/样式修改入口（属性面板、AI、探针用）
    // ★ 本 x6.min.js 的 setData 默认深合并（嵌套对象无法删键），必须 overwrite 全量替换
    window.MF_SET_NODE_CONTENT = function (node, patch) {
        if (!node) return;
        window.MF_PUSH_UNDO();
        const d = node.getData() || {};
        node.setData(Object.assign({}, d, patch), { overwrite: true });
        rebuildNode(node);
        relayoutAfterChange();
    };
    window.MF_SET_NODE_STYLE = function (node, patch, clearKey) {
        if (!node) return;
        window.MF_PUSH_UNDO();
        const d = node.getData() || {};
        const style = Object.assign({}, d.style);
        if (clearKey) delete style[clearKey];
        else if (patch) Object.keys(patch).forEach(k => {
            if (patch[k] === null) delete style[k]; else style[k] = patch[k];
        });
        node.setData(Object.assign({}, d, { style: style }), { overwrite: true });
        rebuildNode(node);
        relayoutAfterChange();
    };

    // ══════════════ 节点创建 ══════════════
    let branchCounter = 0;
    function createMindNode(opt) {
        const g = graph();
        const depth = opt.depth || 0;
        const branch = opt.branch != null ? opt.branch : (branchCounter++ % themeColors().branches.length);
        const d = {
            kind: "mind",
            text: opt.text,
            parentId: opt.parentId || null,
            side: opt.side || "R",
            branch: branch,
            folded: false
        };
        ["note", "code", "icons", "tags", "image", "style"].forEach(k => {
            if (opt[k] != null) d[k] = opt[k];
        });
        const pres = buildNodePresentation(d, depth);
        const node = g.addNode({
            shape: "rect",
            x: opt.x || 0, y: opt.y || 0,
            width: pres.w, height: pres.h,
            markup: pres.markup,
            attrs: pres.attrs,
            data: d,
            zIndex: 100 + depth
        });
        // ★ addNode 会合并 X6 对 <text> 的默认 refX=0.5（见 applyPresentationAttrs 注释），
        //   必须立刻整体替换一次，否则新主题的文字右移半个节点宽。
        applyPresentationAttrs(node, pres);
        try { node.__mfAtt = { list: pres.att || [], w: pres.w, h: pres.h }; } catch (err) { /* ignoring */ }
        return node;
    }

    function relayoutAfterChange() {
        window.MF_APPLY_FOLD_VISIBILITY();   // ★ 先由 folded 状态全局重算可见性，再布局
        window.MF_LAYOUT_MIND(false);
        window.MF_REFRESH_COUNTS();
        window.MF_SCHEDULE_SAVE();
        if (window.MF_ON_SELECTION_CHANGED) window.MF_ON_SELECTION_CHANGED();
    }

    // ══════════════ 三种布局 ══════════════
    // 第一遍：递归量子树尺寸并分配每个节点的方向（__side），写入 pos[id] = { w, h, kidNodes }
    // parentSide = 本节点自己的方向（逻辑结构恒 R；导图模式根的子节点交替、深层继承）
    function measureSubtree(node, pos, layoutMode, parentSide) {
        const d = node.getData() || {};
        const size = node.getSize();
        let kids = childrenOf(node.id).filter(c => !(c.getData() || {}).foldedHidden);
        // 折叠的节点视为叶子
        if (d.folded) kids = [];
        if (layoutMode === "logic") {
            kids.forEach(c => { c.__side = "R"; });
        } else if (layoutMode === "mindmap") {
            if (!d.parentId) {
                // 尊重节点已存方向（创建时交替分配；属性面板 / 拖拽落点可修改）
                kids.forEach(c => { c.__side = ((c.getData() || {}).side === "L") ? "L" : "R"; });
            } else {
                kids.forEach(c => { c.__side = parentSide; });
            }
        }
        if (!kids.length) {
            pos[node.id] = { w: size.width, h: size.height, kidNodes: [] };
            return pos[node.id];
        }
        if (layoutMode !== "org") {
            // 方向写回 data.side，保证连线锚点与布局一致
            kids.forEach(c => {
                const dd = c.getData();
                if (dd.side !== c.__side) c.setData(Object.assign({}, dd, { side: c.__side }));
            });
        }
        if (layoutMode === "org") {
            // 组织结构：子节点横向排布 —— 子树高 = 自身高 + 间距 + 最高子树
            let maxKidH = 0, kidW = 0;
            kids.forEach(c => {
                const info = measureSubtree(c, pos, layoutMode, "D");
                maxKidH = Math.max(maxKidH, info.h);
                kidW += info.w;
            });
            kidW += GAP_X * (kids.length - 1);
            pos[node.id] = { w: Math.max(size.width, kidW), h: size.height + SUB_GAP_X + maxKidH, kidNodes: kids, orgKidW: kidW };
            return pos[node.id];
        }
        // 逻辑结构 / 导图：子树纵向堆叠
        let totalH = 0;
        kids.forEach(c => {
            const info = measureSubtree(c, pos, layoutMode, c.__side || parentSide);
            totalH += info.h;
        });
        totalH += GAP_Y * (kids.length - 1);
        pos[node.id] = { w: size.width, h: Math.max(size.height, totalH), kidNodes: kids };
        return pos[node.id];
    }

    // 第二遍：按量好的尺寸落位（逻辑结构 / 导图）
    function placeVertical(node, x, y, pos) {
        const info = pos[node.id];
        const size = node.getSize();
        // 节点垂直居中于子树块
        node.setPosition(x, y + (info.h - size.height) / 2);
        const kids = info.kidNodes || [];
        if (!kids.length) return;
        let cy = y;
        kids.forEach(c => {
            const kInfo = pos[c.id];
            const kSize = c.getSize();
            const kside = c.__side || "R";
            if (kside === "R") placeVertical(c, x + size.width + GAP_X, cy, pos);
            else placeVertical(c, x - kSize.width - GAP_X, cy, pos);
            cy += kInfo.h + GAP_Y;
        });
    }

    // 组织结构落位：子节点横排在下方、相对父节点水平居中
    function placeOrg(node, x, y, pos) {
        const info = pos[node.id];
        const size = node.getSize();
        node.setPosition(x, y);
        const kids = info.kidNodes || [];
        if (!kids.length) return;
        let cx = x + size.width / 2 - (info.orgKidW || 0) / 2;
        const cy = y + size.height + SUB_GAP_X;
        kids.forEach(c => {
            placeOrg(c, cx, cy, pos);
            cx += pos[c.id].w + GAP_X;
        });
    }

    let lastRootCenter = { x: 380, y: 300 };

    // 以 node 的当前位置为锚点，重排它的整棵子树（自由拖拽后子主题跟随）
    // 节点保持落点不动，后代按标准间距在节点两侧（side）重新铺开
    function layoutSubtreeFrom(node) {
        const mode = doc().mindLayout;
        if (mode === "org") { window.MF_LAYOUT_MIND(false); return; }
        const pos = {};
        measureSubtree(node, pos, mode, (node.getData() || {}).side || "R");
        const info = pos[node.id];
        const p = node.getPosition();
        // placeVertical 会把节点垂直居中于子树块 —— 反推 y 使节点顶点保持落点
        placeVertical(node, p.x, p.y - (info.h - node.getSize().height) / 2, pos);
        rebuildMindEdges();
    }

    window.MF_LAYOUT_MIND = function (fitView) {
        const root = rootNode();
        if (!root) { rebuildMindEdges(); return; }
        const mode = doc().mindLayout;
        const pos = {};
        measureSubtree(root, pos, mode, "R");
        // 从当前根中心出发布局，保证视觉稳定
        const rc = root.getPosition();
        const rs = root.getSize();
        lastRootCenter = { x: rc.x + rs.width / 2, y: rc.y + rs.height / 2 };
        const info = pos[root.id];
        if (mode === "org") {
            placeOrg(root, lastRootCenter.x - rs.width / 2, lastRootCenter.y - info.h / 2, pos);
        } else {
            placeVertical(root, lastRootCenter.x - rs.width / 2, lastRootCenter.y - info.h / 2, pos);
        }
        // 根的 side 恒为 R（布局内部用它区分）
        root.setData(Object.assign({}, root.getData(), { side: (root.getData().side || "R") }));
        rebuildMindEdges();
        if (window.MF_APPLY_FOLD_VISIBILITY) window.MF_APPLY_FOLD_VISIBILITY();
        if (fitView) setTimeout(() => { try { window.graph.zoomToFit({ padding: 60, maxScale: 1.2 }); } catch (e) { /* ignoring */ } }, 50);
    };

    // ══════════════ 连线重建 ══════════════
    // 三种类型；圆角折线用自绘连接器（不依赖 router —— ortho 路由在本 min 包渲染失败会连线消失）
    const EDGE_CONNECTORS = {
        curve:    { connector: { name: "mind" } },         // 自定义贝塞尔（方向感知）
        rounded:  { connector: { name: "mindRound" } },    // 圆角折线（中线正交 + 圆角）
        straight: { connector: { name: "normal" } }        // 直线
    };
    function rebuildMindEdges() {
        const g = graph();
        g.getEdges().filter(e => (e.getData() || {}).kind === "mind-edge").forEach(e => g.removeCell(e));
        const colors = themeColors();
        const type = doc().mindEdgeType || "curve";
        const cfg = EDGE_CONNECTORS[type] || EDGE_CONNECTORS.curve;
        allMindNodes().forEach(node => {
            const d = node.getData() || {};
            if (!d.parentId || d.foldedHidden) return;
            const parent = nodeById(d.parentId);
            if (!parent) return;
            const pd = parent.getData() || {};
            if (pd.folded) return;
            const mode = doc().mindLayout;
            let side = d.side || "R";
            if (mode === "logic") side = "R";
            if (mode === "org") side = "D";
            const branch = d.branch != null ? d.branch : (pd.branch || 0);
            const depth = depthOf(node);
            // 颜色优先级：节点连线色覆盖 > 基础样式默认色 > 分支色
            // 「节点连线样式继承祖先节点」关闭时，二级及以下不再沿用一级分支色，
            // 统一降到基础连线色（未设置则用中性灰蓝），同级观感一致。
            const base = doc().baseStyle || {};
            const st = resolvedStyle(d, depth);
            const inherit = !window.MF_S || window.MF_S("edgeInherit") !== false;
            const branchColor = colors.branches[branch % colors.branches.length];
            const color = st.lineColor || base.edgeColor ||
                (inherit || depth <= 1 ? branchColor : "#64748B");
            const sw = base.edgeWidth != null ? base.edgeWidth : (depth === 1 ? 2.2 : 1.6);
            const dash = base.edgeDash ? "6 4" : null;
            let edge;
            if (mode === "org") {
                // 组织结构：父底边中点 → 子顶边中点；默认平滑，用户改了类型则跟随
                edge = g.addEdge({
                    shape: "edge",
                    source: { cell: parent.id, anchor: { name: "bottom" } },
                    target: { cell: node.id, anchor: { name: "top" } },
                    connector: type === "curve" ? { name: "smooth" }
                        : type === "rounded" ? { name: "mindRoundV" } : cfg.connector,
                    attrs: { line: { stroke: color, strokeWidth: sw, strokeDasharray: dash, targetMarker: null } },
                    data: { kind: "mind-edge", from: parent.id, to: node.id },
                    zIndex: 50
                });
            } else {
                const srcAnchor = side === "R" ? "right" : "left";
                const tgtAnchor = side === "R" ? "left" : "right";
                edge = g.addEdge({
                    shape: "edge",
                    source: { cell: parent.id, anchor: { name: srcAnchor } },
                    target: { cell: node.id, anchor: { name: tgtAnchor } },
                    connector: cfg.connector,
                    attrs: { line: { stroke: color, strokeWidth: sw, strokeDasharray: dash, targetMarker: null } },
                    data: { kind: "mind-edge", from: parent.id, to: node.id },
                    zIndex: 50
                });
            }
        });
    }
    window.MF_REBUILD_EDGES = rebuildMindEdges;

    // ══════════════ 主题重刷 ══════════════
    window.MF_RETHEME_MIND = function () {
        allMindNodes().forEach(n => rebuildNode(n));
        rebuildMindEdges();
        if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
    };

    // ══════════════ 增删改 ══════════════
    function pickSelection() {
        const sel = window.MF_SELECTED_NODES().filter(n => (n.getData() || {}).kind === "mind");
        if (sel.length) return sel[0];
        return rootNode();
    }
    // 新增主题后的收尾：按设置项「创建新节点的行为」决定 选中 / 进入编辑
    //   edit（默认）：激活并进入编辑 · select：只激活 · none：不激活
    function afterCreate(node) {
        const beh = window.MF_S ? window.MF_S("createBehavior") : "edit";
        if (beh === "none") return;
        window.MF_SELECT_ONLY(node);
        if (beh === "select") return;
        openEditFor(node);
    }
    // 思维导图走富文本编辑器（带格式工具条），流程图走纯文本内联编辑器
    function openEditFor(node) {
        const rich = !window.MF_S || window.MF_S("richTextEdit") !== false;
        if (doc().mode === "mind" && rich && window.MF_OPEN_RICH) { window.MF_OPEN_RICH(node); return; }
        window.MF_OPEN_EDITOR(node);
    }
    window.MF_ADD_CHILD = function (sideHint) {
        const parent = pickSelection();
        if (!parent) return;
        window.MF_PUSH_UNDO();
        const pd = parent.getData() || {};
        const mode = doc().mindLayout;
        let side = pd.side || "R";
        if (mode === "logic") side = "R";
        if (mode === "mindmap") {
            // 继承父侧；根节点按按钮方向（sideHint），无提示时按现有数量交替
            if (!pd.parentId) {
                const count = childrenOf(parent.id).length;
                side = sideHint || (count % 2 === 0 ? "R" : "L");
            }
        }
        if (mode === "org") side = "D";
        const depth = depthOf(parent) + 1;
        const branch = depth === 1 ? (branchCounter++ % themeColors().branches.length) : (pd.branch || 0);
        const node = createMindNode({ text: "新主题", depth: depth, parentId: parent.id, side: side, branch: branch });
        if (pd.folded) { parent.setData(Object.assign({}, pd, { folded: false })); }
        relayoutAfterChange();
        afterCreate(node);
    };
    window.MF_ADD_SIBLING = function () {
        const sel = pickSelection();
        if (!sel) return;
        const d = sel.getData() || {};
        if (!d.parentId) { window.MF_ADD_CHILD(); return; }  // 根节点没有同级
        window.MF_PUSH_UNDO();
        const depth = depthOf(sel);
        const node = createMindNode({ text: "新主题", depth: depth, parentId: d.parentId, side: d.side, branch: d.branch });
        relayoutAfterChange();
        afterCreate(node);
    };
    window.MF_REMOVE_MIND_NODES = function (nodes) {
        const mind = (nodes || []).filter(n => (n.getData() || {}).kind === "mind");
        const summaries = (nodes || []).filter(n => (n.getData() || {}).kind === "mind-summary");
        if (!mind.length && !summaries.length) return;
        if (mind.length) {
            const ids = new Set();
            mind.forEach(n => subtreeIds(n.id).forEach(i => ids.add(i)));
            // 不允许删掉最后一个根
            if (mind.some(n => !(n.getData() || {}).parentId)) {
                const roots = allMindNodes().filter(n => !(n.getData() || {}).parentId);
                if (roots.length <= 1) {
                    window.MF_STATUS("至少保留一个中心主题");
                    return;
                }
            }
            // 包含被删节点的概要一并删除
            graph().getNodes().filter(n => (n.getData() || {}).kind === "mind-summary")
                .filter(s => ((s.getData() || {}).wrapIds || []).some(id => ids.has(id)))
                .forEach(s => graph().removeCell(s));
            ids.forEach(id => { const c = nodeById(id); if (c) graph().removeCell(c); });
        }
        summaries.forEach(s => graph().removeCell(s));
        rebuildMindEdges();
        if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
    };
    window.MF_SET_MIND_TEXT = function (node, text) {
        const d = node.getData() || {};
        // 属性面板直接改纯文本 → 丢弃富文本 run（否则渲染仍以 rich 为准，改了没反应）
        node.setData(Object.assign({}, d, { text: text, rich: null }), { overwrite: true });
        rebuildNode(node);
        relayoutAfterChange();
    };

    // ══════════════ 折叠 / 展开 ══════════════
    // 节点是否被折叠隐藏（祖先链存在 folded）—— 概要/关联线可见性也用它
    window.MF_IS_NODE_HIDDEN = function (node) {
        let p = (node.getData() || {}).parentId;
        while (p) {
            const pn = nodeById(p);
            if (!pn) break;
            if ((pn.getData() || {}).folded) return true;
            p = (pn.getData() || {}).parentId;
        }
        return false;
    };
    // 可见性统一重算：节点隐藏 ⇔ 祖先链上存在 folded 节点。
    // ★ 不再在切换折叠时逐点标记 foldedHidden —— 那会在"折叠孙辈 → 折叠/展开父级"时
    //   残留错误的隐藏标记导致连线丢失。这里每次全量重算，撤销/恢复后同样自愈。
    window.MF_APPLY_FOLD_VISIBILITY = function () {
        const flowMode = doc().mode === "flow";
        allMindNodes().forEach(n => {
            const d = n.getData() || {};
            // foldHidden：**只**由祖先链的 folded 决定 —— 这个值要随文档存盘，不能被模式污染。
            let foldHidden = false;
            let p = d.parentId;
            while (p) {
                const pn = nodeById(p);
                if (!pn) break;
                if ((pn.getData() || {}).folded) { foldHidden = true; break; }
                p = (pn.getData() || {}).parentId;
            }
            if (!!d.foldedHidden !== foldHidden) {
                n.setData(Object.assign({}, d, { foldedHidden: foldHidden }));
            }
            // ★ 实际显示：折叠隐藏 ∪ 跨模式隐藏。流程模式下若不认领 __mfModeHidden 标记，
            //   这里会把整片脑图树点亮，而 MF_APPLY_MODE_VISIBILITY 的标记仍是 true，
            //   下一次又不会压回去 —— 于是脑图图元永久漏在流程图里。
            const hidden = foldHidden || flowMode || !!n.__mfModeHidden;
            const v = graph().findViewByCell(n);
            if (v && v.container) v.container.style.display = hidden ? "none" : "";
            try { if (n.setVisible) n.setVisible(!hidden); } catch (err) { /* ignoring */ }
        });
        if (window.MF_REFRESH_FOLD_BADGES) window.MF_REFRESH_FOLD_BADGES();
        if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();   // 概要/关联线跟随
        // 最后再套一层「模式可见性」—— 上面会把全部主题按 folded 点亮，
        // 若当前处于流程图模式，必须先压回去（顺序不能反）。
        if (window.MF_APPLY_MODE_VISIBILITY) window.MF_APPLY_MODE_VISIBILITY();
    };
    window.MF_TOGGLE_FOLD = function () {
        const node = pickSelection();
        if (!node) return;
        const kids = childrenOf(node.id);
        if (!kids.length) { window.MF_STATUS("该主题没有子主题"); return; }
        window.MF_PUSH_UNDO();
        const d = node.getData();
        const folded = !d.folded;
        node.setData(Object.assign({}, d, { folded: folded }));
        // 边框虚线作为折叠标记
        node.attr("body/strokeDasharray", folded ? "5 3" : null);
        // 可见性 / 布局 / 连线由 relayoutAfterChange → MF_APPLY_FOLD_VISIBILITY 全局重算
        relayoutAfterChange();
        window.MF_STATUS(folded ? "已折叠（Space 展开）" : "已展开");
    };

    // ══════════════ 拖拽挂接 + 自由移动 ══════════════
    let dragNode = null, dropTarget = null, preMoveSnap = null, preMovePos = null;
    graph().on("node:mousedown", ({ node, e }) => {
        if (doc().mode !== "mind") return;
        const dd = node.getData();
        if (!dd || dd.kind !== "mind") return;
        if (e && e.button !== 0) return;
        // 拖动开始前预存快照与位置，结束后入栈 —— 撤销可回到拖拽前
        preMoveSnap = window.MF_SNAPSHOT_NOW ? window.MF_SNAPSHOT_NOW() : null;
        preMovePos = node.getPosition();
    });
    graph().on("node:mousemove", ({ node, e, x, y }) => {
        if (doc().mode !== "mind") return;
        const d = node.getData();
        if (!d || d.kind !== "mind") return;
        dragNode = node;
        // 找指针下的目标节点（本地坐标包含判断）
        let found = null;
        for (const n of allMindNodes()) {
            if (n.id === node.id) continue;
            const nd = n.getData() || {};
            if (nd.foldedHidden) continue;
            const p = n.getPosition(), s = n.getSize();
            if (x >= p.x && x <= p.x + s.width && y >= p.y && y <= p.y + s.height) { found = n; break; }
        }
        if (found && (isDescendant(found, node.id) || found.id === (d.parentId || null) && false)) found = null;
        if (found && isDescendant(found, node.id)) found = null;  // 不能挂到自己的子孙
        if (found && found.id === d.parentId) found = null;       // 挂回原父无意义
        if (dropTarget && (!found || found.id !== dropTarget.id)) {
            const v = graph().findViewByCell(dropTarget);
            if (v) v.container.classList.remove("mf-drop-target");
            dropTarget = null;
        }
        if (found && found.id !== (dropTarget || {}).id) {
            dropTarget = found;
            const v = graph().findViewByCell(found);
            if (v) v.container.classList.add("mf-drop-target");
        }
    });
    graph().on("node:moved", ({ node }) => {
        if (doc().mode !== "mind") return;
        const d = node.getData();
        if (!d || d.kind !== "mind") return;
        if (preMoveSnap) { window.MF_PUSH_UNDO_SNAPSHOT(preMoveSnap); preMoveSnap = null; }
        const target = dropTarget;
        dropTarget = null;
        const v = graph().findViewByCell(node);
        if (target) {
            const tv = graph().findViewByCell(target);
            if (tv) tv.container.classList.remove("mf-drop-target");
            const pd = target.getData() || {};
            const depth = depthOf(target) + 1;
            // 重新计算 branch（挂到新父的一级分支继承父 branch；一级分支分配新色）
            let branch = d.branch;
            if (depth === 1) branch = branchCounter++ % themeColors().branches.length;
            else branch = pd.branch != null ? pd.branch : 0;
            // 依据布局确定 side
            let side = d.side || "R";
            const mode = doc().mindLayout;
            if (mode === "logic") side = "R";
            else if (mode === "mindmap" && !pd.parentId) {
                // 挂到根：按拖放点在根左侧还是右侧
                const rp = target.getPosition(), rs = target.getSize();
                const np = node.getPosition();
                side = (np.x + node.getSize().width / 2) < rp.x + rs.width / 2 ? "L" : "R";
            } else if (mode === "mindmap") side = pd.side || side;
            if (mode === "org") side = "D";
            node.setData(Object.assign({}, d, { parentId: target.id, side: side, branch: branch, foldedHidden: false }));
            if (pd.folded) target.setData(Object.assign({}, pd, { folded: false }));
            relayoutAfterChange();
            window.MF_STATUS("已移动到「" + (pd.text || "") + "」下");
        } else {
            // 自由移动：节点保持落点，整棵子树跟随（子主题按新侧向重新铺开）
            const mode = doc().mindLayout;
            if (mode === "mindmap" && depthOf(node) === 1) {
                const root = rootNode();
                if (root) {
                    const rp = root.getPosition(), rs = root.getSize();
                    const np = node.getPosition();
                    const side = (np.x + node.getSize().width / 2) < rp.x + rs.width / 2 ? "L" : "R";
                    if (side !== d.side) node.setData(Object.assign({}, d, { side: side }));
                }
            }
            layoutSubtreeFrom(node);
            window.MF_SCHEDULE_SAVE();
        }
    });

    // ══════════════ 对外：按树结构重建整图（AI 生成 / Markdown 导入用） ══════════════
    // tree = { text, children: [ { text, children: [...], meta: {note,code,tags,icons,image} } ] }
    //   返回 { root, count }；每个 entry 上会写回 __node（创建出来的 cell），
    //   供调用方继续挂概要（generalization）与关联线（links）。
    window.MF_BUILD_MIND_TREE = function (title, tree) {
        const g = graph();
        {
            // 清空现有 mind 内容（节点 + 概要 + 两类边）
            const toRemove = [
                ...allMindNodes(),
                ...g.getNodes().filter(n => (n.getData() || {}).kind === "mind-summary"),
                ...g.getEdges().filter(e => {
                    const k = (e.getData() || {}).kind;
                    return k === "mind-edge" || k === "mind-link";
                })
            ];
            toRemove.forEach(c => g.removeCell(c));
            branchCounter = 0;
            doc().title = title || "思维导图";
            const rootText = (tree && tree.text) || title || "中心主题";
            const metaOf = (k) => {
                const m = (k && k.meta) || {};
                const out = {};
                ["note", "code", "tags", "icons", "image", "style"].forEach(key => {
                    if (m[key] != null) out[key] = m[key];
                });
                return out;
            };
            const root = createMindNode(Object.assign({ text: rootText, depth: 0 }, metaOf(tree)));
            if (tree) tree.__node = root;
            const build = (parent, kids, depth) => {
                (kids || []).forEach(k => {
                    const pd = parent.getData();
                    let side = "R";
                    if (doc().mindLayout === "mindmap") {
                        if (depth === 1) {
                            const count = childrenOf(parent.id).length;
                            side = count % 2 === 0 ? "R" : "L";
                        } else side = pd.side;
                    }
                    const branch = depth === 1 ? (branchCounter++ % themeColors().branches.length) : (pd.branch || 0);
                    const n = createMindNode(Object.assign(
                        { text: k.text || "", depth: depth, parentId: parent.id, side: side, branch: branch },
                        metaOf(k)));
                    k.__node = n;
                    build(n, k.children, depth + 1);
                });
            };
            build(root, tree.children, 1);
        }
        // 根居中起点
        const root = rootNode();
        if (root) root.setPosition(340, 280);
        window.MF_LAYOUT_MIND(true);
        window.MF_REFRESH_COUNTS();
        window.MF_STATUS("已生成 " + countNodes() + " 个主题");
        return { root: root, count: countNodes() };
    };
    function countNodes() { return allMindNodes().length; }

    // ══════════════ 空图初始化 ══════════════
    function ensureRoot() {
        if (!rootNode()) {
            createMindNode({ text: "中心主题", depth: 0, x: 340, y: 280 });
            window.MF_LAYOUT_MIND(false);
        }
    }
    window.MF_ENSURE_MIND_ROOT = ensureRoot;

    // 模式切换到 mind 时补根
    const origSetMode = window.MF_SET_MODE;
    window.MF_SET_MODE = function (mode, silent) {
        origSetMode(mode, silent);
        if (mode === "mind") setTimeout(ensureRoot, 0);
        if (window.MF_ON_SELECTION_CHANGED) setTimeout(window.MF_ON_SELECTION_CHANGED, 0);
    };

    // ══════════════ 节点样式（功能区「样式」页） ══════════════
    // 原右侧属性面板已移除，全部控件收敛到功能区：形状 / 字号 / B I U / 边框宽圆角线型 /
    // 文字·填充·边框·连线四组颜色覆盖 / 分支色（应用到子树）/ 图标 / 一级分支左右位置。
    // 数据写入路径（MF_SET_NODE_STYLE / MF_SET_NODE_CONTENT / 分支号）与旧面板完全同源。
    (function initStyleControls() {
        const $id = (i) => document.getElementById(i);
        const selwrap = $id("rb-style-selwrap");
        const sideSection = $id("tb-style-side");
        const ppSideL = $id("pp-side-l"), ppSideR = $id("pp-side-r");
        const ppColors = $id("pp-colors");

        function current() {
            const sel = window.MF_SELECTED_NODES().filter(n => (n.getData() || {}).kind === "mind");
            return sel.length === 1 ? sel[0] : null;
        }

        function buildColors(activeBranch) {
            ppColors.innerHTML = "";
            themeColors().branches.forEach((c, i) => {
                const sw = document.createElement("div");
                sw.className = "pp-swatch" + (i === activeBranch ? " active" : "");
                sw.style.background = c;
                sw.title = "分支色 " + (i + 1);
                sw.addEventListener("click", () => {
                    const n = current();
                    if (!n) return;
                    window.MF_PUSH_UNDO();
                    subtreeIds(n.id).forEach(id => {
                        const m = nodeById(id);
                        if (!m) return;
                        const md = m.getData() || {};
                        m.setData(Object.assign({}, md, { branch: i }));
                    });
                    window.MF_RETHEME_MIND();
                    window.MF_SCHEDULE_SAVE();
                    buildColors(i);
                    window.MF_STATUS("已应用分支色到整个子树");
                });
                ppColors.appendChild(sw);
            });
        }

        function refresh() {
            const n = current();
            // 未选中主题：样式组整体置灰（画布组在 selwrap 之外，不受影响）
            if (selwrap) selwrap.classList.toggle("rb-nosel", !n);
            if (!n) return;
            const d = n.getData() || {};
            const depth = depthOf(n);
            // 左右位置只对"导图布局"的一级分支有意义 → 整组隐藏
            if (sideSection) {
                sideSection.style.display =
                    (doc().mode === "mind" && doc().mindLayout === "mindmap" && depth === 1) ? "" : "none";
            }
            ppSideL.classList.toggle("active", d.side === "L");
            ppSideR.classList.toggle("active", d.side !== "L");
            buildColors(d.branch != null ? d.branch : 0);
            refreshStyleUI();
        }
        window.MF_ON_SELECTION_CHANGED = refresh;
        window.MF_PROP_REFRESH = refresh;

        function setSide(side) {
            const n = current();
            if (!n) return;
            window.MF_PUSH_UNDO();
            n.setData(Object.assign({}, n.getData(), { side: side }));
            relayoutAfterChange();
            window.MF_STATUS(side === "L" ? "已移到根的左侧" : "已移到根的右侧");
        }
        ppSideL.addEventListener("click", () => setSide("L"));
        ppSideR.addEventListener("click", () => setSide("R"));

        // ════ 节点样式 + 富内容 ════
        const ppBold = $id("pp-bold"), ppItalic = $id("pp-italic"), ppUnderline = $id("pp-underline");
        const ppFontSize = $id("pp-fontsize"), ppShape = $id("pp-shape");
        const ppBorderWidth = $id("pp-borderwidth"), ppRadius = $id("pp-radius"), ppBorderDash = $id("pp-borderdash");

        function applyStyle(patch, clearKey) {
            const n = current();
            if (!n) return;
            window.MF_SET_NODE_STYLE(n, patch, clearKey);
            refresh();
        }
        function buildSwatches(container, getActive, onPick) {
            container.innerHTML = "";
            const mk = (color, label) => {
                const sw = document.createElement("div");
                sw.className = "pp-swatch" + (color && color === getActive() ? " active" : "");
                if (color) sw.style.background = color;
                else { sw.style.background = "#1E293B"; sw.textContent = "✕"; sw.classList.add("pp-swatch-clear"); }
                sw.title = label;
                sw.addEventListener("click", () => onPick(color || null));
                container.appendChild(sw);
            };
            mk(null, "清除覆盖（跟随默认）");
            window.MF_PALETTE.forEach(c => mk(c, c));
        }
        function toggleStyle(key) {
            const n = current();
            if (!n) return;
            const d = n.getData() || {};
            const eff = resolvedStyle(d, depthOf(n))[key];
            applyStyle({ [key]: !eff });
        }
        ppBold.addEventListener("click", () => toggleStyle("bold"));
        ppItalic.addEventListener("click", () => toggleStyle("italic"));
        ppUnderline.addEventListener("click", () => toggleStyle("underline"));
        ppFontSize.addEventListener("change", () => applyStyle({ fontSize: ppFontSize.value ? +ppFontSize.value : null }));
        ppShape.addEventListener("change", () => applyStyle({ shape: ppShape.value || null }));
        ppBorderWidth.addEventListener("change", () => applyStyle({ borderWidth: ppBorderWidth.value ? +ppBorderWidth.value : null }));
        ppRadius.addEventListener("change", () => applyStyle({ radius: ppRadius.value === "" ? null : +ppRadius.value }));
        ppBorderDash.addEventListener("change", () => {
            const v = ppBorderDash.value;
            applyStyle(v === "" ? { borderDash: null } : { borderDash: v === "dash" });
        });

        // ── 节点图片：写入实现的唯一出处 ──
        //   入口在功能区「开始 → 节点内容 → 图片」浮层（js/9.ribbon.js）；
        //   这里只暴露纯数据写入，保证"URL / 本地文件 / 移除"三条路径行为一致。
        window.MF_SET_NODE_IMAGE = function (node, url, statusText) {
            const live = node ? (graph().getCellById(node.id) || node) : null;
            if (!live) { window.MF_STATUS("请先选中一个主题"); return; }
            if (!url) {
                window.MF_SET_NODE_CONTENT(live, { image: null });
                if (window.MF_PROP_REFRESH) window.MF_PROP_REFRESH();
                window.MF_STATUS("已移除图片");
                return;
            }
            const img = new Image();
            img.onload = () => {
                window.MF_SET_NODE_CONTENT(live, {
                    image: { url: url, w: img.naturalWidth || 120, h: img.naturalHeight || 80 }
                });
                if (window.MF_PROP_REFRESH) window.MF_PROP_REFRESH();
                window.MF_STATUS(statusText || "图片已插入");
            };
            img.onerror = () => window.MF_STATUS("图片加载失败，请检查 URL 或换一个本地文件");
            img.src = url;
        };

        function refreshStyleUI() {
            const n = current();
            if (!n || (n.getData() || {}).kind !== "mind") return;
            const d = n.getData() || {};
            const s = d.style || {};
            const eff = resolvedStyle(d, depthOf(n));
            ppBold.classList.toggle("active", !!eff.bold);
            ppItalic.classList.toggle("active", eff.italic);
            ppUnderline.classList.toggle("active", eff.underline);
            ppFontSize.value = s.fontSize != null ? String(s.fontSize) : "";
            ppShape.value = s.shape || "";
            ppBorderWidth.value = s.borderWidth != null ? String(s.borderWidth) : "";
            ppRadius.value = s.radius != null ? String(s.radius) : "";
            ppBorderDash.value = s.borderDash === true ? "dash" : s.borderDash === false ? "solid" : "";
            buildSwatches($id("pp-text-colors"), () => s.color, c => applyStyle({ color: c }));
            buildSwatches($id("pp-fill-colors"), () => s.fill, c => applyStyle({ fill: c }));
            buildSwatches($id("pp-border-colors"), () => s.borderColor, c => applyStyle({ borderColor: c }));
            buildSwatches($id("pp-line-colors"), () => s.lineColor, c => applyStyle({ lineColor: c }));
            const icons = d.icons || [];
            const iconWrap = $id("pp-icons");
            iconWrap.innerHTML = "";
            window.MF_ICON_LIST.forEach(em => {
                const el = document.createElement("div");
                el.className = "pp-icon" + (icons.indexOf(em) >= 0 ? " active" : "");
                el.textContent = em;
                el.addEventListener("click", () => {
                    const cur = ((current().getData() || {}).icons) || [];
                    const next = cur.indexOf(em) >= 0 ? cur.filter(x => x !== em) : cur.concat([em]);
                    window.MF_SET_NODE_CONTENT(current(), { icons: next.length ? next : null });
                    refresh();
                });
                iconWrap.appendChild(el);
            });
        }

        refresh();
    })();

    // ══════════════ 主题悬浮按钮 + 折叠徽标 ══════════════
    // 悬浮按钮只保留 － 折叠钮（非根主题、有子主题、未折叠时悬停显示）；
    // 折叠后的节点显示数量徽标：圆圈内为子主题总数，圆心正压在边线锚点（与边线相切）。
    (function initNodeTools() {
        const foldBtn = document.getElementById("nt-fold");
        if (!foldBtn) return;
        const badgeLayer = document.getElementById("nt-badges");
        let host = null, hideTimer = null;
        const badges = new Map();   // nodeId → badge element
        const statics = new Map();  // nodeId → 常驻折叠钮（设置项「始终显示展开收起按钮」）

        // 展开收起按钮大小（设置项，默认 18）
        function foldSize() {
            const v = window.MF_S ? +window.MF_S("foldBtnSize") : 18;
            return Math.max(12, Math.min(28, v || 18));
        }
        function applyFoldSize(el) {
            const S = foldSize();
            el.style.width = S + "px";
            el.style.height = S + "px";
            el.style.fontSize = Math.max(9, Math.round(S * 0.6)) + "px";
        }

        function edgeAnchor(node) {
            // 按钮外心（screen 坐标）：圆与节点边框外切、圆心在边线延长线上。
            // R 侧 → 右缘中点右侧；L 侧 → 左缘中点左侧；组织结构 → 底缘中点下方。
            // 折叠钮（－）与折叠徽标共用此位置 —— 折叠/展开视觉位置不变。
            const p = node.getPosition(), s = node.getSize();
            const tl = graph().localToGraph(p.x, p.y);
            const zoom = graph().zoom();
            const w = s.width * zoom, h = s.height * zoom;
            const d = node.getData() || {};
            const R = foldSize() / 2;
            if (doc().mindLayout === "org") return { x: tl.x + w / 2, y: tl.y + h + R };
            const left = d.side === "L" && d.parentId;
            return left ? { x: tl.x - R, y: tl.y + h / 2 } : { x: tl.x + w + R, y: tl.y + h / 2 };
        }

        // ── 折叠徽标 ──
        function placeBadge(node, el) {
            const a = edgeAnchor(node);
            el.style.left = Math.round(a.x) + "px";
            el.style.top = Math.round(a.y) + "px";
        }
        window.MF_REFRESH_FOLD_BADGES = function () {
            if (!badgeLayer) return;
            // ★ 跨模式：折叠钮 / 折叠徽标是脑图独有的 UI，流程图模式下必须整体收起，
            //   否则切到流程图后这些圆形小块会漂浮在流程图元素旁边。
            if (doc().mode !== "mind") {
                badges.forEach(el => el.remove()); badges.clear();
                statics.forEach(el => el.remove()); statics.clear();
                const fb = document.getElementById("nt-fold");
                if (fb) fb.style.display = "none";
                return;
            }
            try { applyFoldSize(foldBtn); } catch (err) { /* ignoring */ }
            // ★ 只为本体可见（未被祖先折叠隐藏）的折叠节点显示徽标，
            //   否则折叠中心主题后，已隐藏的子主题徽标会孤立漂浮。
            const foldedNodes = allMindNodes().filter(n => {
                const d = n.getData() || {};
                return d.folded && !d.foldedHidden;
            });
            const alive = new Set();
            foldedNodes.forEach(n => {
                alive.add(n.id);
                let el = badges.get(n.id);
                if (!el) {
                    el = document.createElement("div");
                    el.className = "nt-badge";
                    el.addEventListener("click", (e) => {
                        e.stopPropagation();
                        window.MF_SELECT_ONLY(n);
                        window.MF_TOGGLE_FOLD();
                    });
                    badgeLayer.appendChild(el);
                    badges.set(n.id, el);
                }
                el.textContent = String(subtreeIds(n.id).length - 1);   // 子主题总数
                el.style.display = "flex";
                el.title = "展开子树 (" + (subtreeIds(n.id).length - 1) + " 个子主题)";
                placeBadge(n, el);
            });
            badges.forEach((el, id) => {
                if (!alive.has(id)) { el.remove(); badges.delete(id); }
            });
            // 当前悬停节点的徽标不与折叠按钮叠显：未折叠节点徽标本就不存在
            refreshStaticFoldButtons();
        };

        // ★ 设置项「始终显示展开收起按钮」：为每个"有子主题且未折叠"的主题常驻一颗 － 钮
        //   （悬停钮只服务单个节点，无法覆盖全图）。关闭该设置时全部移除。
        function refreshStaticFoldButtons() {
            if (!badgeLayer) return;
            const always = !!(window.MF_S && window.MF_S("alwaysShowFold"));
            const rootFoldable = !!(window.MF_S && window.MF_S("rootFoldable"));
            if (!always) {
                statics.forEach(el => el.remove());
                statics.clear();
                return;
            }
            const targets = allMindNodes().filter(n => {
                const d = n.getData() || {};
                if (d.folded || d.foldedHidden) return false;
                if (!d.parentId && !rootFoldable) return false;
                return childrenOf(n.id).some(c => !((c.getData() || {}).foldedHidden));
            });
            const alive = new Set();
            targets.forEach(n => {
                alive.add(n.id);
                let el = statics.get(n.id);
                if (!el) {
                    el = document.createElement("button");
                    el.className = "nt-btn nt-static";
                    el.textContent = "－";
                    el.title = "折叠子树";
                    el.addEventListener("click", (e) => {
                        e.stopPropagation();
                        const cur = nodeById(n.id);
                        if (!cur) return;
                        window.MF_SELECT_ONLY(cur);
                        window.MF_TOGGLE_FOLD();
                    });
                    badgeLayer.appendChild(el);
                    statics.set(n.id, el);
                }
                applyFoldSize(el);
                const a = edgeAnchor(n);
                el.style.left = Math.round(a.x - foldSize() / 2) + "px";
                el.style.top = Math.round(a.y - foldSize() / 2) + "px";
                el.style.display = "flex";
            });
            statics.forEach((el, id) => {
                if (!alive.has(id)) { el.remove(); statics.delete(id); }
            });
        }
        window.MF_REFRESH_STATIC_FOLD = refreshStaticFoldButtons;

        // ── 悬停折叠钮（仅未折叠的非根主题） ──
        function place(node) {
            const d = node.getData() || {};
            const isRoot = !d.parentId;
            const S = foldSize();
            applyFoldSize(foldBtn);
            // 「始终显示展开收起按钮」时由常驻钮接管，悬停钮不再出现
            if (window.MF_S && window.MF_S("alwaysShowFold")) { foldBtn.style.display = "none"; return; }
            if (isRoot && !(window.MF_S && window.MF_S("rootFoldable"))) { foldBtn.style.display = "none"; return; }  // 中心主题默认无按钮
            if (d.folded) { foldBtn.style.display = "none"; return; } // 折叠时由徽标接管
            // 与徽标同一位置：主题外侧、与边线相切（折叠/展开位置不变）
            const a = edgeAnchor(node);
            foldBtn.style.left = Math.round(a.x - S / 2) + "px";
            foldBtn.style.top = Math.round(a.y - S / 2) + "px";
            const kids = childrenOf(node.id).filter(c => !((c.getData() || {}).foldedHidden));
            foldBtn.style.display = kids.length ? "flex" : "none";
            foldBtn.textContent = "－";
            foldBtn.title = "折叠子树 (Space)";
        }
        function show(node) {
            clearTimeout(hideTimer);
            host = node;
            place(node);
        }
        function hideSoon() {
            clearTimeout(hideTimer);
            hideTimer = setTimeout(() => {
                foldBtn.style.display = "none";
                host = null;
            }, 400);
        }
        function hideNow() {
            clearTimeout(hideTimer);
            foldBtn.style.display = "none";
            host = null;
        }
        function keep() { clearTimeout(hideTimer); }

        graph().on("node:mouseenter", ({ node }) => {
            if (doc().mode !== "mind") return;
            const d = node.getData() || {};
            if (d.kind !== "mind") return;
            keep();
            show(node);
        });
        graph().on("node:mouseleave", () => { if (doc().mode === "mind") hideSoon(); });

        // ★ 真实悬停兜底：X6 视图直绑的 mouseenter 在部分宿主里不触发，
        //   而容器级 mouseover/mouseout 是冒泡事件委托，最可靠。
        let hoverCellId = null;
        function cellFromDom(el) {
            const gEl = el && el.closest ? el.closest(".x6-node") : null;
            if (!gEl) return null;
            const id = gEl.getAttribute("data-cell-id");
            if (!id) return null;
            const cell = graph().getCellById(id);
            if (!cell || !cell.isNode || !cell.isNode()) return null;
            const d = cell.getData() || {};
            return d.kind === "mind" ? cell : null;
        }
        const canvasEl = graph().container;
        canvasEl.addEventListener("mouseover", (e) => {
            if (doc().mode !== "mind") return;
            const cell = cellFromDom(e.target);
            if (!cell) return;
            if (cell.id === hoverCellId) { keep(); return; }
            hoverCellId = cell.id;
            keep();
            show(cell);
        });
        canvasEl.addEventListener("mouseout", (e) => {
            if (doc().mode !== "mind") return;
            const gEl = e.target && e.target.closest ? e.target.closest(".x6-node") : null;
            if (!gEl) return;
            const id = gEl.getAttribute("data-cell-id");
            if (id !== hoverCellId) return;
            // 移入折叠按钮本身则不收起
            const rt = e.relatedTarget;
            if (rt && (rt === foldBtn || foldBtn.contains(rt))) { keep(); return; }
            hoverCellId = null;
            hideSoon();
        });

        // ★ 点选即显示（悬停失效时的兜底）
        graph().on("node:click", ({ node }) => {
            if (doc().mode !== "mind") return;
            const d = node.getData() || {};
            if (d.kind !== "mind") return;
            keep();
            show(node);
        });
        graph().on("blank:click", () => {
            if (doc().mode === "mind") { hoverCellId = null; hideSoon(); }
        });

        foldBtn.addEventListener("mouseenter", keep);
        foldBtn.addEventListener("mouseleave", hideSoon);

        foldBtn.addEventListener("click", (e) => {
            e.stopPropagation();
            if (!host) return;
            window.MF_SELECT_ONLY(host);
            window.MF_TOGGLE_FOLD();
            setTimeout(() => { if (host) place(host); }, 80);
        });

        // 平移/缩放期间定时校正位置（轻量，150ms 一次，仅按钮/徽标可见时）
        setInterval(() => {
            try {
                if (host && foldBtn.style.display !== "none") place(host);
                badges.forEach((el, id) => {
                    const n = nodeById(id);
                    if (n && (n.getData() || {}).folded) placeBadge(n, el);
                });
                if (statics.size) {
                    statics.forEach((el, id) => {
                        const n = nodeById(id);
                        if (!n) return;
                        const a = edgeAnchor(n);
                        el.style.left = Math.round(a.x - foldSize() / 2) + "px";
                        el.style.top = Math.round(a.y - foldSize() / 2) + "px";
                    });
                }
                if (window.MF_HAS_EXTRAS && window.MF_HAS_EXTRAS()) window.MF_REFRESH_EXTRAS();
            } catch (err) { /* ignoring */ }
        }, 150);
        // 模式切换/图清空时收起
        const origSetModeTools = window.MF_SET_MODE;
        window.MF_SET_MODE = function (mode, silent) {
            origSetModeTools(mode, silent);
            hideNow();
            badges.forEach(el => el.remove()); badges.clear();
            statics.forEach(el => el.remove()); statics.clear();
        };
    })();
})();
