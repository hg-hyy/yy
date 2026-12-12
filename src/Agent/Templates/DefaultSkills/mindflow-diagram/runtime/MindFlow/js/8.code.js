// MindFlow - Code: 节点代码的预览 / 编辑对话框（双击节点上的 </> 图标打开）
// 自研轻量语法高亮（不引外部依赖，WebView2 离线可用），支持导出 PNG / SVG。
(function () {
    "use strict";

    function graph() { return window.graph; }
    function $id(i) { return document.getElementById(i); }

    const mask = $id("code-mask");
    if (!mask) return;
    const dialog = $id("code-dialog");
    const preView = $id("cd-pre"), codeView = $id("cd-code");
    const liveView = $id("cd-live"), codeLive = $id("cd-live-code");
    const textarea = $id("cd-text");
    const editbar = $id("cd-editbar");
    const footView = $id("cd-foot-view"), footEdit = $id("cd-foot-edit");
    const paneView = $id("cd-pane-view"), paneEdit = $id("cd-pane-edit");
    const modeTag = $id("cd-mode"), infoEl = $id("cd-info");

    // ══════════════ 语言定义 ══════════════
    const KW = {
        javascript: "var let const function return if else for while do break continue new delete typeof instanceof this class extends super import export from default try catch finally throw switch case null true false undefined void async await yield static get set of in",
        typescript: "var let const function return if else for while do break continue new delete typeof instanceof this class extends super import export from default try catch finally throw switch case null true false undefined void async await yield static get set of in interface type enum implements readonly public private protected namespace declare as satisfies",
        json: "true false null",
        html: "",
        css: "",
        python: "def return if elif else for while break continue import from as class try except finally raise with lambda yield global nonlocal assert del pass None True False and or not in is async await",
        java: "public private protected class interface extends implements new return if else for while do break continue switch case default try catch finally throw throws static final void int long double float boolean char String import package this super null true false instanceof enum abstract synchronized",
        csharp: "public private protected internal class interface struct new return if else for foreach while do break continue switch case default try catch finally throw static readonly void int long double float bool string char var using namespace this base null true false abstract virtual override sealed enum partial async await",
        sql: "SELECT FROM WHERE INSERT INTO VALUES UPDATE SET DELETE CREATE TABLE ALTER DROP INDEX VIEW JOIN LEFT RIGHT INNER OUTER ON GROUP BY ORDER HAVING LIMIT OFFSET DISTINCT AS AND OR NOT NULL IS IN BETWEEN LIKE COUNT SUM AVG MIN MAX PRIMARY KEY FOREIGN REFERENCES DEFAULT",
        bash: "if then else elif fi for while do done case esac function return export local echo cd ls mkdir rm cp mv cat grep sed awk sudo npm node git docker curl"
    };
    const BI = {
        javascript: "console document window Math JSON Object Array String Number Boolean Promise Map Set Date RegExp Error parseInt parseFloat setTimeout setInterval require module exports process",
        typescript: "console document window Math JSON Object Array String Number Boolean Promise Map Set Date RegExp Error parseInt parseFloat setTimeout",
        python: "print len range str int float list dict set tuple input open type isinstance enumerate zip sum min max abs sorted",
        java: "System out println Math String Integer Double List Map ArrayList HashMap",
        csharp: "Console WriteLine Math String List Dictionary Task",
        bash: "echo printf read cd ls cp mv rm mkdir export source"
    };

    // github / one dark / monokai / nord —— 预览与导出共用
    const THEMES = {
        github: { bg: "#FFFFFF", fg: "#24292F", kw: "#CF222E", str: "#0A3069", num: "#0550AE", com: "#6E7781", fn: "#8250DF", bi: "#953800", lit: "#0550AE", pun: "#57606A", id: "#24292F" },
        onedark: { bg: "#282C34", fg: "#ABB2BF", kw: "#C678DD", str: "#98C379", num: "#D19A66", com: "#5C6370", fn: "#61AFEF", bi: "#E5C07B", lit: "#56B6C2", pun: "#ABB2BF", id: "#ABB2BF" },
        monokai: { bg: "#272822", fg: "#F8F8F2", kw: "#F92672", str: "#E6DB74", num: "#AE81FF", com: "#75715E", fn: "#A6E22E", bi: "#66D9EF", lit: "#AE81FF", pun: "#F8F8F2", id: "#F8F8F2" },
        nord: { bg: "#2E3440", fg: "#D8DEE9", kw: "#81A1C1", str: "#A3BE8C", num: "#B48EAD", com: "#616E88", fn: "#88C0D0", bi: "#8FBCBB", lit: "#81A1C1", pun: "#ECEFF4", id: "#D8DEE9" }
    };

    function esc(s) {
        return String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
    }

    function detectLang(code) {
        const c = code || "";
        if (/^\s*[[{]/.test(c) && /"\s*:/.test(c)) return "json";
        if (/<\/[a-zA-Z][\w-]*>/.test(c) || /^<!DOCTYPE/i.test(c.trim())) return "html";
        if (/^\s*(def|class)\s+\w+.*:/m.test(c) || /^\s*import\s+\w+\s*$/m.test(c) || /print\(/.test(c)) return "python";
        if (/\b(public|private)\s+(class|static|void|final)\b/.test(c)) return "java";
        if (/\busing\s+System\b/.test(c) || /\bnamespace\s+\w+/.test(c) || /Console\.\w+/.test(c)) return "csharp";
        if (/\b(SELECT|INSERT|UPDATE|DELETE|CREATE)\b/i.test(c) && /\b(FROM|INTO|TABLE)\b/i.test(c)) return "sql";
        if (/^\s*#!|\b(sudo|npm|docker|git)\s+\w/.test(c)) return "bash";
        if (/\b(interface|type)\s+\w+|:\s*(string|number|boolean|void)\b/.test(c)) return "typescript";
        return "javascript";
    }

    // 把代码切成 token，再按主题（class 或内联色）拼 HTML
    function tokenize(code, lang) {
        const l = lang === "auto" ? detectLang(code) : lang;
        const kw = (KW[l] || "").split(" ").filter(Boolean);
        const bi = (BI[l] || "").split(" ").filter(Boolean);
        const lineComment = (l === "python" || l === "bash" || l === "sql") ? "#" : "//";
        const blockComment = (l === "css" || l === "sql") ? ["/*", "*/"] : ["/*", "*/"];
        const out = [];
        const n = code.length;
        let i = 0;
        const isStart = (c) => /[A-Za-z_$@#]/.test(c);
        const isBody = (c) => /[A-Za-z0-9_$]/.test(c);
        const isDigit = (c) => /[0-9]/.test(c);
        const push = (t, s) => {
            const last = out[out.length - 1];
            if (last && last[0] === t) last[1] += s;
            else out.push([t, s]);
        };
        while (i < n) {
            const c = code[i];
            if (code.startsWith(lineComment, i) && !(lineComment === "#" && /#[A-Za-z0-9_]{3,8}/.test(code.slice(i, i + 9)))) {
                let j = code.indexOf("\n", i);
                if (j < 0) j = n;
                push("com", code.slice(i, j));
                i = j;
                continue;
            }
            if (code.startsWith(blockComment[0], i)) {
                let j = code.indexOf(blockComment[1], i + 2);
                j = j < 0 ? n : j + 2;
                push("com", code.slice(i, j));
                i = j;
                continue;
            }
            if (c === '"' || c === "'" || c === "`") {
                let j = i + 1;
                while (j < n) {
                    if (code[j] === "\\") { j += 2; continue; }
                    if (code[j] === c) { j++; break; }
                    j++;
                }
                push("str", code.slice(i, j));
                i = j;
                continue;
            }
            if (isDigit(c)) {
                let j = i;
                while (j < n && /[0-9a-fA-FxXoObB_.]/.test(code[j])) j++;
                if (code[j] === "e" || code[j] === "E") {
                    j++;
                    if (code[j] === "+" || code[j] === "-") j++;
                    while (j < n && isDigit(code[j])) j++;
                }
                push("num", code.slice(i, j));
                i = j;
                continue;
            }
            if (isStart(c)) {
                let j = i;
                while (j < n && isBody(code[j])) j++;
                if (code[j] === "-" && l === "css") { /* 属性名连字符 */ }
                const w = code.slice(i, j);
                if (kw.indexOf(w) >= 0) push("kw", w);
                else if (bi.indexOf(w) >= 0) push("bi", w);
                else if (w === "true" || w === "false" || w === "null" || w === "None" || w === "nil") push("lit", w);
                else if (code[j] === "(") push("fn", w);
                else push("id", w);
                i = j;
                continue;
            }
            push("pun", c);
            i++;
        }
        return out;
    }

    function highlight(code, lang, theme, inline) {
        const T = THEMES[theme] || THEMES.github;
        return tokenize(code, lang).map(([t, s]) => {
            if (t === "id" || t === "pun") return esc(s);
            if (inline) return '<span style="color:' + T[t] + '">' + esc(s) + "</span>";
            return '<span class="tk-' + t + '">' + esc(s) + "</span>";
        }).join("");
    }

    // ══════════════ 对话框状态 ══════════════
    let curNode = null;
    let mode = "view";
    let originCode = "";
    let draft = "";
    let lang = "auto";
    let theme = "github";

    function applyTheme(pre, live) {
        const T = THEMES[theme] || THEMES.github;
        [pre, live].forEach(p => {
            if (!p) return;
            p.style.background = T.bg;
            p.style.color = T.fg;
            ["kw", "str", "num", "com", "fn", "bi", "lit"].forEach(k => {
                p.style.setProperty("--tk-" + k, T[k]);
            });
        });
    }

    function effectiveLang() { return lang === "auto" ? detectLang(draft || originCode) : lang; }

    function renderView() {
        codeView.innerHTML = highlight(originCode, lang, theme, false);
        applyTheme(preView, liveView);
    }
    function renderEdit() {
        textarea.value = draft;
        codeLive.innerHTML = highlight(draft, lang, theme, false);
        applyTheme(preView, liveView);
    }

    function setMode(m) {
        mode = m;
        paneView.style.display = m === "view" ? "" : "none";
        paneEdit.style.display = m === "edit" ? "" : "none";
        footView.style.display = m === "view" ? "" : "none";
        footEdit.style.display = m === "edit" ? "" : "none";
        editbar.style.display = m === "edit" ? "" : "none";
        modeTag.textContent = m === "view" ? "预览" : "编辑";
        if (m === "edit") {
            $id("cd-lang").value = lang;
            $id("cd-theme").value = theme;
            renderEdit();
            setTimeout(() => textarea.focus(), 0);
        } else {
            renderView();
        }
        if (infoEl) {
            const lines = (originCode || "").split("\n").length;
            infoEl.textContent = originCode ? (lang === "auto" ? "自动检测" : lang) + " · " + lines + " 行 · " + originCode.length + " 字符" : "";
        }
    }

    // options.edit = true → 直接进编辑模式（功能区「代码」按钮用；节点上已无 </> 图标可双击）
    window.MF_OPEN_CODE = function (node, options) {
        if (!node) return;
        const d = node.getData() || {};
        curNode = node;
        originCode = d.code || "";
        draft = originCode;
        lang = d.codeLang || "auto";
        theme = d.codeTheme || "github";
        mask.style.display = "flex";
        setMode(options && options.edit ? "edit" : "view");
    };
    window.MF_CODE_MODE = function () { return mode; };

    function close() {
        mask.style.display = "none";
        curNode = null;
    }
    window.MF_CLOSE_CODE = close;

    function save() {
        if (!curNode) return;
        const node = curNode;
        originCode = draft;
        window.MF_SET_NODE_CONTENT(node, { code: draft || null, codeLang: lang, codeTheme: theme });
        setMode("view");
        window.MF_STATUS(draft ? "代码已更新" : "代码已清空");
    }

    // ══════════════ 导出 ══════════════
    function buildSvg() {
        const T = THEMES[theme] || THEMES.github;
        const code = (mode === "edit" ? draft : originCode) || "";
        const lines = code.split("\n");
        const font = '13px Consolas, "Cascadia Mono", "Courier New", monospace';
        const lineH = 20, padX = 18, padY = 16;
        const ctx = buildSvg._ctx || (buildSvg._ctx = document.createElement("canvas").getContext("2d"));
        ctx.font = font;
        let maxW = 0;
        lines.forEach(l => { maxW = Math.max(maxW, ctx.measureText(l).width); });
        const W = Math.ceil(maxW + padX * 2);
        const H = Math.ceil(lines.length * lineH + padY * 2);
        const html = highlight(code, lang, theme, true);
        const svg =
            '<svg xmlns="http://www.w3.org/2000/svg" width="' + W + '" height="' + H + '" viewBox="0 0 ' + W + ' ' + H + '">' +
            '<foreignObject x="0" y="0" width="' + W + '" height="' + H + '">' +
            '<div xmlns="http://www.w3.org/1999/xhtml" style="width:' + W + "px;height:" + H + "px;background:" + T.bg + ';box-sizing:border-box;">' +
            '<pre style="margin:0;padding:' + padY + "px " + padX + 'px;font:' + font.replace(/"/g, "&quot;") +
            ";line-height:" + lineH + "px;white-space:pre;color:" + T.fg + ';">' + html + "</pre>" +
            "</div></foreignObject></svg>";
        return { svg: svg, w: W, h: H };
    }

    function svgToPng() {
        return new Promise((resolve, reject) => {
            const built = buildSvg();
            const img = new Image();
            img.onload = () => {
                const scale = 2;
                const cv = document.createElement("canvas");
                cv.width = Math.max(1, built.w * scale);
                cv.height = Math.max(1, built.h * scale);
                const ctx = cv.getContext("2d");
                ctx.scale(scale, scale);
                ctx.fillStyle = (THEMES[theme] || THEMES.github).bg;
                ctx.fillRect(0, 0, built.w, built.h);
                ctx.drawImage(img, 0, 0);
                try { resolve(cv.toDataURL("image/png")); } catch (err) { reject(err); }
            };
            img.onerror = () => reject(new Error("svg render failed"));
            img.src = "data:image/svg+xml;charset=utf-8," + encodeURIComponent(built.svg);
        });
    }

    function download(name, url) {
        const a = document.createElement("a");
        a.href = url;
        a.download = name;
        document.body.appendChild(a);
        a.click();
        a.remove();
    }
    function codeName(ext) {
        const t = ((curNode && (curNode.getData() || {}).text) || "code").replace(/[\\/:*?"<>|]/g, "_").slice(0, 24);
        return t + "." + ext;
    }

    async function doDownloadPng() {
        try {
            download(codeName("png"), await svgToPng());
            window.MF_STATUS("已下载代码图片");
        } catch (err) {
            window.MF_STATUS("导出图片失败：" + (err && err.message ? err.message : err));
        }
    }
    function doDownloadSvg() {
        download(codeName("svg"), "data:image/svg+xml;charset=utf-8," + encodeURIComponent(buildSvg().svg));
        window.MF_STATUS("已下载代码 SVG");
    }
    async function doCopyImage() {
        try {
            const dataUrl = await svgToPng();
            const blob = await (await fetch(dataUrl)).blob();
            await navigator.clipboard.write([new ClipboardItem({ "image/png": blob })]);
            window.MF_STATUS("代码图片已复制到剪贴板");
        } catch (err) {
            try {
                download(codeName("png"), await svgToPng());
                window.MF_STATUS("当前环境不支持复制图片，已改为下载");
            } catch (err2) {
                window.MF_STATUS("复制图片失败");
            }
        }
    }
    function doCopy() {
        const text = mode === "edit" ? draft : originCode;
        const done = () => window.MF_STATUS("代码已复制");
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(done, () => doCopyFallback(text, done));
        } else doCopyFallback(text, done);
    }
    function doCopyFallback(text, done) {
        const ta = document.createElement("textarea");
        ta.value = text;
        ta.style.position = "fixed";
        ta.style.opacity = "0";
        document.body.appendChild(ta);
        ta.select();
        try { document.execCommand("copy"); done(); } catch (err) { window.MF_STATUS("复制失败"); }
        ta.remove();
    }

    // ══════════════ 事件 ══════════════
    $id("cd-switch").addEventListener("click", () => { draft = originCode; setMode("edit"); });
    $id("cd-close").addEventListener("click", close);
    $id("cd-x").addEventListener("click", close);
    $id("cd-cancel").addEventListener("click", () => setMode("view"));
    $id("cd-ok").addEventListener("click", save);
    $id("cd-clear").addEventListener("click", () => { draft = ""; renderEdit(); textarea.focus(); window.MF_STATUS("已清空（点「更新」生效）"); });
    $id("cd-del").addEventListener("click", () => {
        if (!curNode) return;
        window.MF_SET_NODE_CONTENT(curNode, { code: null, codeLang: null, codeTheme: null });
        close();
        window.MF_STATUS("已删除该主题的代码");
    });
    $id("cd-copy").addEventListener("click", doCopy);
    $id("cd-copy-img").addEventListener("click", doCopyImage);
    $id("cd-copy-img2").addEventListener("click", doCopyImage);
    $id("cd-dl-img").addEventListener("click", doDownloadPng);
    $id("cd-dl-img2").addEventListener("click", doDownloadPng);
    $id("cd-dl-svg").addEventListener("click", doDownloadSvg);
    $id("cd-dl-svg2").addEventListener("click", doDownloadSvg);

    textarea.addEventListener("input", () => { draft = textarea.value; codeLive.innerHTML = highlight(draft, lang, theme, false); });
    textarea.addEventListener("keydown", (e) => {
        e.stopPropagation();
        if (e.key === "Tab") {
            e.preventDefault();
            const s = textarea.selectionStart, e2 = textarea.selectionEnd;
            textarea.value = textarea.value.slice(0, s) + "  " + textarea.value.slice(e2);
            textarea.selectionStart = textarea.selectionEnd = s + 2;
            draft = textarea.value;
            codeLive.innerHTML = highlight(draft, lang, theme, false);
        }
        if (e.key === "Escape") { e.preventDefault(); close(); }
        if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") { e.preventDefault(); save(); }
    });

    $id("cd-lang").addEventListener("change", (e) => { lang = e.target.value; renderEdit(); });
    $id("cd-theme").addEventListener("change", (e) => { theme = e.target.value; renderEdit(); });

    mask.addEventListener("mousedown", (e) => { if (e.target === mask) close(); });
    document.addEventListener("keydown", (e) => {
        if (mask.style.display === "none" || !mask.style.display) return;
        if (e.key === "Escape") { e.preventDefault(); close(); }
    });

    // 导出钩子（供回归探针直接验证 SVG / PNG 产物）
    window.MF_CODE_EXPORT_SVG = buildSvg;
    window.MF_CODE_EXPORT_PNG = svgToPng;
})();
