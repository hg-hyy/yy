// MindFlow - AI 生成链路 + Markdown 互转
// 1) Markdown（标题层级 + 列表缩进 + 围栏块）⇄ 思维导图
// 2) Mermaid flowchart 语法（或结构化 JSON）→ 流程图
// 3) 文档导出（Markdown）/ 大纲导出（供 AI 作为上下文再生成/改写）
//
// ★ MindFlow Markdown 格式（导出与导入共用，保证「导出 → 打开」无损往返）：
//   · 主题层级：`# 根` / `## 二级` … `###### 六级`；超过六级改用 `- `，每深一级缩进 2 空格。
//   · 主题附属内容：**紧跟该主题行**的围栏块
//       ```note  备注          ```code  代码（原样保留换行）
//       ```tag   标签（每行一个）  ```icon  图标（逗号/空格分隔）
//       ```image 图片 URL
//   · 概要：```generalization 块，**挂在被包裹子主题的父主题行后**（= "这个主题的**子主题**的概要"，
//           与主流导图工具的数据模型一致）。正文 = 概要文字；
//           只包裹了**部分**子主题时补一行 `目标: 路径, 路径`（路径写法 = 根/子/孙，重名用 `#2`）。
//           包裹全部子主题时不写 `目标:` —— 位置本身已经说明一切，多写一行会被别的工具当成概要正文
//           （用户现象：概要点里出现「三条用例 目标: 登录功能测试/正常用例, …」）。
//   · 关联线：```associativeLine 块，**挂在起点主题行后**（同样对齐外部工具的数据模型：
//           关联线挂在起点节点上），每行 `目标路径`（可带 ` : 标签`）。
//           文档末尾仍会额外输出一份 ```links 清单（`起点 -> 终点`）作为兼容，导入时按
//           「起点|终点」去重，不会重复建线。
//   其它围栏块（```json / ```mermaid …）一律**整块忽略**，绝不把块内文字当成主题
//   —— 这是「概要/备注变成节点、后面所有层级跟着错位」的根因。
//
// ★ 兼容 mind-map（simple-mind-map / 思绪）导出的 .md：
//   · 概要在它那边写成「主题行后的 `[概要文字]`」（可多个）→ 导入时剥掉，还原成**该主题自身**的概要；
//     导出**不写**这个后缀（写了会被它当成主题文字的一部分，反而更糟）。
//   · 备注在它那边是「主题行下面的一段**裸文本**」→ 整篇带 `#` 时按备注落回上一个主题。
//   · 它的 .md **不承载关联线**（其 markdown 格式本身没有这个概念），只能靠 .smm/JSON 互通。
//   双向测试：`node src/MindModule/tools/verify-mindmap-bridge.mjs`（直接跑 mind-map 源码原文）。
(function () {
    "use strict";

    const F3 = "```";

    function graph() { return window.graph; }
    function textOf(cell) { return ((cell && cell.getData ? cell.getData() : {}) || {}).text || ""; }

    // ══════════════ 文本清洗 / 路径工具 ══════════════
    function cleanText(s) {
        let t = String(s == null ? "" : s);
        t = t.replace(/!\[([^\]]*)\]\([^)]*\)/g, "$1");        // 图片 → 文字
        t = t.replace(/\[([^\]]*)\]\([^)]*\)/g, "$1");         // 链接 → 文字
        t = t.replace(/^\s*\[[ xX]\]\s*/, "");                 // 任务框
        t = t.replace(/\*\*(.+?)\*\*/g, "$1")                  // 加粗
             .replace(/^\*\*(.+?)\*\*[:：]?\s*/, "$1: ")
             .replace(/[*_`]/g, "");
        return t.trim();
    }
    // 路径段转义：`/` 是分隔符，用 `\/` 转义
    function escSeg(t) { return String(t == null ? "" : t).replace(/\\/g, "\\\\").replace(/\//g, "\\/"); }
    function splitPath(p) {
        const out = [];
        let buf = "";
        const s = String(p == null ? "" : p);
        for (let i = 0; i < s.length; i++) {
            const ch = s[i];
            if (ch === "\\" && i + 1 < s.length) { buf += s[++i]; continue; }
            if (ch === "/") { out.push(buf); buf = ""; continue; }
            buf += ch;
        }
        out.push(buf);
        return out.map(x => x.trim()).filter(x => x !== "");
    }
    function splitSeg(seg) {
        const m = String(seg == null ? "" : seg).match(/^(.*?)(?:#(\d+))?$/);
        return { text: (m && m[1] != null ? m[1] : String(seg || "")).trim(), index: m && m[2] ? +m[2] : 1 };
    }
    function fence(lang, body) {
        return [F3 + lang].concat((body || []).map(l => String(l))).concat([F3]);
    }
    // mind-map(simple-mind-map) 的概要在它的 Markdown 里写成「主题行后的 [概要文字]」（可多个）。
    //   它的数据模型：`[文字]` 挂在哪个主题行上，就是**那个主题自身**的概要
    //   （`toMarkdown.js` 把 `node.data.generalization` 写成 ` [text]`；
    //    无 range 时 `getNodeGeneralizationRenderBoundaries` 画在**节点自己**旁边）。
    //   ⇒ 这里剥掉行尾的 `[...]`，交给 applyDocExtras 按「包住宿主主题自己」还原。
    function splitMindMapSummary(text) {
        const sums = [];
        let t = String(text == null ? "" : text).trim();
        let m;
        while ((m = t.match(/^(.*?)\s*\[([^\[\]]*)\]\s*$/))) {
            if (m[2].trim()) sums.unshift(m[2].trim());
            if (!m[1].trim()) break;
            t = m[1].trim();
        }
        return { text: t, summaries: sums };
    }

    // ══════════════ Markdown → 文档（树 + 附属内容 + 概要 + 关联线） ══════════════
    const FENCE_RE = /^\s*(?:```|~~~)\s*([A-Za-z_\-]*)\s*$/;
    const FENCE_CLOSE_RE = /^\s*(?:```|~~~)\s*$/;
    const KIND_ALIAS = {
        generalization: "summary", "概要": "summary",
        note: "note", notes: "note", "备注": "note",
        code: "code", "代码": "code",
        tag: "tags", tags: "tags", "标签": "tags",
        icon: "icons", icons: "icons", "图标": "icons",
        image: "image", img: "image", "图片": "image",
        // 关联线：文档级 ```links（`A -> B : 标签`）与节点级 ```associativeLine（每行一个目标）
        // 走同一个解析分支 —— 有 `->` 就按"起点 -> 终点"读，没有就以围栏前面的主题为起点。
        link: "links", links: "links", "关联": "links", "关联线": "links",
        "associative-line": "links", associativeline: "links", associative: "links",
        assoc: "links", relation: "links", relations: "links", "关系线": "links"
    };

    function parseMarkdownDoc(markdown) {
        let lines = String(markdown == null ? "" : markdown).replace(/\r\n?/g, "\n").split("\n");
        lines = unwrapOuterFence(lines);
        const entries = [];
        const links = [];
        let cur = null, headingLevel = 0, fenceOpen = null;
        // 整篇是否「以标题为主」：mind-map 导出的 .md 每个主题都带 heading，
        // 纯文本大纲则一个 # 都没有 —— 用它区分「裸段落 = 备注」还是「裸段落 = 主题」。
        const headingBased = lines.some(l => /^\s*#{1,6}\s+\S/.test(l));

        const makeEntry = (level, text) => {
            const e = { level: Math.max(1, level | 0), text: text, meta: {}, summaries: [], __node: null };
            entries.push(e);
            cur = e;
            return e;
        };

        const flush = (f) => {
            const owner = f.owner, body = f.body, kind = f.kind;
            if (kind === "skip") return;                       // 未知围栏整块丢弃
            if (kind === "links") {
                body.forEach(l => {
                    const line = String(l).trim();
                    if (!line) return;
                    const m = line.match(/^(.*?)\s*(?:-->|->|→|—>|=>)\s*(.+)$/);
                    if (m) {
                        let to = m[2].trim(), label = null;
                        const lm = to.match(/^(.*?)\s+:\s+(.+)$/);
                        if (lm) { to = lm[1].trim(); label = lm[2].trim(); }
                        if (m[1].trim() && to) links.push({ from: m[1].trim(), to: to, label: label });
                        return;
                    }
                    // ★ 节点级写法（```associativeLine 挂在起点主题行后）：起点就是围栏前面的那个主题
                    let to = line, label = null;
                    const lm = to.match(/^(.*?)\s+:\s+(.+)$/);
                    if (lm) { to = lm[1].trim(); label = lm[2].trim(); }
                    if (f.owner && to) links.push({ owner: f.owner, to: to, label: label });
                });
                return;
            }
            if (!owner) return;                                // 没有宿主主题 → 丢弃
            if (kind === "summary") {
                const targets = [];
                const texts = [];
                body.forEach(l => {
                    const line = String(l);
                    // ① 标准写法：独占一行的 `目标: a, b`
                    const head = line.match(/^\s*(?:目标|targets?)\s*[:：]\s*(.+)$/i);
                    if (head) {
                        head[1].split(/[,，、;；]/).forEach(x => { if (x.trim()) targets.push(x.trim()); });
                        return;
                    }
                    // ② 容错：`概要文字 目标: a, b` 被拍平成**同一行**时也要能拆开。
                    //    不拆的话，`目标:` 会混进概要正文、targets 为空 → 概要会错误地包住全部子主题，
                    //    现象就是「概要点里出现 只覆盖正常用例 目标: 登录功能测试/正常用例」+ 覆盖范围变大。
                    const inline = line.match(/^(.*?)\s+(?:目标|targets?)\s*[:：]\s*(.+)$/i);
                    if (inline) {
                        if (inline[1].trim()) texts.push(inline[1].trim());
                        inline[2].split(/[,，、;；]/).forEach(x => { if (x.trim()) targets.push(x.trim()); });
                        return;
                    }
                    if (line.trim()) texts.push(line.trim());
                });
                owner.summaries.push({ text: cleanText(texts[0]) || "概要", targets: targets });
                return;
            }
            if (kind === "note") {
                const t = body.map(l => cleanText(l)).filter(Boolean).join("\n");
                if (t) owner.meta.note = owner.meta.note ? owner.meta.note + "\n" + t : t;
                return;
            }
            if (kind === "code") {
                const t = body.join("\n").replace(/\s+$/, "");
                if (t.trim()) owner.meta.code = t;
                return;
            }
            if (kind === "tags") {
                const tags = [];
                body.forEach(l => String(l).split(/[,，、;；]/).forEach(x => {
                    const t = cleanText(x);
                    if (t) tags.push(t);
                }));
                if (tags.length) owner.meta.tags = tags;
                return;
            }
            if (kind === "icons") {
                const icons = [];
                body.forEach(l => String(l).split(/[,，、;；\s]+/).forEach(x => { if (x.trim()) icons.push(x.trim()); }));
                if (icons.length) owner.meta.icons = icons;
                return;
            }
            if (kind === "image") {
                const url = (body.find(l => l.trim()) || "").trim()
                    .replace(/^!\[[^\]]*\]\(/, "").replace(/\)$/, "");
                if (url) owner.meta.image = { url: url };
                return;
            }
        };

        for (let i = 0; i < lines.length; i++) {
            const raw = lines[i];
            const line = raw.replace(/\t/g, "  ");

            if (fenceOpen) {
                if (FENCE_CLOSE_RE.test(line)) { flush(fenceOpen); fenceOpen = null; continue; }
                fenceOpen.body.push(raw);
                continue;
            }
            const fm = line.match(FENCE_RE);
            if (fm) {
                const key = (fm[1] || "").trim();
                const kind = key ? (KIND_ALIAS[key.toLowerCase()] || KIND_ALIAS[key] || "skip") : "skip";
                fenceOpen = { kind: kind, body: [], owner: cur };
                continue;
            }

            if (!line.trim()) continue;
            if (/^\s*([-*_]\s*){3,}$/.test(line)) continue;        // 分隔线
            if (/^\s*<!--/.test(line)) continue;                   // 注释
            if (/^\s*>/.test(line)) {                              // 引用行 = 备注
                if (cur) {
                    const t = cleanText(line.replace(/^\s*>\s?/, ""));
                    if (t) cur.meta.note = cur.meta.note ? cur.meta.note + "\n" + t : t;
                }
                continue;
            }
            if (/^\s*\|/.test(line)) continue;                     // 表格行忽略

            const h = line.match(/^(#{1,6})\s+(.*)$/);
            if (h) {
                headingLevel = h[1].length;
                const sp = splitMindMapSummary(cleanText(h[2]));
                if (sp.text) {
                    const e = makeEntry(headingLevel, sp.text);
                    // mind-map 的 `[概要]` 后缀 = 该主题自身的概要（self）
                    sp.summaries.forEach(s => e.summaries.push({ text: s, targets: [], self: true }));
                }
                continue;
            }
            const li = line.match(/^(\s*)(?:[-*+]|\d+[.、)])\s+(.*)$/);
            if (li) {
                const units = Math.floor(li[1].length / 2);
                const sp = splitMindMapSummary(cleanText(li[2]));
                if (sp.text) {
                    const e = makeEntry((headingLevel || 0) + 1 + units, sp.text);
                    sp.summaries.forEach(s => e.summaries.push({ text: s, targets: [], self: true }));
                }
                continue;
            }
            const plain = cleanText(line);
            if (!plain) continue;
            // ★ mind-map 的**备注**就是「主题行下面的一段裸文本」（它的 toMarkdown 直接写段落）。
            //   整篇以标题为主（有 `#`）时，裸段落按备注落回上一个主题；否则 mind-map 导出的文件里
            //   备注会白白多出一个主题（双向测试抓到的 bug）。
            //   一篇**没有任何标题**的纯文本大纲仍然按「下一级主题」处理，保持旧行为。
            if (headingBased && cur) {
                cur.meta.note = cur.meta.note ? cur.meta.note + "\n" + plain : plain;
                continue;
            }
            makeEntry((headingLevel || 0) + 1, plain);  // 普通文本 = 当前标题的下级
        }
        if (fenceOpen) flush(fenceOpen);      // 未闭合的围栏：按已收集内容处理

        return { entries: entries, tree: linesToTree(entries), links: links };
    }
    // AI 常把整篇大纲包在 ```markdown / ``` 围栏里 —— 先剥掉最外层
    function unwrapOuterFence(lines) {
        let a = 0;
        while (a < lines.length && !lines[a].trim()) a++;
        if (a >= lines.length || !FENCE_RE.test(lines[a])) return lines;
        let b = lines.length - 1;
        while (b > a && !lines[b].trim()) b--;
        if (b <= a || !FENCE_CLOSE_RE.test(lines[b])) return lines;
        const inner = lines.slice(a + 1, b);
        // 只有内层确实是「大纲」（有标题或列表）时才剥，避免把代码块正文当文档
        if (!inner.some(l => /^\s*#{1,6}\s+\S/.test(l) || /^\s*(?:[-*+]|\d+[.、)])\s+\S/.test(l))) return lines;
        return inner;
    }

    function linesToTree(entries) {
        const root = { text: "", children: [], meta: {}, summaries: [], level: 0, __node: null };
        const stack = [{ node: root, level: 0 }];
        for (const item of entries) {
            const entry = {
                text: item.text, children: [], level: item.level,
                meta: item.meta || {}, summaries: item.summaries || [], __node: null
            };
            while (stack.length > 1 && stack[stack.length - 1].level >= item.level) stack.pop();
            stack[stack.length - 1].node.children.push(entry);
            stack.push({ node: entry, level: item.level });
        }
        return root;
    }
    window.MF_PARSE_MARKDOWN = parseMarkdownDoc;

    // ══════════════ 路径 ⇄ 主题（概要 / 关联线定位用） ══════════════
    function segOf(node) {
        const d = node.getData() || {};
        const sibs = d.parentId && window.MF_CHILDREN_OF ? window.MF_CHILDREN_OF(d.parentId) : [];
        const same = sibs.filter(k => textOf(k) === (d.text || ""));
        const idx = same.findIndex(k => k.id === node.id) + 1;
        const base = escSeg(d.text || "");
        return same.length > 1 && idx > 0 ? base + "#" + idx : base;
    }
    function nodePath(node) {
        const segs = [];
        let c = node, guard = 0;
        while (c && guard++ < 60) {
            segs.unshift(segOf(c));
            const d = c.getData() || {};
            if (!d.parentId) break;
            c = window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(d.parentId) : null;
        }
        return segs.join("/");
    }
    function resolveNodePath(path) {
        const segs = splitPath(path);
        if (!segs.length) return null;
        const root = window.MF_ROOT_NODE ? window.MF_ROOT_NODE() : null;
        if (!root) return null;
        let node = root, i = 0;
        if (splitSeg(segs[0]).text === textOf(root)) i = 1;
        for (; i < segs.length; i++) {
            const sg = splitSeg(segs[i]);
            const kids = window.MF_CHILDREN_OF ? window.MF_CHILDREN_OF(node.id) : [];
            const same = kids.filter(k => textOf(k) === sg.text);
            node = same[sg.index - 1] || null;
            if (!node) break;
        }
        if (node) return node;
        // 兜底：单段路径按主题文字全局找（外部手写的 ```` ```links ```` 常只写主题名）
        if (segs.length === 1) {
            const t = splitSeg(segs[0]).text;
            const hit = graph().getNodes().filter(n => (n.getData() || {}).kind === "mind" && textOf(n) === t);
            return hit[0] || null;
        }
        return null;
    }
    window.MF_NODE_PATH = nodePath;
    window.MF_RESOLVE_PATH = resolveNodePath;

    // ══════════════ 树 → Markdown（导出；与上面的解析规则一一对应） ══════════════
    const IND = "  ";
    // 主题的附属围栏块：返回**块数组**（每块 = 若干行），由调用方决定排版
    function metaFences(d) {
        const out = [];
        if (d.note) out.push(fence("note", String(d.note).split("\n")));
        if (d.code) out.push(fence("code", String(d.code).split("\n")));
        if (d.tags && d.tags.length) out.push(fence("tag", d.tags));
        if (d.icons && d.icons.length) out.push(fence("icon", [d.icons.join(" ")]));
        if (d.image && d.image.url) out.push(fence("image", [d.image.url]));
        return out;
    }
    function buildMindMarkdown() {
        const g = graph();
        const root = window.MF_ROOT_NODE ? window.MF_ROOT_NODE() : null;
        if (!root) return "# 思维导图\n";
        const kids = (id) => (window.MF_CHILDREN_OF ? window.MF_CHILDREN_OF(id) : []);

        // 概要：★ 挂到**被包裹主题的父主题**行后 —— 概要在数据模型上是"某个节点的**子节点**的概要"，
        //   只有挂到父节点上，别的工具才会把括号画在**全部子主题之后**（第 20 轮用户反馈：
        //   挂到第一个被包裹主题上时，括号只圈住那一个分支，概要点看起来"位置不对"）。
        const order = new Map();
        let seq = 0;
        const idx = (n) => { order.set(n.id, seq++); };
        (function walkIdx(n) { idx(n); kids(n.id).forEach(walkIdx); })(root);

        const byAnchor = {};
        g.getNodes().filter(n => (n.getData() || {}).kind === "mind-summary").forEach(s => {
            const d = s.getData() || {};
            const wraps = (d.wrapIds || []).map(id => window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(id) : null)
                .filter(n => n && n.getData && (n.getData() || {}).kind === "mind");
            if (!wraps.length) return;
            wraps.sort((a, b) => (order.has(a.id) ? order.get(a.id) : 1e9) - (order.has(b.id) ? order.get(b.id) : 1e9));
            const pid = (wraps[0].getData() || {}).parentId || null;
            const parent = pid && window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(pid) : null;
            const anchor = parent || wraps[0];
            // 包裹集合 == 父主题的全部子主题时，位置已说明一切 → 不写 `目标:` 行（那一行会被
            // 别的工具当成概要正文，正是"概要点里混进 目标: 登录功能测试/正常用例…"的来源）
            const sibs = kids(anchor.id).map(k => k.id);
            const wrapIds = wraps.map(w => w.id);
            const wrapsAll = !!parent && sibs.length === wrapIds.length &&
                sibs.every((id, i) => id === wrapIds[i]);
            (byAnchor[anchor.id] = byAnchor[anchor.id] || []).push({
                text: d.text || "概要",
                paths: wrapsAll ? null : wraps.map(nodePath)
            });
        });

        // 关联线：★ 挂在**起点主题**行后（外部工具把关联线存在起点节点上）
        const byLinkFrom = {};
        g.getEdges().filter(e => (e.getData() || {}).kind === "mind-link").forEach(e => {
            const a = window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(e.getSourceCellId()) : null;
            const b = window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(e.getTargetCellId()) : null;
            if (!a || !b) return;
            (byLinkFrom[a.id] = byLinkFrom[a.id] || []).push({ to: nodePath(b), label: linkLabel(e) });
        });

        const blocks = [];
        const walk = (node, depth) => {
            const d = node.getData() || {};
            const head = depth <= 6 ? new Array(depth + 1).join("#") + " " + (d.text || "")
                                    : IND.repeat(depth - 7) + "- " + (d.text || "");
            // 概要块：挂在父主题行后；正文 = 概要文字（包裹部分子主题时补 `目标:` 路径）
            const sums = (byAnchor[node.id] || []).map(it => {
                const body = [it.text];
                if (it.paths) body.push("目标: " + it.paths.join(", "));
                return fence("generalization", body);
            });
            // 关联线块：挂在起点主题行后，每行一个目标（可带 ` : 标签`）
            const assoc = (byLinkFrom[node.id] || []).map(it =>
                fence("associativeLine", [it.to + (it.label ? " : " + it.label : "")]));
            // ★ 每个围栏块前留一个空行 —— 直接贴在标题下一行渲染也没问题，但读起来太挤
            let blk = [head];
            metaFences(d).concat(sums).concat(assoc).forEach(g => { blk = blk.concat([""], g); });
            blocks.push(blk);
            kids(node.id).forEach(k => walk(k, depth + 1));
        };
        walk(root, 1);

        // 兼容清单：仍在文末保留一份 `links`（老格式 / 只认 links 的解析器）
        const linkLines = g.getEdges().filter(e => (e.getData() || {}).kind === "mind-link").map(e => {
            const a = window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(e.getSourceCellId()) : null;
            const b = window.MF_NODE_BY_ID ? window.MF_NODE_BY_ID(e.getTargetCellId()) : null;
            if (!a || !b) return null;
            const lab = linkLabel(e);
            return nodePath(a) + " -> " + nodePath(b) + (lab ? " : " + lab : "");
        }).filter(Boolean);
        if (linkLines.length) blocks.push(fence("links", linkLines));

        return blocks.map(b => b.join("\n")).join("\n\n") + "\n";
    }
    function linkLabel(e) {
        try {
            const l = e.getLabelAt(0);
            return l ? (((l.attrs || {}).text || {}).text || "") : "";
        } catch (err) { return ""; }
    }
    // 流程图 → mermaid（可被 aiBuildFlowchart 原样读回，自动重排）
    function buildFlowMermaid() {
        const g = graph();
        const nodes = g.getNodes().filter(n => (n.getData() || {}).kind === "flow");
        const edges = g.getEdges().filter(e => (e.getData() || {}).kind === "flow-edge");
        const clean = (s) => String(s == null ? "" : s).replace(/[\[\]{}()|<>]/g, " ").trim();
        const SH = {
            terminator: (t) => "([" + t + "])",
            process: (t) => "[" + t + "]",
            decision: (t) => "{" + t + "}",
            data: (t) => "[/" + t + "/]",
            circle: (t) => "((" + t + "))",
            note: (t) => "[" + t + "]"
        };
        const idOf = {};
        nodes.forEach((n, i) => { idOf[n.id] = "N" + (i + 1); });
        const out = ["flowchart TD"];
        nodes.forEach(n => {
            const d = n.getData() || {};
            out.push("  " + idOf[n.id] + (SH[d.shape] || SH.process)(clean(d.text)));
        });
        edges.forEach(e => {
            const s = idOf[e.getSourceCellId()], t = idOf[e.getTargetCellId()];
            if (!s || !t) return;
            const lab = e.getLabelAt(0) ? (((e.getLabelAt(0).attrs || {}).text || {}).text || "") : "";
            out.push("  " + s + " -->" + (lab ? "|" + clean(lab) + "|" : "") + " " + t);
        });
        return F3 + "mermaid\n" + out.join("\n") + "\n" + F3 + "\n";
    }
    window.MF_BUILD_MARKDOWN = function () {
        return (window.MF_DOC || {}).mode === "flow" ? buildFlowMermaid() : buildMindMarkdown();
    };

    // ══════════════ 把解析结果落到画布（内容 / 概要 / 关联线） ══════════════
    function applyDocExtras(tree, parsed) {
        const res = { summaries: 0, links: 0 };
        // 该树节点对应的画布主题的**全部子主题** id（概要在没有 `目标:` 行时按这个范围理解）
        const childIdsOf = (n) => {
            if (!n || !n.__node || !window.MF_CHILDREN_OF) return [];
            return window.MF_CHILDREN_OF(n.__node.id).map(k => k.id);
        };
        const walk = (n, deep) => {
            if (!n || deep > 60) return;
            (n.summaries || []).forEach(s => {
                let ids = [];
                if (s.self) {
                    // mind-map 的 `[概要]` 后缀 = 该主题**自身**的概要（包住它自己）
                    if (n.__node) ids = [n.__node.id];
                } else if (s.targets && s.targets.length) {
                    s.targets.forEach(p => {
                        const c = resolveNodePath(p);
                        if (c && ids.indexOf(c.id) < 0) ids.push(c.id);
                    });
                    // ★ 显式写了 `目标:` 却一个都定位不到时，**绝不**退化成"包住全部子主题" ——
                    //   那正是用户看到的"概要覆盖不正确"（本该只圈一部分，结果圈了全部）。
                    if (!ids.length && n.__node) {
                        ids = [n.__node.id];
                        window.MF_STATUS("概要「" + (s.text || "") + "」的目标路径定位不到，已退化为包住宿主主题");
                    }
                } else {
                    // 没有 `目标:` 行 = 概要在"该主题行后"，按外部工具语义 = 该主题**所有子主题**的概要
                    ids = childIdsOf(n);
                    if (!ids.length && n.__node) ids = [n.__node.id];   // 叶子主题兜底：包住它自己
                }
                if (!ids.length) return;
                if (window.MF_ADD_SUMMARY_FOR && window.MF_ADD_SUMMARY_FOR(ids, s.text)) res.summaries++;
            });
            (n.children || []).forEach(k => walk(k, deep + 1));
        };
        walk(tree, 0);
        // 起点|终点 去重：导出会同时写节点级 ```associativeLine 与文末 ```links 兼容清单
        const seen = {};
        (parsed.links || []).forEach(l => {
            const a = l.owner ? (l.owner.__node || null) : resolveNodePath(l.from);
            const b = resolveNodePath(l.to);
            if (!a || !b || a.id === b.id) return;
            const key = a.id + "|" + b.id;
            if (seen[key]) return;
            seen[key] = 1;
            if (window.MF_ADD_LINK_FOR && window.MF_ADD_LINK_FOR(a.id, b.id, l.label)) res.links++;
        });
        if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
        if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
        return res;
    }

    // ══════════════ AI 生成 / 打开 Markdown → 思维导图 ══════════════
    window.aiBuildMindMap = function (markdown, title) {
        // 「打开 .md」也可能拿到流程图导出的 mermaid 文档 —— 自动转交流程图解析，
        // 这样「导出 Markdown → 打开」对两种模式都成立。
        const src = String(markdown == null ? "" : markdown);
        if (window.aiBuildFlowchart &&
            /(?:^|\n)\s*(?:```mermaid|(?:graph|flowchart)\s+(?:TB|TD|BT|LR|RL))/i.test(src)) {
            return window.aiBuildFlowchart(src, title);
        }
        const parsed = parseMarkdownDoc(src);
        if (!parsed.entries.length) {
            window.MF_STATUS("未解析到可用的 Markdown 大纲");
            return { ok: false, error: "empty outline" };
        }
        let tree = parsed.tree;
        // 只有一个根主题（`# 根` / 首行就是列表项）时直接当根，避免多套一层壳
        if (!tree.text && tree.children.length === 1) tree = tree.children[0];
        tree.text = tree.text || title || (parsed.entries[0] || {}).text || "中心主题";
        window.MF_SET_MODE("mind", true);
        window.MF_PUSH_UNDO();          // ★ 先存快照：导入/生成之后才可撤销
        window.MF_BUILD_MIND_TREE(title || "思维导图", tree);
        const extras = applyDocExtras(tree, parsed);
        window.MF_SCHEDULE_SAVE();
        window.MF_STATUS("已解析 " + parsed.entries.length + " 个主题" +
            (extras.summaries ? " + " + extras.summaries + " 个概要" : "") +
            (extras.links ? " + " + extras.links + " 条关联线" : ""));
        return {
            ok: true,
            nodes: graph().getNodes().filter(c => (c.getData() || {}).kind === "mind").length,
            summaries: extras.summaries,
            links: extras.links
        };
    };

    // ══════════════ Mermaid flowchart 解析 ══════════════
    // 支持: graph TD / flowchart LR；A[文字] A(文字) A((A)) A{文字} A[/文字/]
    //       A --> B, A -->|否| B, A --- B, 链式 A --> B --> C；忽略 subgraph/classDef/style
    function parseMermaid(text) {
        const lines = String(text || "").split(/\r?\n/);
        const nodeDefs = {};        // id → {shape, text}
        const edgeDefs = [];        // {from, to, label}
        let started = false;

        // 注意：这些正则匹配的是已剥掉节点 id 的剩余部分（如 "([开始])"、"[处理]"、"{判断?}"）
        const SHAPE_MAP = [
            { re: /^\(\(\s*(.*?)\s*\)\)$/, shape: "circle" },        // ((连接点))
            { re: /^\(\[\s*(.*?)\s*\]\)$/, shape: "terminator" },    // 胶囊 ([开始])
            { re: /^\[\s*\/\s*(.*?)\s*\/\s*\]$/, shape: "data" },    // [/输入输出/]
            { re: /^\{\{\s*(.*?)\s*\}\}$/, shape: "data" },          // {{六边形}}
            { re: /^\[\s*\(\s*(.*?)\s*\)\s*\]$/, shape: "data" },    // [(数据库)]
            { re: /^\{\s*(.*?)\s*\}$/, shape: "decision" },          // {判断}
            { re: /^\(\s*(.*?)\s*\)$/, shape: "terminator" },        // (起止)
            { re: /^\[\s*(.*?)\s*\]$/, shape: "process" }            // [处理]
        ];

        function defNode(rawId) {
            const m = rawId.match(/^\s*([\w-]+)\s*(.*)$/);
            if (!m) return null;
            const id = m[1], rest = (m[2] || "").trim();
            if (rest) {
                for (const sm of SHAPE_MAP) {
                    const mm = rest.match(sm.re);
                    if (mm) { nodeDefs[id] = { shape: sm.shape, text: mm[1] }; return id; }
                }
                nodeDefs[id] = { shape: "process", text: rest };
            } else if (!nodeDefs[id]) {
                nodeDefs[id] = { shape: "process", text: id };
            }
            return id;
        }

        for (const line0 of lines) {
            const line = line0.trim();
            if (!line) continue;
            if (!started) {
                if (/^(graph|flowchart)\s+(TB|TD|BT|LR|RL)/i.test(line)) started = true;
                continue;
            }
            if (/^(subgraph|end\s*$|classDef|class\s|style\s|click\s|linkStyle)/i.test(line)) continue;
            if (/^%%/.test(line)) continue;

            // 拆分链式 A --> B --> C
            const chain = line.split(/\s*-->\s*|\s*---\s*|\s*-\.->\s*|\s*==>\s*/);
            if (chain.length >= 2) {
                let prev = null;
                for (const seg of chain) {
                    // 处理标签 |xxx|
                    const lab = seg.match(/^\s*\|\s*(.*?)\s*\|\s*(.*)$/);
                    let label = null, body = seg;
                    if (lab) { label = lab[1]; body = lab[2]; }
                    const id = defNode(body);
                    if (!id) continue;
                    if (prev !== null) edgeDefs.push({ from: prev, to: id, label: label });
                    prev = id;
                }
            } else {
                defNode(line);
            }
        }
        if (!started || !Object.keys(nodeDefs).length) return null;
        return {
            nodes: Object.entries(nodeDefs).map(([id, d]) => ({ id: id, shape: d.shape, text: d.text })),
            edges: edgeDefs
        };
    }
    window.MF_PARSE_MERMAID = parseMermaid;

    // ══════════════ AI 生成流程图 ══════════════
    window.aiBuildFlowchart = function (text, title) {
        let spec = null;
        const raw = String(text || "").trim();
        // 1) 结构化 JSON：{nodes:[{id,shape,text}], edges:[{from,to,label}]}
        if (raw.startsWith("{")) {
            try {
                const j = JSON.parse(raw);
                if (j && Array.isArray(j.nodes) && j.nodes.length) spec = j;
            } catch (e) { /* fallthrough */ }
        }
        // 2) 从代码块/全文里提取 mermaid
        if (!spec) {
            const m = raw.match(/```(?:mermaid)?\s*([\s\S]*?)```/i);
            const src = m ? m[1] : raw;
            spec = parseMermaid(src);
        }
        if (!spec || !spec.nodes || !spec.nodes.length) {
            window.MF_STATUS("未解析到流程图（支持 mermaid flowchart 语法或结构化 JSON）");
            return { ok: false, error: "unparseable" };
        }
        // 兜底：AI 可能直接给了普通文本节点链，shape 归一
        spec.nodes.forEach(n => { if (!window.MF_FLOW_SHAPES[n.shape]) n.shape = "process"; });
        window.MF_SET_MODE("flow", true);
        window.MF_BUILD_FLOW_SPEC(title || "流程图", spec);
        window.MF_PUSH_UNDO();
        window.MF_SCHEDULE_SAVE();
        return { ok: true, nodes: spec.nodes.length, edges: (spec.edges || []).length };
    };

    // ══════════════ 大纲导出（作为 AI 上下文） ══════════════
    window.exportOutline = function () {
        const g = window.graph;
        // ★ 只走主题（kind === "mind"）—— 概要（mind-summary）不是主题，混进大纲会
        //   在大纲里多出一行、也会让 AI 把它当成一个业务节点。（第 19 轮修）
        const nodes = g.getNodes().filter(n => (n.getData() || {}).kind === "mind");
        if (!nodes.length) return "";
        if (window.MF_DOC.mode === "mind") {
            const byParent = {};
            nodes.forEach(n => {
                const d = n.getData();
                (byParent[d.parentId || ""] = byParent[d.parentId || ""] || []).push(n);
            });
            const walk = (id, depth, out) => {
                (byParent[id] || []).forEach(n => {
                    out.push("  ".repeat(depth) + "- " + (n.getData().text || ""));
                    walk(n.id, depth + 1, out);
                });
            };
            const out = [];
            walk("", 0, out);
            return out.join("\n");
        }
        // 流程图：节点清单 + 连线
        const edges = g.getEdges().filter(e => (e.getData() || {}).kind === "flow-edge");
        const lines = nodes.map(n => "- [" + (n.getData().shape || "process") + "] " + (n.getData().text || ""));
        edges.forEach(e => {
            const s = e.getSourceCell(), t = e.getTargetCell();
            if (s && t) {
                const lab = e.getLabelAt(0) ? (e.getLabelAt(0).attrs.text.text || "") : "";
                lines.push(s.getData().text + " --> " + (lab ? "|" + lab + "| " : "") + t.getData().text);
            }
        });
        return lines.join("\n");
    };

    // ══════════════ AI 生成对话框（输入提示词 → 生成） ══════════════
    // 交互：Ribbon「✨ AI 生成」打开；选目标模式（默认当前模式）、写提示词（可点示例填充）、
    //       可选"附带当前图内容作参考"；生成后交给宿主（MindFlowViewModel）调 Agent 通道。
    (function initAiDialog() {
        const $id = (i) => document.getElementById(i);
        const mask = $id("ai-mask"), promptEl = $id("ai-prompt");
        if (!mask || !promptEl) return;

        const PRESETS = [
            "为「登录功能」设计测试用例思维导图，覆盖正常、异常、边界与安全场景",
            "输出「接口测试」要点大纲：鉴权、参数校验、幂等、并发、异常码",
            "把性能测试方案拆成思维导图：目标、场景、指标、监控、瓶颈定位",
            "画「缺陷处理流程」流程图：新建 → 分派 → 修复 → 验证 → 关闭",
            "画「测试用例评审流程」流程图，含不通过回退分支"
        ];
        const presetsEl = $id("ai-presets");
        if (presetsEl) {
            PRESETS.forEach(p => {
                const b = document.createElement("button");
                b.className = "ai-chip";
                b.type = "button";
                b.textContent = p.length > 22 ? p.slice(0, 22) + "…" : p;
                b.title = p;
                b.addEventListener("click", () => {
                    promptEl.value = p;
                    promptEl.focus();
                });
                presetsEl.appendChild(b);
            });
        }

        function setMode(m) {
            const list = mask.querySelectorAll('input[name="ai-mode"]');
            Array.prototype.forEach.call(list, r => { r.checked = r.value === m; });
        }
        function currentMode() {
            const hit = mask.querySelector('input[name="ai-mode"]:checked');
            return hit ? hit.value : "mind";
        }

        window.MF_OPEN_AI_DIALOG = function () {
            setMode(window.MF_DOC && window.MF_DOC.mode === "flow" ? "flow" : "mind");
            mask.style.display = "flex";
            setTimeout(() => promptEl.focus(), 0);
        };
        window.MF_CLOSE_AI_DIALOG = function () { mask.style.display = "none"; };

        function generate() {
            const text = promptEl.value.trim();
            if (!text) {
                if (window.MF_STATUS) window.MF_STATUS("请先输入提示词");
                promptEl.focus();
                return;
            }
            const mode = currentMode();
            const useOutline = !!($id("ai-use-outline") && $id("ai-use-outline").checked);
            mask.style.display = "none";
            const r = window.MF_SEND_AI ? window.MF_SEND_AI(mode, text, useOutline)
                : { mode: mode, note: text, hasOutline: useOutline };
            if (window.MF_STATUS) {
                window.MF_STATUS("AI 正在生成" + (mode === "flow" ? "流程图" : "思维导图") + "…");
            }
            return r;
        }
        window.MF_AI_GENERATE = generate;

        $id("ai-ok").addEventListener("click", generate);
        $id("ai-cancel").addEventListener("click", () => window.MF_CLOSE_AI_DIALOG());
        $id("ai-x").addEventListener("click", () => window.MF_CLOSE_AI_DIALOG());
        mask.addEventListener("mousedown", (e) => { if (e.target === mask) window.MF_CLOSE_AI_DIALOG(); });
        promptEl.addEventListener("keydown", (e) => {
            e.stopPropagation();
            if (e.key === "Escape") { e.preventDefault(); window.MF_CLOSE_AI_DIALOG(); return; }
            if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); generate(); }
        });
    })();

    // ══════════════ 导出 / 加载（宿主用） ══════════════
    window.exportDoc = function () { return window.MF_SERIALIZE(); };
    window.loadDoc = function (json) {
        window.dispatchHostMessage({ type: "loadDoc", json: json });
    };

    // ══════════════ 启动 ══════════════
    window.addEventListener("load", () => {
        // 空图给一个起始中心主题
        setTimeout(() => {
            window.MF_ENSURE_MIND_ROOT();
            window.MF_REFRESH_COUNTS();
            window.MF_BOOTSTRAP_READY();
        }, 60);
    });
})();
