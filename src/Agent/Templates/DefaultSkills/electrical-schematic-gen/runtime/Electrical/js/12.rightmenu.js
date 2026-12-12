
// 工业级：自适应智能 CAD 右键上下文菜单系统

(function initCadContextMenu() {
    const menu = document.getElementById("cad-context-menu");
    const container = document.getElementById("container");
    let currentTarget = null; // { type: 'node' | 'edge' | 'blank', cell, clientX, clientY }

    // 1. 彻底禁用浏览器原生右键
    container.addEventListener("contextmenu", (e) => {
        e.preventDefault();
        e.stopPropagation();
    });

    // 2. 隐藏菜单
    window.hideCadContextMenu = function () {
        menu.style.display = "none";
        currentTarget = null;
    };

    // 任意点击或滚动时关闭右键菜单
    window.addEventListener("click", window.hideCadContextMenu);
    container.addEventListener("mousewheel", window.hideCadContextMenu);

    // 3. 显示菜单辅助函数
    function showMenu(items, clientX, clientY) {
        menu.innerHTML = "";

        items.forEach(item => {
            if (item.type === "divider") {
                const div = document.createElement("div");
                div.className = "cad-menu-divider";
                menu.appendChild(div);
            } else {
                const el = document.createElement("div");
                el.className = `cad-menu-item ${item.danger ? 'danger' : ''}`;
                el.innerHTML = `<span>${item.text}</span><span class="shortcut">${item.shortcut || ''}</span>`;
                el.onclick = (e) => {
                    e.stopPropagation();
                    window.hideCadContextMenu();
                    if (typeof item.action === "function") item.action();
                };
                menu.appendChild(el);
            }
        });

        // 视口边界碰撞保护 (防止菜单弹到屏幕外面)
        const menuWidth = 160;
        const menuHeight = items.length * 28;
        const x = Math.min(clientX + 2, window.innerWidth - menuWidth - 5);
        const y = Math.min(clientY + 2, window.innerHeight - menuHeight - 5);

        menu.style.left = `${x}px`;
        menu.style.top = `${y}px`;
        menu.style.display = "block";
    }

    // =====================================================================
    // 场景 A：在元器件 (Node) 上右键
    // =====================================================================
    graph.on("node:contextmenu", ({ node, e }) => {
        // 图框右键跳过
        if (node.data?.isFrame) return;

        // 自动选中当前节点（X6 选中 API 是 selection 插件，graph.select 不存在）
        const selection = graph.getPlugin('selection');
        if (selection && selection.cleanSelection) selection.cleanSelection();
        if (selection && typeof selection.select === "function") selection.select(node);
        window.lastSelectedCell = node;

        const items = [];

        // ★ 手动开关元件（断路器/隔离开关/熔断器）：合闸 / 分闸
        const swType = String((node.getData && node.getData() || {}).symbolType || "");
        if (/Breaker|QF_|QS_|Fuse/i.test(swType)) {
            const closed = !!(node.getData() || {}).closed;
            items.push(
                { text: (closed ? "✅ " : "") + "🔌 合闸（接通电路）", shortcut: "", action: () => { window.setSwitchClosed(node.id, true); postToHost({ type: "statusNotice", message: "已合闸" }); } },
                { text: (closed ? "" : "✅ ") + "✂ 分闸（断开电路）", shortcut: "", action: () => { window.setSwitchClosed(node.id, false); postToHost({ type: "statusNotice", message: "已分闸" }); } },
                { type: "divider" }
            );
        }

        // ★★ 2026-10-28 用户报障「FR1 右键没有 动作/复位」：
        //   热继（FR_ThermalRelay / ThermalRelay / FR_Contact*）按铁律 66 是**控制元件**：
        //   未动作=通 / 动作=断（主极与 95/96 常闭联动）。这里补「动作（断开）/ 复位」两项，
        //   状态存 window.__manual.frTripped，改完立刻重绘并上报状态栏。
        if (/FR_Thermal|ThermalRelay|FR_Contact|FR_/i.test(swType)) {
            // ★ 2026-10-28：`__manual.frTripped` 统一按**元件表**写（旧布尔写法会让
            //   "任一动作"和"某台动作"混淆，且 `!!{}` 恒 true 会让触点永远不闭合）。
            const tripped = window.__frTrippedOf ? window.__frTrippedOf(node) : false;
            const setTrip = (on) => {
                if (!window.__manual.frTripped || typeof window.__manual.frTripped !== "object")
                    window.__manual.frTripped = {};
                const m = window.__manual.frTripped;
                const key = String(node.id);
                const tag = window.__deviceTag ? window.__deviceTag(node) : "";
                // ★ 同时记"位号"键：FR 主极与 95/96 辅助触点是**不同 cell**，
                //   只登记 cellId 的话触点按 id 查不到 ⇒ 判成"未动作"（用户报障）。
                if (on) {
                    m[key] = true;
                    if (tag) m["tag:" + tag] = true;
                } else {
                    delete m[key];
                    if (tag) delete m["tag:" + tag];
                }
            };
            items.push({
                text: (tripped ? "✅ " : "") + "🔥 动作（过载跳闸，断开）", shortcut: "",
                action: () => {
                    setTrip(true);
                    try { window.applyManualState && window.applyManualState(); } catch (e) { }
                    try { window.__markDiagramDirty && window.__markDiagramDirty(); } catch (e) { }
                    postToHost({ type: "statusNotice", message: "热继已动作（断开）" });
                }
            });
            items.push({
                text: (tripped ? "" : "✅ ") + "🔄 复位（恢复常闭）", shortcut: "",
                action: () => {
                    setTrip(false);
                    try { window.applyManualState && window.applyManualState(); } catch (e) { }
                    try { window.__markDiagramDirty && window.__markDiagramDirty(); } catch (e) { }
                    postToHost({ type: "statusNotice", message: "热继已复位" });
                }
            });
            items.push({ type: "divider" });
        }

        // ★ 2026-10-25 用户定版「统一按钮逻辑」：
        //   普通按钮（Button_NO / Button_NC）：只有**一个动作**「按下」，按下后自动弹回；
        //   自锁按钮 / 急停（Button_EStop）：**按下 + 松开**（保持状态）；
        //   旋转按钮（Switch_Selector / _V）：**自动 / 手动 / 停止** 三档。
        //   当前状态项前打 ✅（与 QF1 的合闸/分闸同款）。
        {
            const kind = window.__btnKindOf ? window.__btnKindOf(node) : "";
            const pressedNow = window.__btnPressed ? window.__btnPressed(node) : false;
            if (kind === "momentary") {
                items.push({
                    text: (pressedNow ? "✅ " : "") + "⏺ 按下（点动，自动弹回）", shortcut: "",
                    action: () => { window.pressButton(node.id, true); postToHost({ type: "statusNotice", message: "按钮已按下（自动弹回）" }); }
                });
                items.push({ type: "divider" });
            } else if (kind === "latch") {
                items.push(
                    {
                        text: (pressedNow ? "✅ " : "") + "⏺ 按下（保持）", shortcut: "",
                        action: () => { window.pressButton(node.id, true); postToHost({ type: "statusNotice", message: "按钮按下（保持）" }); }
                    },
                    {
                        text: (pressedNow ? "" : "✅ ") + "⏏ 松开", shortcut: "",
                        action: () => { window.pressButton(node.id, false); postToHost({ type: "statusNotice", message: "按钮松开" }); }
                    },
                    { type: "divider" }
                );
            } else if (kind === "rotary") {
                const cur = (window.__manual.position || {})[String(node.id)]
                    || ((node.getData() || {}).position) || "自动";
                ["自动", "手动", "停止"].forEach(function (p) {
                    items.push({
                        text: (cur === p ? "✅ " : "") + "⟳ " + p, shortcut: "",
                        action: () => window.setSelectorPosition(node.id, p)
                    });
                });
                items.push({ type: "divider" });
            }
        }

        items.push(
            {
                text: "↷ 顺时针旋转 90°", shortcut: "R",
                action: () => window.rotateSelectedComponent(node.id, 90)
            },
            {
                text: "⇋ 水平镜像翻转", shortcut: "Alt+H",
                action: () => window.flipComponentHorizontal(node.id)
            },
            {
                text: "⥮ 垂直镜像翻转", shortcut: "Alt+V",
                action: () => window.flipComponentVertical(node.id)
            },
            { type: "divider" },
            {
                text: "📑 复制元件 (带新位号)", shortcut: "Ctrl+C",
                action: () => {
                    // 克隆节点 + 网格对齐偏移 + 递增新位号
                    try {
                        const pos = node.getPosition();
                        const cloned = node.clone();
                        cloned.setPosition(
                            window.snapToGridStep(pos.x + 30),
                            window.snapToGridStep(pos.y + 30)
                        );
                        const symbolType = cloned.data && cloned.data.symbolType;
                        if (symbolType && typeof getNextDesignator === "function") {
                            const newDesignator = getNextDesignator(symbolType);
                            const data = cloned.getData ? cloned.getData() : cloned.data;
                            if (data) { data.label = newDesignator; cloned.setData(data); }
                            if (typeof cloned.setAttrByPath === "function") {
                                cloned.setAttrByPath("label/text", newDesignator);
                            }
                        }
                        graph.addNode(cloned);
                        const sel = graph.getPlugin('selection');
                        if (sel && typeof sel.select === "function") sel.select(cloned);
                        window.lastSelectedCell = cloned;
                    } catch (err) {
                        postToHost({ type: "statusNotice", message: "复制元件失败：" + err.message });
                    }
                }
            },
            {
                // ★ 2026-10-25 跨图纸剪贴板：框选多选 → 复制 → 切到另一张图纸 → 粘贴
                text: "📋 复制到剪贴板 (可跨图纸)", shortcut: "Ctrl+C",
                action: () => {
                    const n = window.copySelectedCells ? window.copySelectedCells() : 0;
                    postToHost({
                        type: "statusNotice",
                        message: n > 0
                            ? `已复制 ${n} 个元件 —— 切到另一张图纸后 Ctrl+V / 右键粘贴`
                            : "当前没有可复制的选中元件（先框选或点选元件）"
                    });
                }
            },
            {
                text: "📌 粘贴剪贴板 (跨图纸)", shortcut: "Ctrl+V",
                action: () => {
                    if (!window.hasClipboardData || !window.hasClipboardData()) {
                        postToHost({ type: "statusNotice", message: "剪贴板为空 —— 先复制一些元件" });
                        return;
                    }
                    const n = window.pasteClipboardCells ? window.pasteClipboardCells() : 0;
                    if (n > 0) {
                        postToHost({ type: "statusNotice", message: `已粘贴生成 ${n} 个新回路图元（位号/线号已按本图重排）` });
                    }
                }
            },
            {
                text: "✏ 就地编辑文本", shortcut: "双击",
                action: () => {
                    // 触发双击编辑
                    graph.trigger('node:dblclick', { node, e });
                }
            },
        );

        // ★ 系统符号：右键快速添加"格兰头（电缆进线口）"端口（上/下/左/右）
        if (window.__symbolKindOf(node.data?.symbolType) === "system") {
            items.push({ type: "divider" });
            [["top", "上"], ["bottom", "下"], ["left", "左"], ["right", "右"]].forEach(([side, label]) => {
                items.push({
                    text: "🔌 加格兰头（" + label + "）", shortcut: "",
                    action: () => {
                        const res = window.addGlandPortToCell(node.id, side);
                        if (res && res.message) postToHost({ type: "statusNotice", message: res.message });
                        if (res && res.ok && typeof window.notifyNodeSelected === "function") window.notifyNodeSelected(node);
                    }
                });
            });
            // 编辑格兰头位置：进入两步移动模式（先点格兰头 → 再点目标位置）
            items.push({
                text: "✎ 编辑格兰头位置", shortcut: "",
                action: () => {
                    window.setGlandEditMode(node.id);
                }
            });
            // 按箱型预设重排 / 清空（箱型由蓝图或属性写入 data.cabinetType）
            const ctype = (node.getData() || {}).cabinetType;
            const ct = ctype && (window.SYS_CABINET_TYPES || {})[ctype];
            if (ct) {
                items.push({
                    text: "🧰 按箱型预设重排（" + ct.name + "）", shortcut: "",
                    action: () => {
                        const r = window.applyGlandPreset(node.id, ct.glands);
                        if (r && r.ok) postToHost({ type: "statusNotice", message: ct.name + "：格兰头已按预设重排" });
                        if (typeof window.notifyNodeSelected === "function") window.notifyNodeSelected(node);
                    }
                });
            }
            items.push({
                text: "🧹 清空全部格兰头", shortcut: "",
                action: () => {
                    window.GLAND_SIDES.forEach(sd => window.setGlandPortsForSide(node.id, sd, 0));
                    postToHost({ type: "statusNotice", message: "已清空该元件的格兰头" });
                    if (typeof window.notifyNodeSelected === "function") window.notifyNodeSelected(node);
                }
            });
        }

        items.push(
            { type: "divider" },
            {
                text: "🗑 删除元件", shortcut: "Del", danger: true,
                action: () => graph.removeNode(node)
            }
        );

        showMenu(items, e.clientX, e.clientY);
    });

    // =====================================================================
    // 场景 B：在导线 (Edge) 上右键
    // =====================================================================
    graph.on("edge:contextmenu", ({ edge, e }) => {
        const items = [
            {
                text: "⚡ 切换偏置/压线排版", shortcut: "",
                action: () => {
                    const data = edge.getData() || {};
                    const curMode = data.labelMode || "center";
                    const newMode = curMode === "center" ? "offset" : "center";
                    window.updateEdgeWireNumberLayout(edge.id, data.wireNumber || "W001", newMode, 0.5);
                }
            },
            {
                text: "🏷 修改线号文字", shortcut: "",
                action: () => {
                    const curNum = edge.getData()?.wireNumber || "";
                    const newNum = prompt("输入新线号:", curNum);
                    if (newNum) window.updateEdgeWireNumberLayout(edge.id, newNum.trim(), edge.getData()?.labelMode || "center", 0.5);
                }
            },
            {
                text: "🚫 删除线号标签", shortcut: "",
                action: () => {
                    if (window.removeWireLabel(edge)) {
                        postToHost({ type: "statusNotice", message: "已删除该导线的线号标签" });
                    }
                }
            },
            {
                // ★ 双击的分流是"导线→T 节点 / 电缆→电缆定义"；这里把两个能力都显式列出来，
                //   免得电缆（系统图）上没法再插 T 节点、导线上也没法加电缆定义。
                text: "⊞ 在此打断插入 T 型节点", shortcut: "双击导线",
                action: () => {
                    const p = graph.clientToLocal(e.clientX, e.clientY);
                    window.breakWireWithTNode(edge, p.x, p.y);
                }
            },
            {
                text: "🔌 插入 / 编辑电缆定义", shortcut: "双击电缆",
                action: () => {
                    postToHost({ type: "statusNotice", message: "正在打开电缆定义…" });
                    window.editCableDefinition(edge);
                }
            },
            { type: "divider" },
            {
                // 手工拖过拐点的导线会被自动接管为「自由折线」(data.manualRouting)。
                // 这里给一根"回到全局走线模式"的出口，否则只能靠全局开关把整图重排。
                text: "⟂ 恢复自动走线（清除手工拐点）", shortcut: "",
                action: () => {
                    if (window.clearEdgeVertices && window.clearEdgeVertices(edge)) {
                        postToHost({ type: "statusNotice", message: "已清除该导线的手工拐点，恢复自动走线" });
                    }
                }
            },
            { type: "divider" },
            {
                text: "🗑 删除此段导线", shortcut: "Del", danger: true,
                action: () => graph.removeEdge(edge)
            }
        ];

        showMenu(items, e.clientX, e.clientY);
    });

    // =====================================================================
    // 场景 C：在空白画布 (Blank) 上右键
    // =====================================================================
    graph.on("blank:contextmenu", ({ e }) => {
        // 如果正处于连续放置模式，右键快速取消
        if (window._pendingComponentType || window.CURRENT_DRAW_TOOL) {
            window.cancelPendingComponent?.();
            window.cancelDrawPrimitive?.();
            postToHost({ type: "statusNotice", message: "已退出连续放置模式" });
            return;
        }

        const items = [
            {
                text: "🔄 重复插入上次元件", shortcut: "R",
                action: () => {
                    const type = window._lastPlacedType;
                    if (!type) {
                        postToHost({ type: "statusNotice", message: "尚未插入过元件，请先从元件库选择" });
                        return;
                    }
                    // 放置守卫可能因图纸类型不匹配而拒绝（返回 false），此时不要再提示"已插入"
                    const ok = window.setPendingComponent(type);
                    if (ok === false) return;
                    postToHost({ type: "statusNotice", message: "已重复插入上次元件，在画布上单击放置" });
                }
            },
            { type: "divider" },
            {
                text: "⌕ 最佳适应窗口 (全图)", shortcut: "双击中键",
                action: () => window.zoomToFitGraph()
            },
            {
                text: "1:1 恢复原始比例 (100%)", shortcut: "",
                action: () => window.setGraphZoom(1.0)
            },
            // ★ 2026-10-25 跨图纸粘贴入口：剪贴板非空时才出现在空白右键菜单里
            ...(window.hasClipboardData && window.hasClipboardData() ? [{
                text: "📌 粘贴剪贴板 (跨图纸)", shortcut: "Ctrl+V",
                action: () => {
                    const n = window.pasteClipboardCells ? window.pasteClipboardCells() : 0;
                    if (n > 0) {
                        postToHost({ type: "statusNotice", message: `已粘贴生成 ${n} 个新回路图元（位号/线号已按本图重排）` });
                    }
                }
            }] : []),
            { type: "divider" },
            {
                text: "📚 打开元件库", shortcut: "I",
                action: () => {
                    if (typeof window.openSymbolLibraryDialog === "function") {
                        window.openSymbolLibraryDialog();
                    }
                }
            },
            {
                text: "🧩 打开左侧元件库", shortcut: "",
                action: () => postToHost({ type: "openComponentPanel" })
            },
            {
                text: "📐 打开右侧属性面板", shortcut: "",
                action: () => postToHost({ type: "openPropertyPanel" })
            },
            {
                text: "🔌 PLC IO管理", shortcut: "",
                action: () => postToHost({ type: "openPlcManager" })
            },
            {
                text: "🖧 PLC 控制面板", shortcut: "",
                action: () => postToHost({ type: "openPlcComm" })
            },
            { type: "divider" },
            {
                text: "🗑 清空画布", shortcut: "", danger: true,
                action: () => {
                    if (confirm("确定要清空整个画布吗？此操作不可撤销！")) {
                        if (graph && typeof graph.clearCells === "function") {
                            graph.clearCells();
                        }
                        window.lastSelectedCell = null;
                        postToHost({ type: "nodeSelected", id: null });
                    }
                }
            },
            { type: "divider" },
            {
                text: "⊞ 参考网格开关", shortcut: "G",
                action: () => window.toggleCanvasGrid()
            },
            {
                text: "🎯 十字光标开关", shortcut: "Alt+C",
                action: () => window.toggleCrosshair()
            },
            {
                text: "⟂ 正交走线（已锁定）", shortcut: "",
                action: () => {
                    // ★ Round 12（用户需求）：走线模式锁定正交。
                    //   导线改变方向只允许 T 节点（双击导线）与拐点（Alt+单击插入），
                    //   不再提供"自由折线"开关 —— 斜线/自动弯折不可控。
                    window.setWireRoutingMode("manhattan");
                    postToHost({
                        type: "statusNotice",
                        message: "走线已锁定为正交：改变方向请用 T 节点（双击导线）或拐点（Alt+单击插入）",
                    });
                }
            },
            { type: "divider" },
            {
                text: "📋 插入 A3 标准图框", shortcut: "",
                action: () => window.insertStandardA3Border()
            },
            {
                text: "⚡ 打开端子排管理器", shortcut: "",
                action: () => postToHost({ type: "openTerminalManager" })
            }
        ];

        showMenu(items, e.clientX, e.clientY);
    });
})();