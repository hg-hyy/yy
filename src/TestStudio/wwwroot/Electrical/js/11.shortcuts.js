
// Electrical - 快捷键增强
//   1. 方向键移动选中元件（步进 10 = 1 格；Shift + 方向键 = 1px 微调）
//   2. 空格键：适应窗口（zoomToFit）
//   3. I 键：弹出电气符号库对话框（左侧分类 / 右侧平铺 / 模糊查找 / 点击插入）


function __elecShortcutGuard(e) {
    const ae = document.activeElement;
    const tag = ae ? ae.tagName.toLowerCase() : "";
    if (tag === "input" || tag === "textarea" || (ae && ae.isContentEditable)) return false;
    return true;
}

//  1. 方向键移动元件 
window.addEventListener("keydown", e => {
    if (!e.key || e.key.indexOf("Arrow") !== 0) return;
    if (!__elecShortcutGuard(e)) return;

    // ★ 步长 = 当前栅格大小（状态栏选择的栅格值），Shift 则 1px 微调
    const grid = (typeof graph !== "undefined" && graph && typeof graph.getGridSize === "function")
        ? graph.getGridSize() : 10;
    const step = e.shiftKey ? 1 : (grid || 10);
    const dx = e.key === "ArrowLeft" ? -step : e.key === "ArrowRight" ? step : 0;
    const dy = e.key === "ArrowUp" ? -step : e.key === "ArrowDown" ? step : 0;
    if (!dx && !dy) return;

    // 优先移动多选，其次移动最后选中的单个元件
    let nodes = [];
    if (typeof window.getSelectedNodeCells === "function") {
        nodes = window.getSelectedNodeCells(true) || [];
    } else if (graph.getSelectedCells) {
        nodes = (graph.getSelectedCells() || []).filter(c => c.isNode && c.isNode());
    }
    const movable = n => n && n.isNode && n.isNode() && !n.data?.isFrame &&
        !(typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(n));
    nodes = nodes.filter(movable);

    if (!nodes.length && movable(window.lastSelectedCell)) {
        nodes = [window.lastSelectedCell];
    }
    if (!nodes.length) return;

    e.preventDefault();
    // ★ 平移后按当前栅格吸附，保证元件始终落在栅格交点上
    const snap = (typeof graph !== "undefined" && graph && typeof graph.getGridSize === "function")
        ? (graph.getGridSize() || 10) : 10;
    nodes.forEach(n => {
        n.translate(dx, dy);
        const p = n.getPosition();
        n.position(Math.round(p.x / snap) * snap, Math.round(p.y / snap) * snap);
    });

    // ★ 手动对齐（方向键微调到对齐位置）同样触发端口对齐自动连线
    if (typeof window.autoConnectAfterManualAlign === "function") {
        nodes.forEach(n => window.autoConnectAfterManualAlign(n));
    }

    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
});

//  2. 空格键适应窗口 
window.addEventListener("keydown", e => {
    if (e.key !== " " && e.code !== "Space") return;
    if (!__elecShortcutGuard(e)) return;
    // 符号库对话框打开时，空格留给查找框 / 按钮
    if (document.getElementById("symbol-lib-overlay")) return;

    e.preventDefault();
    if (typeof window.zoomToFitGraph === "function") {
        window.zoomToFitGraph();
    }
});

//  3. I 键：符号库对话框（电气 / 图形 / 系统 三类型分栏 · 可拖动 · 可缩放） 
(function initSymbolLibraryDialog() {
    // 与 WPF ElectricalCatalog 保持一致的中文名 / 分类映射
    //   · 电气符号 = GetSymbolCatalog()  · 图形符号 = GetGraphCatalog()  · 系统符号 = GetSystemCatalog()
    const NAME_MAP = {
        InterruptionPoint: { name: "中断点 (电位箭头)", category: "连接类" },
        Terminal: { name: "端子 (XT)", category: "连接类" },
        TNode: { name: "T 节点 (导线分支)", category: "连接类" },
        Ground_General: { name: "一般接地 (GND)", category: "连接类" },
        Ground_PE: { name: "保护接地 (PE)", category: "连接类" },
        Ground_Chassis: { name: "接机壳", category: "连接类" },
        Ground_Busbar: { name: "接地排 (PE)", category: "连接类" },
        Wire_Jumper: { name: "导线跨越跳线", category: "连接类" },
        // ★ 连接类补充（EPLAN 连接分线器 / 跳线 / 十字接头 / 电缆屏蔽层）
        //   名称与分类以 C# ElectricalCatalog.GetSymbolCatalog() 为准，此处为离线兜底。
        Line_Splitter_T: { name: "连接分线器（T）", category: "连接类" },
        Line_Splitter_Cross: { name: "连接分线器 (十字)", category: "连接类" },
        Jumper_Marker_Arrow: { name: "跳线", category: "连接类" },
        Diagonal_Cross_Joint: { name: "十字接头", category: "连接类" },
        Cable_Shielding: { name: "电缆屏蔽层 (Shield)", category: "连接类" },
        Cable_Marker: { name: "电缆标记 (W)", category: "连接类" },
        Receptacle_6P: { name: "6P 插座 (XS)", category: "连接类" },

        KA_Relay_Coil: { name: "KA 继电器线圈 (Coil)", category: "控制类" },
        KA_Contact_NO: { name: "KA 常开触点 (NO)", category: "控制类" },
        KA_Contact_NC: { name: "KA 常闭触点 (NC)", category: "控制类" },
        KT_Coil_OnDelay: { name: "通电延时线圈 (KT)", category: "控制类" },
        KT_Coil_OffDelay: { name: "断电延时线圈 (KT)", category: "控制类" },
        KT_NO_OnDelay: { name: "KT 通电延时常开 (NO)", category: "控制类" },
        KT_NO_OffDelay: { name: "KT 断电延时常开 (NO)", category: "控制类" },
        KT_NC_OffDelay: { name: "KT 断电延时常闭 (NC)", category: "控制类" },
        KT_NC_OnDelay: { name: "KT 通电延时常闭 (NC)", category: "控制类" },
        KM_Contactor_Main: { name: "KM 接触器主触点 (3P)", category: "控制类" },
        KM_Contactor_Coil: { name: "KM 接触器线圈 (Coil)", category: "控制类" },
        KM_Contact_NO: { name: "KM 常开触点 (NO)", category: "控制类" },
        KM_Contact_NC: { name: "KM 常闭触点 (NC)", category: "控制类" },
        KM_Contactor_Full: { name: "KM 交流接触器总成", category: "控制类" },
        KM_Aux_LADN11: { name: "KM 辅助触点 NO+NC", category: "控制类" },
        KM_Aux_LADN20: { name: "KM 辅助触点 2NO", category: "控制类" },
        KM_Aux_LADN02: { name: "KM 辅助触点 2NC", category: "控制类" },
        Button_NO: { name: "SB 按钮 (G)", category: "控制类" },
        Button_NC: { name: "SB 按钮 (R)", category: "控制类" },
        Contact_Changeover: { name: "转换触点 (SPDT)", category: "控制类" },
        Switch_Selector: { name: "旋钮选择开关 (SA)", category: "控制类" },
        Switch_Selector_V: { name: "旋钮选择开关 (SA—V)", category: "控制类" },
        Relay_Coil: { name: "继电器线圈", category: "控制类" },
        Contact_NO: { name: "常开触点 (NO)", category: "控制类" },
        Contact_NC: { name: "常闭触点 (NC)", category: "控制类" },

        Breaker_1P: { name: "QF 单极断路器 (1P)", category: "保护类" },
        Breaker_2P: { name: "QF 双极断路器 (2P)", category: "保护类" },
        Breaker_3P: { name: "QF 三极断路器 (3P)", category: "保护类" },
        Switch_QS: { name: "QS 隔离开关 (3P)", category: "保护类" },
        Fuse_1P: { name: "FU 熔断器 (1P)", category: "保护类" },
        Fuse_3P: { name: "FU 熔断器 (3P)", category: "保护类" },
        FR_ThermalRelay: { name: "热继电器 (FR)", category: "保护类" },
        FR_Contact_NO: { name: "FR 常开辅助触点 (NO)", category: "保护类" },
        FR_Contact_NC: { name: "FR 常闭辅助触点 (NC)", category: "保护类" },
        Button_EStop: { name: "ESD 急停按钮", category: "保护类" },
        Surge_Arrester: { name: "避雷器/浪涌 (SPD)", category: "保护类" },

        Motor_1P: { name: "单相电机 (M 1~)", category: "负载类" },
        Motor_3P: { name: "三相电机 (M 3~)", category: "负载类" },
        Fan: { name: "风机/风扇 (FAN)", category: "负载类" },
        Fan_Motor: { name: "风机电机 (FAN)", category: "负载类" },
        Heater_Element: { name: "电加热元件 (EH)", category: "负载类" },
        Solenoid_Valve: { name: "电磁阀 (YV)", category: "负载类" },

        // ★ R1：变送器类 —— 原先只登记了 Physical_ 实物件，原理图用的两个变送器
        //   漏了中文名，导致「部件汇总表」的描述列回落到英文 symbolType。
        Transmitter_4Wire: { name: "四线制变送器 (4-Wire)", category: "仪表类" },
        Transmitter_Temp_2Wire: { name: "两线制温度变送器 (TT)", category: "仪表类" },

        PLC_Input: { name: "PLC 输入模块", category: "PLC" },
        PLC_Output: { name: "PLC 输出模块", category: "PLC" },
        PLC_Distributed_DI: { name: "PLC 输入点 (DI)", category: "PLC" },
        PLC_Distributed_DQ: { name: "PLC 输出点 (DQ)", category: "PLC" },
        PLC_Distributed_AI: { name: "PLC 输入点 (AI)", category: "PLC" },
        PLC_Distributed_AQ: { name: "PLC 输出点 (AQ)", category: "PLC" },
        PLC_CPU_SR30: { name: "PLC CPU (SR30)", category: "PLC" },
        PLC_EM_AE08: { name: "EM (AE08)", category: "PLC" },
        PLC_Power: { name: "PLC 电源模块", category: "PLC" },

        PowerSupply_24V: { name: "开关电源 (24V)", category: "电源类" },

        Transformer_CT: { name: "电流互感器 (CT)", category: "测量仪表" },
        Meter_Voltage: { name: "电压表 (V)", category: "测量仪表" },
        Meter_Current: { name: "电流表 (A)", category: "测量仪表" },

        VF: { name: "变频器 (VF)", category: "驱动/变频器" },
        QSR: { name: "软启动器 (QSR)", category: "驱动/变频器" },

        // —— 系统电缆连接图「示意图符号」（无电气端子；带隐藏磁吸电缆口）——
        //   ★ 名称/分类以 C# ElectricalCatalog.GetSystemCatalog() 为准，
        //     页面加载后由 window.syncCatalogSymbols(...) 覆盖同步（见下方）。
        Sys_Cabinet: { name: "箱", category: "控制箱" },
        Sys_Valve: { name: "电磁阀", category: "执行器" },
        Sys_Sensor: { name: "传感器", category: "传感器/仪表" },
        Sys_Heater_Element: { name: "电加热器", category: "负载" },
        Sys_Lighting_Lamp: { name: "荧光灯", category: "照明" },
        Sys_Power_Socket: { name: "插座", category: "负载" },
        Sys_Alarm_SoundLight: { name: "声光报警器 (AL)", category: "传感器/仪表" },
        Sys_Gas_Detector_LEL: { name: "可燃气检测器 (LEL)", category: "传感器/仪表" },
        Sys_Gas_Detector_H2S: { name: "硫化氢检测器 (H2S)", category: "传感器/仪表" },
        Sys_Pump_Booster: { name: "增压泵 (M)", category: "负载类" },
        Sys_Ex_Fan_Motor: { name: "防爆风机 (EX)", category: "负载类" },
        Sys_Ex_Air_Conditioner: { name: "防爆空调机组 (EX)", category: "负载类" },
        Sys_Ex_Switch_Fan: { name: "风机强启开关 (EX)", category: "控制类" },
        Sys_Ex_Switch_Lighting: { name: "防爆照明开关 (EX)", category: "控制类" },


        TextNote: { name: "文本", category: "辅助类" },
        PilotLight_Red: { name: "HL 指示灯-红 (R)", category: "指示" },
        PilotLight_Green: { name: "HL 指示灯-绿 (G)", category: "指示" },
        PilotLight_Yellow: { name: "HL 指示灯-黄 (Y)", category: "指示" },
        Horn_Sounder: { name: "蜂鸣器 (HA)", category: "警示" },
    };

    // 图形符号（2D 安装板件）中文名 / 分类映射 —— 与 WPF ElectricalCatalog.GetGraphCatalog() 对齐
    const GRAPH_NAME_MAP = {
        Panel_Backplate: { name: "安装底板 (800×600)", category: "安装类" },
        Panel_DinRail: { name: "DIN 导轨 (TS35/700)", category: "安装类" },
        Panel_DinRail_V: { name: "DIN 导轨 (TS35/700)", category: "安装类" },
        Panel_CableDuct: { name: "PVC 线槽 (60×40)", category: "安装类" },
        Panel_Door: { name: "控制柜门板", category: "安装类" },
        Graph_Ground_Busbar: { name: "接地铜排 (TMY)", category: "安装类" },
        Physical_Transmitter_Temp: { name: "圆形温变模块 (Rosemount Φ44mm)", category: "安装类" },
        Physical_Switch_Selector: { name: "现场旋钮选择开关 (防雨型 Φ48)", category: "安装类" },
        Physical_Button_EStop: { name: "现场急停按钮 (警示底盘 Φ48)", category: "安装类" },
        Physical_Breaker_1P: { name: "现场断路器 (IP65 防护盒)", category: "安装类" },

        Graph_Switch_QS: { name: "隔离开关 (QS)", category: "保护类" },
        Graph_Breaker_1P: { name: "断路器 1P", category: "保护类" },
        Graph_Breaker_2P: { name: "断路器 2P", category: "保护类" },
        Graph_Breaker_3P: { name: "断路器 3P", category: "保护类" },
        Graph_Breaker_4P: { name: "断路器 4P", category: "保护类" },
        Graph_Fuse_1P: { name: "熔断器底座 1P (FU)", category: "保护类" },
        Graph_Fuse_3P: { name: "熔断器底座 3P (FU)", category: "保护类" },
        Graph_Fuse_Terminal: { name: "保险丝端子", category: "保护类" },
        Graph_FR_ThermalRelay_Base: { name: "热过载继电器 (FR_Base)", category: "保护类" },
        Graph_FR_ThermalRelay: { name: "热过载继电器 (FR_Mount)", category: "保护类" },
        Graph_KM_Contactor: { name: "接触器 (KM)", category: "保护类" },

        Graph_Relay: { name: "中间继电器 (KA)", category: "控制类" },
        Graph_TimeRelay: { name: "时间继电器 (KT)", category: "控制类" },
        Graph_Relay_Base: { name: "继电器底座", category: "控制类" },
        Graph_Switch: { name: "工业交换机 (SW)", category: "控制类" },

        Graph_PLC_ST40: { name: "ST40", category: "PLC" },
        Graph_PLC_EM_DQ16: { name: "16路数字量输出 (EM QT16)", category: "PLC" },
        Graph_PLC_EM_AE08: { name: "8路模拟量输入 (EM AE08)", category: "PLC" },

        Graph_PowerSupply_24V: { name: "开关电源 (PS24V)", category: "电源类" },
        Graph_PowerSupply_PM207: { name: "电源 (PM207)", category: "电源类" },
        Graph_PowerSupply_SITOP: { name: "电源 (SITOP)", category: "电源类" },

        Graph_Button_NO: { name: "启动按钮绿", category: "操作面板" },
        Graph_Button_NC: { name: "停止按钮红", category: "操作面板" },
        Graph_Button_EStop: { name: "急停旋钮", category: "操作面板" },
        Graph_PilotLight_Red: { name: "信号指示灯红", category: "操作面板" },
        Graph_PilotLight_Green: { name: "信号指示灯绿", category: "操作面板" },
        Graph_PilotLight_Yellow: { name: "信号指示灯黄", category: "操作面板" },
        Graph_Switch_Selector: { name: "旋钮选择开关", category: "操作面板" },

        Graph_Socket: { name: "导轨插座 (五孔)", category: "插座类" },

        Graph_Terminal: { name: "接线端子", category: "端子类" },
        Graph_Terminal_PE: { name: "接地端子 (PE)", category: "端子类" },
    };

    // ★ 暴露给悬浮提示等消费端做名称兜底（清单 symbolMeta 查不到时用）
    //   合并顺序：图形映射在后，键冲突时以电气符号名为准
    //   ★ 必须放在两个 MAP 都声明之后（const TDZ：放前面会 ReferenceError 断掉整个 IIFE）
    window.__symbolNameFallback = Object.assign({}, NAME_MAP, GRAPH_NAME_MAP);

    // ★ 宿主下发目录覆盖表：{ type: {name, category} }
    //   目的：左侧/插入对话框的符号名称与分类永远跟 C# 元件库保持同步，
    //        新增系统图符号（Sys_*）后无需再手工维护两份清单。
    const CATALOG_OVERRIDES = {};

    // ★ 清单里的符号元数据（由宿主 applySymbolManifest 下发，优先级与 CATALOG_OVERRIDES 同级）
    function manifestMeta(type) {
        const st = window.SYMBOL_LIBRARY_STATE;
        return (st && st.symbolMeta && st.symbolMeta[type]) || {};
    }

    // ★ 类型页签 / 分类排序：清单里声明了就用清单的，否则用本文件的内置默认
    function kindTabs() {
        const st = window.SYMBOL_LIBRARY_STATE;
        if (st && Array.isArray(st.kindTabs) && st.kindTabs.length) return st.kindTabs;
        return KIND_TABS;
    }

    function categoryOrder() {
        const st = window.SYMBOL_LIBRARY_STATE;
        if (st && Array.isArray(st.categoryOrder) && st.categoryOrder.length) return st.categoryOrder;
        return CATEGORY_ORDER;
    }

    window.syncCatalogSymbols = function (templatesJson) {
        let list = templatesJson;
        if (typeof list === "string") {
            try { list = JSON.parse(list); } catch (err) {
                console.error("syncCatalogSymbols JSON 解析失败:", err);
                return 0;
            }
        }
        if (!Array.isArray(list)) return 0;
        let n = 0;
        list.forEach(t => {
            if (!t) return;
            const id = t.id || t.Id;
            if (!id) return;
            const name = t.name || t.Name || "";
            const category = t.category || t.Category || "";
            if (!name && !category) return;
            const kind = t.kind || t.Kind || "";
            CATALOG_OVERRIDES[id] = { name: name, category: category, kind: kind };
            n += 1;
        });
        // 若插入对话框正开着，立即重绘以反映最新目录
        if (overlay) { try { render(); } catch (err) { } }
        console.log("[符号库同步] 已同步 " + n + " 个符号的名称/分类/种类");
        return n;
    };

    // ★ 清单更新后重绘已打开的对话框（宿主 applySymbolManifest 会调用本钩子）
    window.__refreshSymbolLibraryDialog = function () {
        if (overlay) { try { render(); } catch (err) { } }
    };

    // ★ 三种符号类型分栏（与图纸类型一一对应），不再混排
    const KIND_TABS = [
        { kind: "schematic", glyph: "⚡", title: "电气符号" },
        { kind: "graphic", glyph: "📦", title: "图形符号" },
        { kind: "system", glyph: "⛓", title: "系统符号" },
    ];

    const CATEGORY_ORDER = ["系统图", "安装类", "电源类", "保护类", "控制类", "操作面板",
        "负载类", "PLC", "端子类", "插座类", "连接类", "测量仪表", "驱动/变频器", "辅助类", "警示类", "指示类",
        // 系统图专用分类（与 C# GetSystemCatalog 对齐）
        "控制箱", "执行器", "传感器/仪表", "照明", "负载",
        "图框", "自定义", "其他"];
    const ALL_CAT = "全部";

    // 指定类型（电气 / 图形 / 系统）的符号条目；图框 / 封面 / 目录不进库
    //
    //   名称/分类取值的优先级（从高到低）：
    //     ① 宿主符号库清单 symbols[]（JSON 驱动，applySymbolManifest 下发）
    //     ② 宿主目录覆盖表 syncCatalogSymbols（内置三库的 Id/Name/Category）
    //     ③ 本文件内置 NAME_MAP / GRAPH_NAME_MAP（兜底，保证离线打开也能用）
    //     ④ SYMBOL_DEFS 里的 label / category / 自定义判定
    function symbolEntries(kind) {
        const SKIP = { Project_Cover: 1, Directory_Page: 1, A3_Landscape: 1, Sheet_A3_Landscape: 1 };
        // ★ 工程表格表单（EPLAN *.f26）：与图框同类，不进左侧符号库
        //   （由「新建页 → 表格名称」下拉选用，注册表在 1.graph.js）
        (window.ELECTRICAL_TABLE_FORMS || []).forEach(f => {
            if (f && f.symbolType) SKIP[f.symbolType] = 1;
        });
        return Object.keys(SYMBOL_DEFS)
            .filter(t => !SKIP[t] && window.__symbolKindOf(t) === kind)
            .map(t => {
                const def = SYMBOL_DEFS[t];
                const base = NAME_MAP[t] || GRAPH_NAME_MAP[t] || {};
                const mf = manifestMeta(t);
                const ov = CATALOG_OVERRIDES[t] || {};
                const name = mf.name || ov.name || base.name || def.label || t;
                const category = mf.category || ov.category || base.category || def.category
                    || (def.custom ? "自定义" : "其他");
                return {
                    type: t,
                    name: name,
                    category: category,
                    keywords: (t + " " + name + " " + category).toLowerCase(),
                };
            })
            .sort((a, b) => a.type.localeCompare(b.type));
    }

    // 模糊匹配：优先子串命中，其次子序列命中（逐字符按序出现）
    function fuzzyMatch(entry, query) {
        if (!query) return true;
        const q = query.toLowerCase().trim();
        if (!q) return true;
        if (entry.keywords.indexOf(q) >= 0) return true;
        let i = 0;
        const hay = entry.keywords;
        for (let j = 0; j < hay.length && i < q.length; j++) {
            if (hay[j] === q[i]) i++;
        }
        return i === q.length;
    }

    function camelToKebab(k) {
        return k.replace(/[A-Z]/g, m => "-" + m.toLowerCase());
    }

    // 用 SYMBOL_DEFS 的 markup + attrs 实时渲染符号预览
    function buildPreview(def) {
        const NS = "http://www.w3.org/2000/svg";
        const w = Math.max(def.width || 40, 20);
        const h = Math.max(def.height || 40, 20);
        const svg = document.createElementNS(NS, "svg");
        svg.setAttribute("viewBox", "-5 -5 " + (w + 10) + " " + (h + 10));
        svg.setAttribute("class", "sl-preview-svg");

        if (def.manual) {
            // 通用手动矩形元件：画框 + 名称
            const rect = document.createElementNS(NS, "rect");
            rect.setAttribute("x", 0); rect.setAttribute("y", 0);
            rect.setAttribute("width", w); rect.setAttribute("height", h);
            rect.setAttribute("fill", "#111827");
            rect.setAttribute("stroke", def.color || "#38BDF8");
            svg.appendChild(rect);
            const text = document.createElementNS(NS, "text");
            text.setAttribute("x", w / 2); text.setAttribute("y", h / 2);
            text.setAttribute("fill", "#E2E8F0");
            text.setAttribute("font-size", Math.min(10, h / 3));
            text.setAttribute("text-anchor", "middle");
            text.setAttribute("dominant-baseline", "central");
            text.textContent = def.label || "";
            svg.appendChild(text);
            return svg;
        }

        let attrs = {};
        try {
            attrs = typeof def.attrs === "function" ? def.attrs(def.color || "#38BDF8") : (def.attrs || {});
        } catch (err) { attrs = {}; }

        (def.markup || []).forEach(m => {
            if (!m || !m.tagName || m.tagName === "title") return;
            let el;
            try { el = document.createElementNS(NS, m.tagName); } catch (err) { return; }
            // 内置符号：attrs[selector]（def.attrs 生成）是唯一真源；
            // CAD 导入符号的 markup 元素自带 attrs（stroke-width/font-size/x/y/…）且无 selector，
            // 这里回退到元素自身 attrs，否则预览里线（默认 stroke:none）和文字全部不可见
            const a = attrs[m.selector] || m.attrs || {};
            Object.keys(a).forEach(k => {
                const v = a[k];
                if (v === null || v === undefined) return;
                if (k === "text") { el.textContent = v; return; }
                let val = String(v);
                if (val === "currentColor") val = def.color || "#38BDF8";
                try { el.setAttribute(camelToKebab(k), val); } catch (err) { }
            });
            // tspan 子元素（多行 MText）同样建出来，否则预览丢行；
            // textContent 必须先于子节点写入（text 节点保持首位，模拟 X6 的渲染结果）
            if (m.textContent) el.textContent = m.textContent;
            (m.children || []).forEach(c => {
                if (!c || !c.tagName) return;
                try {
                    const cel = document.createElementNS(NS, c.tagName);
                    Object.keys(c.attrs || {}).forEach(k => {
                        let v = c.attrs[k];
                        if (v === null || v === undefined) return;
                        if (k === "text") { cel.textContent = v; return; }
                        let val = String(v);
                        if (val === "currentColor") val = def.color || "#38BDF8";
                        try { cel.setAttribute(camelToKebab(k), val); } catch (err) { }
                    });
                    if (c.textContent) cel.textContent = c.textContent;
                    el.appendChild(cel);
                } catch (err) { }
            });
            svg.appendChild(el);
        });
        return svg;
    }

    let overlay = null;
    let currentCategory = ALL_CAT;
    let currentKind = "schematic";

    function sheetKind() {
        return window.CURRENT_SHEET_KIND || "schematic";
    }

    function closeDialog() {
        if (overlay && overlay.parentNode) overlay.parentNode.removeChild(overlay);
        overlay = null;
    }

    function render() {
        if (!overlay) return;
        const kind = sheetKind();
        const placeable = currentKind === kind;
        const query = overlay.querySelector("#sl-search").value;
        const entries = symbolEntries(currentKind);
        const filtered = entries.filter(en =>
            (currentCategory === ALL_CAT || en.category === currentCategory) && fuzzyMatch(en, query));

        // 顶部三类型页签（电气 / 图形 / 系统 —— 三者分栏，不再混排）
        const tabs = kindTabs();
        const kindsBox = overlay.querySelector("#sl-kinds");
        kindsBox.innerHTML = "";
        tabs.forEach(k => {
            const btn = document.createElement("button");
            btn.type = "button";
            btn.className = "sl-kind" + (k.kind === currentKind ? " active" : "");
            if (k.kind === kind) btn.classList.add("sl-kind-current");
            btn.textContent = (k.glyph || "") + " " + (k.title || "");
            btn.title = (k.kind === kind)
                ? "当前图纸类型（" + (window.SHEET_KIND_LABEL[kind] || "") + "），可放置"
                : "与当前图纸类型不一致，仅可浏览";
            btn.addEventListener("click", () => {
                currentKind = k.kind;
                currentCategory = ALL_CAT;
                render();
            });
            kindsBox.appendChild(btn);
        });

        // 强限定提示条
        const hint = overlay.querySelector("#sl-hint");
        const sheetLabel = (window.SHEET_KIND_LABEL || {})[kind] || "电气图";
        const wantLabel = (window.SYMBOL_KIND_LABEL || {})[kind] || "电气符号";
        if (placeable) {
            hint.className = "sl-hint sl-hint-ok";
            hint.textContent = "当前图纸：" + sheetLabel + "　·　点击符号后在画布上单击放置";
        } else {
            hint.className = "sl-hint sl-hint-warn";
            hint.textContent = "当前图纸：" + sheetLabel + "，只能放置" + wantLabel +
                "；本页仅供浏览，符号不可放置。";
        }
        overlay.querySelector(".sl-title").textContent =
            ((tabs.filter(k => k.kind === currentKind)[0] || {}).title || "符号") + "库";

        // 左栏分类（带计数；查找时计数基于匹配结果）
        const cats = {};
        entries.forEach(en => { cats[en.category] = (cats[en.category] || 0) + 1; });
        const catList = overlay.querySelector("#sl-cats");
        catList.innerHTML = "";
        const order = categoryOrder();
        const ordered = [ALL_CAT].concat(order.filter(c => cats[c]),
            Object.keys(cats).filter(c => order.indexOf(c) < 0));
        ordered.forEach(cat => {
            const li = document.createElement("li");
            const count = cat === ALL_CAT ? entries.length : cats[cat];
            li.textContent = cat + " (" + count + ")";
            if (cat === currentCategory) li.className = "active";
            li.addEventListener("click", () => {
                currentCategory = cat;
                render();
            });
            catList.appendChild(li);
        });

        // 右栏元件平铺
        const grid = overlay.querySelector("#sl-grid");
        grid.innerHTML = "";
        if (!filtered.length) {
            const empty = document.createElement("div");
            empty.className = "sl-empty";
            empty.textContent = "没有匹配的元件";
            grid.appendChild(empty);
            return;
        }
        filtered.forEach(en => {
            const def = SYMBOL_DEFS[en.type];
            const tile = document.createElement("div");
            tile.className = "sl-tile" + (placeable ? "" : " sl-tile-disabled");
            tile.title = placeable ? en.type : (en.type + "（与当前图纸类型不一致）");
            try {
                tile.appendChild(buildPreview(def));
            } catch (err) { /* 预览失败不阻塞列表 */ }
            const label = document.createElement("div");
            label.className = "sl-tile-name";
            label.textContent = en.name;
            tile.appendChild(label);
            tile.addEventListener("click", () => {
                // ★ 强限定：当前图纸类型与符号种类不一致 → 拒绝放置
                if (!placeable || !window.__isSymbolAllowedOnSheet(en.type, kind)) {
                    postToHost({
                        type: "statusNotice",
                        message: "当前图纸是【" + sheetLabel + "】，只能放置" + wantLabel +
                            "（「" + en.type + "」属于" +
                            ((window.SYMBOL_KIND_LABEL || {})[window.__symbolKindOf(en.type)] || "其它类型符号") + "）",
                    });
                    return;
                }
                // 点击元件 → 进入待放置模式，画布上单击插入
                const okSet = (typeof window.setPendingComponent === "function")
                    ? window.setPendingComponent(en.type)
                    : true;
                if (okSet === false) return; // 被放置守卫拒绝，保持对话框打开
                closeDialog();
                postToHost({
                    type: "statusNotice",
                    message: "已选择 " + en.name + "，在画布上单击放置（Esc / 右键退出）",
                });
            });
            grid.appendChild(tile);
        });
    }

    // ---- 拖动：按住标题栏移动整个对话框 ----
    function bindDrag(dlg) {
        const handle = dlg.querySelector(".sl-header");
        handle.addEventListener("mousedown", e => {
            if (e.button !== 0) return;
            if (e.target.closest("input,button")) return; // 搜索框 / 关闭按钮不参与拖拽
            const rect = dlg.getBoundingClientRect();
            const offX = e.clientX - rect.left;
            const offY = e.clientY - rect.top;
            const onMove = ev => {
                const w = dlg.offsetWidth, h = dlg.offsetHeight;
                // 至少留 80px 在可视区内，避免拖出屏幕后抓不回来
                const x = Math.min(Math.max(-(w - 80), ev.clientX - offX), window.innerWidth - 80);
                const y = Math.min(Math.max(0, ev.clientY - offY), window.innerHeight - 40);
                dlg.style.left = x + "px";
                dlg.style.top = y + "px";
            };
            const onUp = () => {
                document.removeEventListener("mousemove", onMove, true);
                document.removeEventListener("mouseup", onUp, true);
                document.body.style.userSelect = "";
            };
            document.addEventListener("mousemove", onMove, true);
            document.addEventListener("mouseup", onUp, true);
            document.body.style.userSelect = "none";
            e.preventDefault();
        });
    }

    // ---- 缩放：拖右下角把手改变对话框大小 ----
    function bindResize(dlg) {
        const grip = dlg.querySelector("#sl-resize");
        grip.addEventListener("mousedown", e => {
            if (e.button !== 0) return;
            const rect = dlg.getBoundingClientRect();
            const startX = e.clientX, startY = e.clientY, startW = rect.width, startH = rect.height;
            const onMove = ev => {
                const w = Math.min(Math.max(560, startW + (ev.clientX - startX)), window.innerWidth - 16);
                const h = Math.min(Math.max(320, startH + (ev.clientY - startY)), window.innerHeight - 16);
                dlg.style.width = w + "px";
                dlg.style.height = h + "px";
            };
            const onUp = () => {
                document.removeEventListener("mousemove", onMove, true);
                document.removeEventListener("mouseup", onUp, true);
                document.body.style.userSelect = "";
            };
            document.addEventListener("mousemove", onMove, true);
            document.addEventListener("mouseup", onUp, true);
            document.body.style.userSelect = "none";
            e.preventDefault();
            e.stopPropagation();
        });
    }

    function openDialog() {
        if (overlay) { closeDialog(); return; }
        overlay = document.createElement("div");
        overlay.id = "symbol-lib-overlay";
        overlay.innerHTML =
            '<div id="symbol-lib-dialog">' +
            '  <div class="sl-header">' +
            '    <span class="sl-title">电气符号库</span>' +
            '    <div id="sl-kinds"></div>' +
            '    <input id="sl-search" type="text" placeholder="模糊查找元件（名称 / 类型 / 分类）" />' +
            '    <button id="sl-close" title="关闭 (Esc)">✕</button>' +
            '  </div>' +
            '  <div id="sl-hint" class="sl-hint sl-hint-ok"></div>' +
            '  <div class="sl-body">' +
            '    <ul id="sl-cats"></ul>' +
            '    <div id="sl-grid"></div>' +
            '  </div>' +
            '  <div class="sl-footer">拖动标题栏可移动 · 拖右下角可缩放 · 点击元件后在画布上单击插入 · Esc 关闭</div>' +
            '  <div id="sl-resize" title="拖动调整大小"></div>' +
            '</div>';
        document.body.appendChild(overlay);

        const dlg = overlay.querySelector("#symbol-lib-dialog");

        // 打开时按当前图纸类型定位到对应分栏，并居中（绝对定位，便于拖动）
        currentKind = sheetKind();
        currentCategory = ALL_CAT;
        const r = dlg.getBoundingClientRect();
        dlg.style.left = Math.max(8, Math.round((window.innerWidth - r.width) / 2)) + "px";
        dlg.style.top = Math.max(8, Math.round((window.innerHeight - r.height) / 2)) + "px";

        // 背景点击关闭
        overlay.addEventListener("mousedown", e => {
            if (e.target === overlay) closeDialog();
        });
        overlay.querySelector("#sl-close").addEventListener("click", closeDialog);

        const search = overlay.querySelector("#sl-search");
        search.addEventListener("input", () => {
            // 输入查找词时自动切到"全部"跨分类检索
            if (search.value.trim() && currentCategory !== ALL_CAT) currentCategory = ALL_CAT;
            render();
        });
        // 查找框内的按键不传给画布快捷键
        search.addEventListener("keydown", e => {
            if (e.key === "Escape") { closeDialog(); return; }
            e.stopPropagation();
        });

        bindDrag(dlg);
        bindResize(dlg);
        render();
        setTimeout(() => search.focus(), 0);
    }

    window.addEventListener("keydown", e => {
        // 对话框打开时：Esc 关闭（画布的其他 Esc 语义让位）
        if (overlay && e.key === "Escape") {
            closeDialog();
            e.preventDefault();
            return;
        }
        if (e.ctrlKey || e.altKey || e.metaKey) return;
        if ((e.key || "").toLowerCase() !== "i") return;
        if (!__elecShortcutGuard(e)) return;
        e.preventDefault();
        openDialog();
    });

    window.openSymbolLibraryDialog = openDialog;
})();


// 待放置幽灵预览：从符号库 / 左侧面板点选元件后，半透明元件跟随鼠标，
// 此时可按 Tab 直接旋转方向；单击落定（保留旋转结果），Esc / 右键取消。
//   · 幽灵一切操作不进撤销栈（1.graph.js beforeAddCommand 过滤 __ghost）
//   · 落定 = 删除幽灵 + 同位重新创建正式节点 + 回放 Tab 次数 + 自动连线

(function initPlacementGhost() {
    const container = document.getElementById("container");

    function ghostAlive() {
        const g = window._ghostCell;
        return (g && graph.getCellById(g.id)) ? g : null;
    }

    function styleGhost(node) {
        const apply = () => {
            if (!graph.getCellById(node.id)) return;
            const view = graph.findViewByCell(node);
            if (view && view.container) {
                view.container.style.opacity = "0.55";
                view.container.style.pointerEvents = "none";
            }
        };
        apply();
        if (window.requestAnimationFrame) requestAnimationFrame(apply);
    }

    window.removePlacementGhost = function () {
        const g = ghostAlive();
        if (g) graph.removeCell(g);
        window._ghostCell = null;
        window._ghostTabCount = 0;
    };

    window.spawnPlacementGhost = function (type) {
        window.removePlacementGhost();
        if (!type || typeof SYMBOL_DEFS === "undefined" || !SYMBOL_DEFS[type]) return;
        const mp = window._lastMouseLocal || { x: 200, y: 200 };
        window.__ghostSpawning = true;
        window.__suppressPlacementAutoConnect = true;
        let node = null;
        try {
            node = createComponentAt(type, mp.x, mp.y);
        } catch (err) {
            console.warn("幽灵预览创建失败:", err);
        } finally {
            window.__ghostSpawning = false;
            window.__suppressPlacementAutoConnect = false;
        }
        if (!node) return;
        window.mergeCellData(node, { __ghost: true });
        window._ghostCell = node;
        window._ghostTabCount = 0;
        styleGhost(node);
    };

    // 落定幽灵：同位创建正式节点并回放 Tab 旋转，返回正式节点
    window.finalizePlacementGhost = function () {
        const g = ghostAlive();
        if (!g) return null;
        // ★ 幽灵预览连线在落定时清除：正式创建 + autoConnect 会生成真实连线
        window.__clearPreviewEdges();
        const type = g.data?.symbolType;
        const pos = g.getPosition();
        const size = g.getSize();
        const tabCount = window._ghostTabCount || 0;
        const ghostLabel = g.data?.label; // 沿用幽灵位号，避免编号跳空
        window.removePlacementGhost();

        // ★ 创建 + 位号沿用 + 旋转回放期间暂缓自动连线（1.graph.js 三分支都认该标志）：
        //   连线必须等端口处于最终朝向后再做，否则会按旋转前的端口位置选错对端
        window.__suppressPlacementAutoConnect = true;
        let node = null;
        try {
            node = createComponentAt(type, pos.x + size.width / 2, pos.y + size.height / 2);
            if (node && ghostLabel && node.data?.label !== ghostLabel) {
                window.mergeCellData(node, { label: ghostLabel });
                try { node.setAttrByPath("label/text", ghostLabel); } catch (err) { }
                // 回滚正式节点多消耗的一次位号计数（幽灵生成时已占一个号，显示沿用幽灵的）
                try {
                    if (type === "Terminal") {
                        window._terminalCounter = Math.max(0, (window._terminalCounter || 0) - 1);
                    } else if (typeof DESIGNATOR_PREFIXES !== "undefined") {
                        const prefix = DESIGNATOR_PREFIXES[type] || "U";
                        if (window._designatorCounters && window._designatorCounters[prefix] > 0) {
                            window._designatorCounters[prefix] -= 1;
                        }
                    }
                } catch (err) { }
            }
            if (node && tabCount > 0 && typeof window.rotateByTab === "function") {
                for (let i = 0; i < tabCount; i++) window.rotateByTab(node);
            }
        } finally {
            window.__suppressPlacementAutoConnect = false;
        }
        // 旋转回放完成、端口已在最终方向 —— 现在按最终几何做端口对齐自动连线
        if (node && typeof window.autoConnectAfterManualAlign === "function") {
            window.autoConnectAfterManualAlign(node);
        }
        return node;
    };

    // ★ 2026-10-28 用户需求：幽灵模式下允许自动连接端口（预览对齐效果，确认后再落定）。
    //   约束：只能连空端口（autoConnectComponentPorts 内部 busyPorts 已保证）。
    //   实现：跟随时清旧预览边 → 临时解除 __ghost 让 autoConnect 放行 → 新边标 __previewEdge
    //   （半透明虚线）→ 恢复 __ghost。落定转正、取消清除。
    window.__previewEdges = window.__previewEdges || [];
    window.__clearPreviewEdges = function () {
        (window.__previewEdges || []).forEach(function (e) {
            try { if (graph.getCellById && graph.getCellById(e.id)) graph.removeCell(e); } catch (err) { }
        });
        window.__previewEdges = [];
    };
    window.__refreshGhostAutoConnect = function (g) {
        window.__clearPreviewEdges();
        if (!g) return;
        // ★ 用"边集合 diff"判断新增连线（不依赖 autoConnect 返回值，返回值曾不可靠）
        const before = new Set((graph.getEdges() || []).map(function (e) { return e.id; }));
        window.__ghostAutoConnect = true;
        try {
            const d = g.getData ? g.getData() : {};
            // ★ 按元件类型分派：中断点走专用方向寻端，其余走通用端口对齐
            if (d.symbolType === "InterruptionPoint" && typeof window.autoConnectInterruptionPoint === "function") {
                const dir = (typeof window.normalizeInterruptionDirection === "function")
                    ? window.normalizeInterruptionDirection(d.direction) : "bottom";
                window.autoConnectInterruptionPoint(g, dir);
            } else if (typeof window.autoConnectComponentPorts === "function") {
                window.autoConnectComponentPorts(g);
            }
        } catch (err) { /* 预览连线失败不阻塞 */ }
        finally {
            window.__ghostAutoConnect = false;
        }
        // 标记新增的边为预览边（半透明）
        (graph.getEdges() || []).forEach(function (e) {
            if (!before.has(e.id)) {
                try {
                    const ed = e.getData ? e.getData() : {};
                    ed.__previewEdge = true;
                    if (e.setData) e.setData(ed);
                    const view = graph.findViewByCell(e);
                    if (view && view.container) {
                        view.container.style.opacity = "0.45";
                    }
                } catch (err) { }
                window.__previewEdges.push(e);
            }
        });
    };

    // 记录鼠标位置（供幽灵首次出现定位）+ 幽灵跟随
    container.addEventListener("mousemove", e => {
        window._lastMouseLocal = graph.clientToLocal(e.clientX, e.clientY);
        const g = ghostAlive();
        if (!g) return;
        const p = window._lastMouseLocal;
        const s = g.getSize();
        g.position(
            window.snapToGridStep(p.x - s.width / 2),
            window.snapToGridStep(p.y - s.height / 2),
        );
        // 幽灵移动到新位置后，实时刷新自动连线预览（只连空端口）
        try { window.__refreshGhostAutoConnect(g); } catch (err) { }
    }, true);

    // 包装进入 / 退出放置模式：同步创建 / 移除幽灵
    const origSet = window.setPendingComponent;
    window.setPendingComponent = function (type) {
        // ★ 放置守卫可能拒绝（图纸类型不匹配）——被拒时不得创建幽灵、不得记类型
        const ok = (typeof origSet === "function") ? origSet(type) : true;
        if (ok === false) return false;
        // ★ 记录"上一次插入的元件"类型，供右键菜单「重复插入」复用
        if (type) window._lastPlacedType = type;
        window.spawnPlacementGhost(type);
        return true;
    };
    const origCancel = window.cancelPendingComponent;
    window.cancelPendingComponent = function () {
        window.__clearPreviewEdges();
        window.removePlacementGhost();
        if (typeof origCancel === "function") origCancel();
    };
})();
