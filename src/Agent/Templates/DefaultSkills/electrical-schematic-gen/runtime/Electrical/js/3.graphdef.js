// Electrical Definitions & Graph Library
// 图形库
//=========================================

// 机柜安装底板 (Backplate: 800mm × 600mm)
SYMBOL_DEFS.Panel_Backplate = {
    width: 800,
    height: 600,
    color: "#E2E8F0",
    // ★ 声明「本符号的图元与节点尺寸强相关」→ 触发 1.graph.js 的 normalizePanelPlateAttrs
    //   （在 loadDiagram 水合阶段把旧图纸的绝对坐标归一为相对定位）。
    sizeRelativeAttrs: true,
    markup: [
        { tagName: "rect", selector: "plateBody" },    // 镀锌钢板底板
        { tagName: "circle", selector: "holeTL" },    // 4 角安装孔
        { tagName: "circle", selector: "holeTR" },
        { tagName: "circle", selector: "holeBL" },
        { tagName: "circle", selector: "holeBR" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // ★ 本体跟随节点尺寸（refWidth/refHeight=100%）：安装板布局页需要把「柜内底板」
        //   与「前面板（门板）」上下排布，两者默认都是 800×600，若写死尺寸会互相压盖。
        //   改为跟随尺寸后，构建脚本可给节点传任意尺寸（如底板 920×540 / 门板 800×520）。
        plateBody: { x: 0, y: 0, refWidth: "100%", refHeight: "100%", fill: "#1E293B", stroke: "#475569", strokeWidth: 3, rx: 6 },
        // ★ 4 角安装孔 & 标题也**跟随尺寸**（否则底板改成 920×540 后，写死在 780/580 的
        //   右下两孔会飘到板外、x=400 的标题会明显偏左）。
        //   写法依据（实测 X6 v2 相对属性语义）：
        //     · refCx/refCy 只能表达「原点 + 百分比」，无法表达「宽 − 20」，且 refDx 与
        //       refCx 是**叠加**关系（920 + 900 直接飞出图外）——所以右下两孔不能靠 refCx。
        //     · refDx/refDy 是**相对参考框 corner 的 translate 位移**：数值 = corner + n，
        //       百分比 = corner + 宽/高 × n。因此把 cx/cy 归零、用 refDx:-20 / refDy:-20
        //       即可得到「宽−20 / 高−20」的角点；标题用 refDx:"-50%" 恒居中。
        //   验证：800×600 下渲染结果与旧写法（cx 780/580、x 400）逐像素一致。
        holeTL: { cx: 20, cy: 20, r: 6, fill: "#0A0E1A", stroke: "#94A3B8", strokeWidth: 0.5 },
        holeTR: { cx: 0, cy: 20, refDx: -20, r: 6, fill: "#0A0E1A", stroke: "#94A3B8", strokeWidth: 0.5 },
        holeBL: { cx: 20, cy: 0, refDy: -20, r: 6, fill: "#0A0E1A", stroke: "#94A3B8", strokeWidth: 0.5 },
        holeBR: { cx: 0, cy: 0, refDx: -20, refDy: -20, r: 6, fill: "#0A0E1A", stroke: "#94A3B8", strokeWidth: 0.5 },
        label: { text: "机柜安装底板（柜内安装面）", x: 0, refDx: "-50%", y: 30, fill: "#64748B", fontSize: 13, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 标准 35mm DIN 导轨
SYMBOL_DEFS.Panel_DinRail = {
    width: 700,
    height: 35,
    color: "#94A3B8",
    markup: [
        // 1. 导轨冷轧钢板底槽主体 (宽 700, 高 35)
        { tagName: "rect", selector: "railBody" },

        // 2. 两侧 4mm 挂扣折弯翼高光棱线 (实物图两侧凸边光影)
        { tagName: "line", selector: "lipHighlightTop" },
        { tagName: "line", selector: "lipShadowTop" },
        { tagName: "line", selector: "lipShadowBottom" },
        { tagName: "line", selector: "lipHighlightBottom" },

        // 3. 中间 27mm 凹槽底面金属拉丝暗色区 (y: 4 ~ 31)
        { tagName: "rect", selector: "grooveBed" },

        // 4.  核心特征：严格按图纸尺寸打出的冲压腰形安装槽阵列 (15×6.2mm，节距 25mm) 
        // 贯穿整根导线的连续冲压腰形孔路径 (每隔 25mm 绘制一个长 15、高 6.2 的长圆孔)
        { tagName: "path", selector: "slottedHoles" },

        // 5. 冲压孔下凹倒角金属高光条 (展现金属板冲压立体厚度感)
        { tagName: "path", selector: "slotInnerShadow" },

        // 6. 导轨激光打标丝印
        { tagName: "text", selector: "specText" }
    ],
    attrs: c => {
        // 自动生成贯穿 700mm 的标准冲压腰形孔 SVG 路径
        // 图纸参数：长 15mm, 高 6.2mm (半径 r = 3.1mm), 节距 step = 25mm, 垂直中心 y = 17.5mm
        let slotsPath = "";
        let shadowPath = "";
        const pitch = 25; // 中心距 25mm
        const slotLen = 15; // 长度 15mm
        const slotH = 6.2;  // 高度 6.2mm
        const r = slotH / 2; // 圆角半径 3.1mm
        const topY = 17.5 - r; // 14.4
        const botY = 17.5 + r; // 20.6

        // 从 x=20 开始，每隔 25mm 打一个腰形孔，共打 26 个孔
        for (let x = 20; x <= 670; x += pitch) {
            const xLeft = x;
            const xRight = x + (slotLen - 2 * r); // 直线段长度 15 - 6.2 = 8.8mm

            // 标准腰形孔路径：左半圆弧 + 顶底平线 + 右半圆弧
            slotsPath += `M ${xLeft + r} ${topY} H ${xRight + r} A ${r} ${r} 0 0 1 ${xRight + r} ${botY} H ${xLeft + r} A ${r} ${r} 0 0 1 ${xLeft + r} ${topY} `;
            // 底部 0.5px 的内壁反光高光细线
            shadowPath += `M ${xLeft + r} ${botY} H ${xRight + r} `;
        }

        return {
            // 导轨金属基体 (冷轧钢板色 #94A3B8)
            railBody: {
                x: 0, y: 0, width: 700, height: 35,
                fill: "#94A3B8", stroke: "#475569", strokeWidth: 0.5
            },

            // 两侧 4mm 折弯翼高光棱线 (y=0~4 与 y=31~35 之间)
            lipHighlightTop: { x1: 0, y1: 1, x2: 700, y2: 1, stroke: "#F1F5F9", strokeWidth: 0.5 },
            lipShadowTop: { x1: 0, y1: 4, x2: 700, y2: 4, stroke: "#64748B", strokeWidth: 0.5 },
            lipShadowBottom: { x1: 0, y1: 31, x2: 700, y2: 31, stroke: "#64748B", strokeWidth: 0.5 },
            lipHighlightBottom: { x1: 0, y1: 34, x2: 700, y2: 34, stroke: "#E2E8F0", strokeWidth: 0.5 },

            // 中间 27mm 凹槽底面 (高度从 y=4 到 y=31，略微深灰体现 7.5mm 的下沉深度感)
            grooveBed: {
                x: 0, y: 4, width: 700, height: 27,
                fill: "#7E8794", stroke: "none"
            },

            // ★ 冲压腰形孔：深邃透底暗色 (#0A0E1A 代表穿透看到底板)，外加 0.8px 冲压边框
            slottedHoles: {
                d: slotsPath,
                fill: "#0A0E1A",
                stroke: "#334155",
                strokeWidth: 0.5
            },

            // 冲压下边缘金属反光高光细丝
            slotInnerShadow: {
                d: shadowPath,
                fill: "none",
                stroke: "#CBD5E1",
                strokeWidth: 0.5,
                opacity: 0.6
            },

            // 导轨激光刻印字样 (符合实物图中间的微型防伪钢印)
            specText: {
                text: "TS35×7.5 / EN 60715 STEEL RO/ZNK",
                x: 45, y: 10,
                fill: "#CBD5E1", fontSize: 5.5, letterSpacing: "1px",
                fontFamily: "Arial", fontWeight: "bold", opacity: 0.7
            }
        };
    },
    ports: []
};

// (可选) 垂直安装 DIN 导轨 (TS35 Vertical: 宽35mm × 高700mm)
SYMBOL_DEFS.Panel_DinRail_V = {
    width: 35,
    height: 700,
    color: "#94A3B8",
    markup: [
        { tagName: "rect", selector: "railBody" },
        { tagName: "rect", selector: "grooveBed" },
        { tagName: "path", selector: "slottedHoles" }
    ],
    attrs: c => {
        let slotsPath = "";
        const pitch = 25;
        const slotLen = 15;
        const slotW = 6.2;
        const r = slotW / 2;
        const leftX = 17.5 - r;
        const rightX = 17.5 + r;

        for (let y = 20; y <= 670; y += pitch) {
            const yTop = y;
            const yBot = y + (slotLen - 2 * r);
            slotsPath += `M ${leftX} ${yTop + r} V ${yBot + r} A ${r} ${r} 0 0 0 ${rightX} ${yBot + r} V ${yTop + r} A ${r} ${r} 0 0 0 ${leftX} ${yTop + r} `;
        }

        return {
            railBody: { x: 0, y: 0, width: 35, height: 700, fill: "#94A3B8", stroke: "#475569", strokeWidth: 0.5 },
            grooveBed: { x: 4, y: 0, width: 27, height: 700, fill: "#7E8794", stroke: "none" },
            slottedHoles: { d: slotsPath, fill: "#0A0E1A", stroke: "#334155", strokeWidth: 0.5 }
        };
    },
    ports: []
};


// PVC 走线槽 (带梳齿状开口)
SYMBOL_DEFS.Panel_CableDuct = {
    width: 700, height: 40, color: "#64748B",
    markup: [
        { tagName: "rect", selector: "ductBody" },
        { tagName: "line", selector: "slots" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        ductBody: { x: 0, y: 0, width: 700, height: 40, fill: "#334155", stroke: "#1E293B", strokeWidth: 0.5 },
        slots: { x1: 10, y1: 20, x2: 690, y2: 20, stroke: "#0F172A", strokeWidth: 8, strokeDasharray: "4,6" },
        label: { text: "PVC 走线槽 (60×40)", x: 20, y: 14, fill: "#94A3B8", fontSize: 8, fontWeight: "bold" }
    }),
    ports: []
};

// 隔离开关
SYMBOL_DEFS.Graph_Switch_QS = {
    width: 70, height: 90, color: "#EF4444",
    markup: [
        { tagName: "rect", selector: "caseBody" },
        { tagName: "circle", selector: "knobBase" },
        { tagName: "rect", selector: "knobHandle" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        caseBody: { x: 0, y: 0, width: 70, height: 90, fill: "#1E1E1E", stroke: "#334155", strokeWidth: 0.5, rx: 3 },
        knobBase: { cx: 35, cy: 45, r: 18, fill: "#FACC15", stroke: "#CA8A04", strokeWidth: 0.5 },
        knobHandle: { x: 31, y: 30, width: 8, height: 30, fill: "#DC2626", stroke: "#991B1B", strokeWidth: 0.5, rx: 2 },
        label: { text: "QS1", x: 35, y: 18, fill: "#0F172A", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "63A", x: 35, y: 80, fill: "#64748B", fontSize: 8, textAnchor: "middle" }
    }),
    ports: []
};

// 单极断路器
SYMBOL_DEFS.Graph_Breaker_1P = {
    width: 27,
    height: 81,
    color: "#00A859", // 施耐德品牌绿
    markup: [
        { tagName: "rect", selector: "casing" },       // 阻燃白色外壳主体
        { tagName: "line", selector: "schneiderBar" }, // 右上角施耐德绿条
        // 上下螺丝沉孔 (距边 8mm, 中心 x=13.5)
        { tagName: "circle", selector: "screwHoleTop" },
        { tagName: "line", selector: "screwTopSlot" },
        { tagName: "circle", selector: "screwHoleBottom" },
        { tagName: "line", selector: "screwBottomSlot" },
        // 手柄操作区 (高 45mm 区间，y: 40~65)
        { tagName: "rect", selector: "handleRecess" }, // 黑色凹槽
        { tagName: "rect", selector: "visiSafeGreen" },// VisiSafe 绿色指示窗口
        { tagName: "text", selector: "offText" },      // "O-OFF"
        { tagName: "rect", selector: "handleBlack" },  // 黑色操作拨柄
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        casing: { x: 0, y: 0, width: 27, height: 81, fill: "#F8FAFC", stroke: "#475569", strokeWidth: 0.5, rx: 1.5 },
        schneiderBar: { x1: 15, y1: 22, x2: 25, y2: 22, stroke: "#00A859", strokeWidth: 0.5 },

        // 螺钉沉孔 (x=13.5, y=8 和 y=73)
        screwHoleTop: { cx: 13.5, cy: 8, r: 3.5, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwTopSlot: { x1: 11, y1: 8, x2: 16, y2: 8, stroke: "#64748B", strokeWidth: 0.5 },
        screwHoleBottom: { cx: 13.5, cy: 73, r: 3.5, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwBottomSlot: { x1: 11, y1: 73, x2: 16, y2: 73, stroke: "#64748B", strokeWidth: 0.5 },

        // 手柄与 VisiSafe 绿色分闸窗口
        handleRecess: { x: 4, y: 44, width: 19, height: 18, fill: "#1E293B", stroke: "none", rx: 1 },
        visiSafeGreen: { x: 5, y: 45, width: 17, height: 6, fill: "#00A859", stroke: "none", rx: 1 },
        offText: { text: "O", x: 13.5, y: 50, fill: "#FFFFFF", fontSize: 5, textAnchor: "middle", fontWeight: "bold" },
        handleBlack: { x: 2, y: 51, width: 23, height: 11, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 2 },

        label: { text: "QF1", x: 13.5, y: 32, fill: "#0F172A", fontSize: 8, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "C120L", x: 13.5, y: 39, fill: "#64748B", fontSize: 6, textAnchor: "middle" }
    }),
    ports: []
};

// 双极断路器
SYMBOL_DEFS.Graph_Breaker_2P = {
    width: 54,
    height: 81,
    color: "#00A859",
    markup: [
        { tagName: "rect", selector: "casing" },
        { tagName: "line", selector: "splitLine" },    // 两极中间垂直装配缝隙 (x=27)
        { tagName: "line", selector: "schneiderBar" }, // 右上角经典施耐德绿条
        // 极1 螺丝沉孔 (x=13.5)
        { tagName: "circle", selector: "screwT1" }, { tagName: "line", selector: "slotT1" },
        { tagName: "circle", selector: "screwB1" }, { tagName: "line", selector: "slotB1" },
        // 极2 螺丝沉孔 (x=40.5)
        { tagName: "circle", selector: "screwT2" }, { tagName: "line", selector: "slotT2" },
        { tagName: "circle", selector: "screwB2" }, { tagName: "line", selector: "slotB2" },
        // 两极各自的 VisiSafe 绿色状态指示窗口
        { tagName: "rect", selector: "greenWin1" }, { tagName: "text", selector: "offText1" },
        { tagName: "rect", selector: "greenWin2" }, { tagName: "text", selector: "offText2" },
        // 连贯一体的双极黑色联动操作大手柄 (图1实物特征)
        { tagName: "rect", selector: "handleBar" },
        { tagName: "text", selector: "brand" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        casing: { x: 0, y: 0, width: 54, height: 81, fill: "#F8FAFC", stroke: "#475569", strokeWidth: 0.5, rx: 2 },
        splitLine: { x1: 27, y1: 0, x2: 27, y2: 81, stroke: "#CBD5E1", strokeWidth: 0.5 },
        schneiderBar: { x1: 34, y1: 22, x2: 50, y2: 22, stroke: "#00A859", strokeWidth: 0.5 },

        // 螺丝沉孔：极1在 x=13.5，极2在 x=40.5，距上下边均为 8mm
        screwT1: { cx: 13.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotT1: { x1: 11, y1: 8, x2: 16, y2: 8, stroke: "#64748B", strokeWidth: 0.5 },
        screwB1: { cx: 13.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotB1: { x1: 11, y1: 73, x2: 16, y2: 73, stroke: "#64748B", strokeWidth: 0.5 },

        screwT2: { cx: 40.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotT2: { x1: 38, y1: 8, x2: 43, y2: 8, stroke: "#64748B", strokeWidth: 0.5 },
        screwB2: { cx: 40.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotB2: { x1: 38, y1: 73, x2: 43, y2: 73, stroke: "#64748B", strokeWidth: 0.5 },

        // VisiSafe 双极绿色窗口
        greenWin1: { x: 5, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        offText1: { text: "O-OFF", x: 13.5, y: 49.5, fill: "#FFFFFF", fontSize: 5, textAnchor: "middle", fontWeight: "bold" },
        greenWin2: { x: 32, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        offText2: { text: "O-OFF", x: 40.5, y: 49.5, fill: "#FFFFFF", fontSize: 5, textAnchor: "middle", fontWeight: "bold" },

        // 贯通双极的黑色大手柄 (实物中长达 50px，高 12px)
        handleBar: { x: 2, y: 51, width: 50, height: 12, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 2 },

        // 铭牌印刷
        brand: { text: "Schneider", x: 18, y: 23, fill: "#00A859", fontSize: 7, fontWeight: "bold" },
        label: { text: "C120L  D125", x: 18, y: 32, fill: "#0F172A", fontSize: 7, fontWeight: "bold" },
        spec: { text: "GB10963.1", x: 18, y: 39, fill: "#64748B", fontSize: 6 }
    }),
    ports: []
};

// 三极断路器
SYMBOL_DEFS.Graph_Breaker_3P = {
    width: 81,
    height: 81,
    color: "#00A859",
    markup: [
        { tagName: "rect", selector: "casing" },
        { tagName: "line", selector: "split1" }, { tagName: "line", selector: "split2" },
        { tagName: "line", selector: "schneiderBar" },
        // 三极螺丝孔 (x: 13.5, 40.5, 67.5)
        { tagName: "circle", selector: "screwT1" }, { tagName: "circle", selector: "screwT2" }, { tagName: "circle", selector: "screwT3" },
        { tagName: "circle", selector: "screwB1" }, { tagName: "circle", selector: "screwB2" }, { tagName: "circle", selector: "screwB3" },
        // 三极各自绿色指示窗
        { tagName: "rect", selector: "greenWin1" }, { tagName: "rect", selector: "greenWin2" }, { tagName: "rect", selector: "greenWin3" },
        // 贯穿三相的三极黑色大手柄
        { tagName: "rect", selector: "handleBar" },
        { tagName: "text", selector: "brand" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        casing: { x: 0, y: 0, width: 81, height: 81, fill: "#F8FAFC", stroke: "#475569", strokeWidth: 0.5, rx: 2 },
        split1: { x1: 27, y1: 0, x2: 27, y2: 81, stroke: "#CBD5E1", strokeWidth: 0.5 },
        split2: { x1: 54, y1: 0, x2: 54, y2: 81, stroke: "#CBD5E1", strokeWidth: 0.5 },
        schneiderBar: { x1: 58, y1: 22, x2: 76, y2: 22, stroke: "#00A859", strokeWidth: 0.5 },

        screwT1: { cx: 13.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwT2: { cx: 40.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwT3: { cx: 67.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },

        screwB1: { cx: 13.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwB2: { cx: 40.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwB3: { cx: 67.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },

        greenWin1: { x: 5, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        greenWin2: { x: 32, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        greenWin3: { x: 59, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },

        // 贯穿三极联动黑色大手柄 (长达 77px，厚重写实)
        handleBar: { x: 2, y: 51, width: 77, height: 12, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 2 },

        brand: { text: "Schneider", x: 32, y: 23, fill: "#00A859", fontSize: 7, fontWeight: "bold" },
        label: { text: "QF1 3P", x: 32, y: 32, fill: "#0F172A", fontSize: 8, fontWeight: "bold" },
        spec: { text: "C120L 100A", x: 32, y: 39, fill: "#64748B", fontSize: 6.5 }
    }),
    ports: []
};

// 四极断路器
SYMBOL_DEFS.Graph_Breaker_4P = {
    width: 108,
    height: 81,
    color: "#00A859",
    markup: [
        { tagName: "rect", selector: "casing" },
        { tagName: "line", selector: "split1" }, { tagName: "line", selector: "split2" }, { tagName: "line", selector: "split3" },
        { tagName: "line", selector: "schneiderBar" },
        { tagName: "circle", selector: "screwT1" }, { tagName: "circle", selector: "screwT2" }, { tagName: "circle", selector: "screwT3" }, { tagName: "circle", selector: "screwT4" },
        { tagName: "circle", selector: "screwB1" }, { tagName: "circle", selector: "screwB2" }, { tagName: "circle", selector: "screwB3" }, { tagName: "circle", selector: "screwB4" },
        { tagName: "rect", selector: "greenWin1" }, { tagName: "rect", selector: "greenWin2" }, { tagName: "rect", selector: "greenWin3" }, { tagName: "rect", selector: "greenWin4" },
        { tagName: "rect", selector: "handleBar" },
        { tagName: "text", selector: "brand" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        casing: { x: 0, y: 0, width: 108, height: 81, fill: "#F8FAFC", stroke: "#475569", strokeWidth: 0.5, rx: 2 },
        split1: { x1: 27, y1: 0, x2: 27, y2: 81, stroke: "#CBD5E1", strokeWidth: 0.5 },
        split2: { x1: 54, y1: 0, x2: 54, y2: 81, stroke: "#CBD5E1", strokeWidth: 0.5 },
        split3: { x1: 81, y1: 0, x2: 81, y2: 81, stroke: "#CBD5E1", strokeWidth: 0.5 },
        schneiderBar: { x1: 85, y1: 22, x2: 103, y2: 22, stroke: "#00A859", strokeWidth: 0.5 },

        screwT1: { cx: 13.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwT2: { cx: 40.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwT3: { cx: 67.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwT4: { cx: 94.5, cy: 8, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },

        screwB1: { cx: 13.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwB2: { cx: 40.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwB3: { cx: 67.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        screwB4: { cx: 94.5, cy: 73, r: 3.8, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },

        greenWin1: { x: 5, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        greenWin2: { x: 32, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        greenWin3: { x: 59, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },
        greenWin4: { x: 86, y: 44, width: 17, height: 7, fill: "#00A859", stroke: "none", rx: 1 },

        handleBar: { x: 2, y: 51, width: 104, height: 12, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 2 },

        brand: { text: "Schneider", x: 45, y: 23, fill: "#00A859", fontSize: 7, fontWeight: "bold" },
        label: { text: "QF1 4P (3P+N)", x: 45, y: 34, fill: "#0F172A", fontSize: 8, fontWeight: "bold" }
    }),
    ports: []
};

//交流接触器
SYMBOL_DEFS.Graph_KM_Contactor = {
    width: 45,
    height: 85,
    color: "#00A859", // 施耐德品牌绿
    markup: [
        // 1. 结构外壳
        { tagName: "path", selector: "casingWithEar" }, // 主机身带右上角挂耳

        // 2. 顶部主端子区 (1L1, 3L2, 5L3)
        { tagName: "circle", selector: "screwT1" }, { tagName: "path", selector: "crossT1" },
        { tagName: "circle", selector: "screwT2" }, { tagName: "path", selector: "crossT2" },
        { tagName: "circle", selector: "screwT3" }, { tagName: "path", selector: "crossT3" },

        // 3. 上辅助与线圈端子 (13 NO, 21 NC, A1)
        { tagName: "circle", selector: "screwA_NO1" }, { tagName: "circle", selector: "screwA_NC1" }, { tagName: "circle", selector: "screwA1" },

        // 4. 中部 TeSys 翻盖与品牌绿带 (实物核心视觉)
        { tagName: "rect", selector: "centerFlap" },     // 中部深灰半透防尘盖
        { tagName: "rect", selector: "greenBrandBar" },  // 施耐德绿装饰横条
        { tagName: "text", selector: "tesysLogo" },      // "TeSys"
        { tagName: "text", selector: "brandLogo" },      // "Schneider"
        { tagName: "text", selector: "modelText" },      // "LC1 D09"



        { tagName: "rect", selector: "aux1" },     
        { tagName: "rect", selector: "aux2" },


        // 5. 下辅助与线圈端子 (14 NO, 22 NC, A2) 及左侧二维码
        { tagName: "rect", selector: "qrCode" },         // 二维码区域
        { tagName: "circle", selector: "screwA_NO2" }, { tagName: "circle", selector: "screwA_NC2" }, { tagName: "circle", selector: "screwA2" },

        // 6. 底部主端子区 (2T1, 4T2, 6T3)
        { tagName: "circle", selector: "screwB1" }, { tagName: "path", selector: "crossB1" },
        { tagName: "circle", selector: "screwB2" }, { tagName: "path", selector: "crossB2" },
        { tagName: "circle", selector: "screwB3" }, { tagName: "path", selector: "crossB3" },

        // 7. 标注
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 机身轮廓：深灰阻燃塑料壳 (#1E293B)，顶部右侧带突出安装挂耳 (32,0 -> 40,0 -> 40,5)
        casingWithEar: {
            d: "M 0 5 L 32 5 L 32 0 L 40 0 A 2 2 0 0 1 42 2 L 42 5 L 45 5 L 45 85 L 0 85 Z",
            fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5, rx: 2
        },

        // ============ 顶部三相主端子 (y=12, 沉头螺钉带十字槽) ============
        screwT1: { cx: 10, cy: 12, r: 3.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        crossT1: { d: "M 8 12 H 12 M 10 10 V 14", stroke: "#E2E8F0", strokeWidth: 0.5 },

        screwT2: { cx: 22.5, cy: 12, r: 3.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        crossT2: { d: "M 20.5 12 H 24.5 M 22.5 10 V 14", stroke: "#E2E8F0", strokeWidth: 0.5 },

        screwT3: { cx: 35, cy: 12, r: 3.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        crossT3: { d: "M 33 12 H 37 M 35 10 V 14", stroke: "#E2E8F0", strokeWidth: 0.5 },

        // ============ 上排辅助端子 (y=24: 13NO, 21NC, A1) ============
        screwA_NO1: { cx: 18, cy: 24, r: 2.8, fill: "#334155", stroke: "#CBD5E1", strokeWidth: 0.5 },
        screwA_NC1: { cx: 27, cy: 24, r: 2.8, fill: "#334155", stroke: "#CBD5E1", strokeWidth: 0.5 },
        screwA1: { cx: 36, cy: 24, r: 2.8, fill: "#334155", stroke: "#CBD5E1", strokeWidth: 0.5 },

        // 型号印刷 (LC1 D09 位于左侧)
        modelText: { text: "LC1 D09", x: 2, y: 24, fill: "#94A3B8", fontSize: 3, textAnchor: "start",dy:0 },

        // ============ 中部 TeSys 翻盖与品牌识别区 (y: 31~57) ============
        centerFlap: { x: 2, y: 31, width: 41, height: 26, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 2 },
        // 施耐德标志性绿色横带 (高 6px)
        greenBrandBar: { x: 2, y: 31, width: 41, height: 6, fill: "#00A859", stroke: "none", rx: 1 },
        tesysLogo: { text: "", x: 5, y: 36, fill: "#FFFFFF", fontSize: 5.5, fontWeight: "bold" },
        brandLogo: { text: "", x: 39, y: 36, fill: "#FFFFFF", fontSize: 4.5, textAnchor: "end", fontWeight: "bold" },

        aux1: { x: 15, y: 40, width: 6, height: 10, fill: "#222244", stroke: "1", rx: 1 },
        aux2: { x: 24, y: 40, width: 6, height: 10, fill: "#222244", stroke: "1", rx: 1 },


        // ============ 下排辅助端子 (y=64) 与二维码 ============
        qrCode: { x: 3, y: 61, width: 7, height: 7, fill: "#CBD5E1", stroke: "#334155", strokeWidth: 0.5 },
        screwA_NO2: { cx: 18, cy: 64, r: 2.8, fill: "#334155", stroke: "#CBD5E1", strokeWidth: 0.5 },
        screwA_NC2: { cx: 27, cy: 64, r: 2.8, fill: "#334155", stroke: "#CBD5E1", strokeWidth: 0.5 },
        screwA2: { cx: 36, cy: 64, r: 2.8, fill: "#334155", stroke: "#CBD5E1", strokeWidth: 0.5 },

        // ============ 底部三相主端子 (y=76: 2T1, 4T2, 6T3) ============
        screwB1: { cx: 10, cy: 76, r: 3.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        crossB1: { d: "M 8 76 H 12 M 10 74 V 78", stroke: "#E2E8F0", strokeWidth: 0.5 },

        screwB2: { cx: 22.5, cy: 76, r: 3.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        crossB2: { d: "M 20.5 76 H 24.5 M 22.5 74 V 78", stroke: "#E2E8F0", strokeWidth: 0.5 },

        screwB3: { cx: 35, cy: 76, r: 3.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        crossB3: { d: "M 33 76 H 37 M 35 74 V 78", stroke: "#E2E8F0", strokeWidth: 0.5 },

        // 元件位号居中透明大字
        label: { text: "KM1", x: 22.5, y: 48, fill: "#E2E8F0", fontSize: 10, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "9A 220V", x: 22.5, y: 54, fill: "#64748B", fontSize: 5.5, textAnchor: "middle" }
    }),
    ports: []
};

//热过载继电器
SYMBOL_DEFS.Graph_FR_ThermalRelay_Base = {
    width: 45,
    height: 45,
    color: "#00A859",

    markup: [
        // === 热继电器本体（45×45）插在下方 ===
        { tagName: "rect", selector: "casing" },
        { tagName: "rect", selector: "frontPanel" },

        // 整定旋钮
        { tagName: "circle", selector: "dialOuter" },
        { tagName: "circle", selector: "dialInner" },
        { tagName: "line", selector: "dialPointer" },

        // STOP 红按钮
        { tagName: "rect", selector: "stopBtn" },

        // RESET 蓝旋钮
        { tagName: "circle", selector: "resetKnob" },
        { tagName: "line", selector: "resetSlot" },

        // 品牌 / 型号
        { tagName: "text", selector: "brandText" },
        { tagName: "text", selector: "modelText" },


        { tagName: "circle", selector: "auxHole1" },
        { tagName: "circle", selector: "auxHole2" },
        { tagName: "circle", selector: "auxHole3" },
        { tagName: "circle", selector: "auxHole4" },

        // === 本体底部主接线块（3 孔）===
        { tagName: "rect", selector: "botBlock" },
        { tagName: "circle", selector: "botHole1" },
        { tagName: "circle", selector: "botHole2" },
        { tagName: "circle", selector: "botHole3" },


        // 用户标签
        { tagName: "text", selector: "label" }
    ],

    attrs: c => ({

        // ================= 热继电器本体（45×45，插在附件下方）=================
        // 本体外壳：x = 0.5, y = 42, 45×45
        casing: { x: 0, y: 0, width: 45, height: 45, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5, rx: 2 },

        // 前脸面板
        frontPanel: { x: 3, y: 5, width: 39, height: 20, fill: "#334155", stroke: "#0F172A", strokeWidth: 0.5, rx: 1.5 },

        // 整定旋钮
        dialOuter: { cx: 14.5, cy: 14, r: 6.5, fill: "#0F172A", stroke: "#64748B", strokeWidth: 0.5 },
        dialInner: { cx: 14.5, cy: 14, r: 4, fill: "#1E293B", stroke: "#94A3B8", strokeWidth: 0.5 },
        dialPointer: { x1: 14.5, y1: 14, x2: 14.5, y2: 7, stroke: "#F8FAFC", strokeWidth: 0.5 },

        // STOP 红按钮
        stopBtn: { x: 24.5, y: 9, width: 6, height: 10, fill: "#DC2626", stroke: "#7F1D1D", strokeWidth: 0.5, rx: 0.8 },

        // RESET 蓝旋钮
        resetKnob: { cx: 36.5, cy: 14, r: 3.5, fill: "#3B82F6", stroke: "#1E40AF", strokeWidth: 0.5 },
        resetSlot: { x1: 34, y1: 14, x2: 39, y2: 14, stroke: "#DBEAFE", strokeWidth: 0.5 },

        // 品牌 / 型号（面板下方）
        brandText: { text: "", x: 18, y: 13, fill: "#E2E8F0", fontSize: 5, fontWeight: "bold", textAnchor: "middle", textVerticalAnchor: "middle" },
        modelText: { text: "", x: 38, y: 13, fill: "#E2E8F0", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },


        // ---- 前面辅助端子 95 96 (NC) / 97 98 (NO) ----
        auxHole1: { cx: 8, cy: 32, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        auxHole2: { cx: 18, cy: 32, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        auxHole3: { cx: 28, cy: 32, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        auxHole4: { cx: 38, cy: 32, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },

        // ================= 本体底部主接线块（3 孔）=================
        botBlock: { x: 1, y: 36, width: 43, height: 8, fill: "#475569", stroke: "#1E293B", strokeWidth: 0.5, rx: 1 },
        botHole1: { cx: 9.5, cy: 40, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        botHole2: { cx: 23, cy: 40, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        botHole3: { cx: 36.5, cy: 40, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },

        // 用户标签
        label: { text: "FR1", x: 30, y: 30, fill: "#E2E8F0", fontSize: 7, fontWeight: "bold", textAnchor: "middle", textVerticalAnchor: "middle" }
    }),

    ports: []
};

SYMBOL_DEFS.Graph_FR_ThermalRelay = {
    width: 46,
    height: 110,
    color: "#00A859",

    markup: [
        // === 安装附件底板（浅蓝金属支架）===
        { tagName: "rect", selector: "mountPlate" },

        // 附件顶部安装孔座（圆弧凸台 + Ø6.5 孔）
        { tagName: "rect", selector: "topMountBlock" },
        { tagName: "circle", selector: "topMountHole" },

        // === 附件顶部接线区（两排孔）===
        { tagName: "rect", selector: "auxTopBlock" },
        // 上排 4 孔
        { tagName: "circle", selector: "auxTopH1" },
        { tagName: "circle", selector: "auxTopH2" },
        { tagName: "circle", selector: "auxTopH3" },
        // 下排 3 孔
        { tagName: "circle", selector: "auxTopH5" },
        { tagName: "circle", selector: "auxTopH6" },
        { tagName: "circle", selector: "auxTopH7" },

        // === 热继电器本体（45×45）插在下方 ===
        { tagName: "rect", selector: "casing" },
        { tagName: "rect", selector: "frontPanel" },

        // 整定旋钮
        { tagName: "circle", selector: "dialOuter" },
        { tagName: "circle", selector: "dialInner" },
        { tagName: "line", selector: "dialPointer" },

        // STOP 红按钮
        { tagName: "rect", selector: "stopBtn" },

        // RESET 蓝旋钮
        { tagName: "circle", selector: "resetKnob" },
        { tagName: "line", selector: "resetSlot" },

        // 品牌 / 型号
        { tagName: "text", selector: "brandText" },
        { tagName: "text", selector: "modelText" },


        { tagName: "circle", selector: "auxHole1" },
        { tagName: "circle", selector: "auxHole2" },
        { tagName: "circle", selector: "auxHole3" },
        { tagName: "circle", selector: "auxHole4" },

        // === 本体底部主接线块（3 孔）===
        { tagName: "rect", selector: "botBlock" },
        { tagName: "circle", selector: "botHole1" },
        { tagName: "circle", selector: "botHole2" },
        { tagName: "circle", selector: "botHole3" },

        // === 附件底部两个 Ø6.5 安装孔 ===
        { tagName: "circle", selector: "botMountHole1" },
        { tagName: "circle", selector: "botMountHole2" },

        // 用户标签
        { tagName: "text", selector: "label" }
    ],

    attrs: c => ({
        // ================= 安装附件底板 =================
        // 浅蓝金属支架，覆盖整个高度
        mountPlate: { x: 0, y: 0, width: 46, height: 110, fill: "#BAE6FD", stroke: "#0284C7", strokeWidth: 0.5, rx: 2 },

        // 顶部安装孔座（圆弧凸台）
        topMountBlock: { x: 13, y: 0, width: 20, height: 10, fill: "#BAE6FD", stroke: "#0284C7", strokeWidth: 0.5, rx: 3 },
        topMountHole: { cx: 23, cy: 5, r: 3.2, fill: "#F0F9FF", stroke: "#0284C7", strokeWidth: 0.5 },

        // ================= 附件顶部接线区（两排孔）=================
        // 上排 4 孔 (y = 18)
        auxTopBlock: { x: 2, y: 14, width: 42, height: 26, fill: "#E0F2FE", stroke: "#0284C7", strokeWidth: 0.5, rx: 2 },
        auxTopH1: { cx: 12, cy: 20, r: 2.5, fill: "#FFFFFF", stroke: "#0284C7", strokeWidth: 0.5 },
        auxTopH2: { cx: 23, cy: 20, r: 2.5, fill: "#FFFFFF", stroke: "#0284C7", strokeWidth: 0.5 },
        auxTopH3: { cx: 34, cy: 20, r: 2.5, fill: "#FFFFFF", stroke: "#0284C7", strokeWidth: 0.5 },

        // 下排 3 孔 (y = 32)
        auxTopH5: { cx: 12, cy: 32, r: 2.5, fill: "#FFFFFF", stroke: "#0284C7", strokeWidth: 0.5 },
        auxTopH6: { cx: 23, cy: 32, r: 2.5, fill: "#FFFFFF", stroke: "#0284C7", strokeWidth: 0.5 },
        auxTopH7: { cx: 34, cy: 32, r: 2.5, fill: "#FFFFFF", stroke: "#0284C7", strokeWidth: 0.5 },

        // ================= 热继电器本体（45×45，插在附件下方）=================
        // 本体外壳：x = 0.5, y = 42, 45×45
        casing: { x: 0.5, y: 42, width: 45, height: 45, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5, rx: 2 },

        // 前脸面板
        frontPanel: { x: 3.5, y: 47, width: 39, height: 20, fill: "#334155", stroke: "#0F172A", strokeWidth: 0.5, rx: 1.5 },

        // 整定旋钮
        dialOuter: { cx: 14.5, cy: 56, r: 6.5, fill: "#0F172A", stroke: "#64748B", strokeWidth: 0.5 },
        dialInner: { cx: 14.5, cy: 56, r: 4, fill: "#1E293B", stroke: "#94A3B8", strokeWidth: 0.5 },
        dialPointer: { x1: 14.5, y1: 56, x2: 14.5, y2: 49, stroke: "#F8FAFC", strokeWidth: 0.5 },

        // STOP 红按钮
        stopBtn: { x: 24.5, y: 51, width: 6, height: 10, fill: "#DC2626", stroke: "#7F1D1D", strokeWidth: 0.5, rx: 0.8 },

        // RESET 蓝旋钮
        resetKnob: { cx: 36.5, cy: 56, r: 3.5, fill: "#3B82F6", stroke: "#1E40AF", strokeWidth: 0.5 },
        resetSlot: { x1: 34, y1: 56, x2: 39, y2: 56, stroke: "#DBEAFE", strokeWidth: 0.5 },

        // 品牌 / 型号（面板下方）
        brandText: { text: "Schneider", x: 18, y: 83, fill: "#E2E8F0", fontSize: 5, fontWeight: "bold", textAnchor: "middle", textVerticalAnchor: "middle" },
        modelText: { text: "LRN3", x: 38, y: 83, fill: "#E2E8F0", fontSize: 5, textAnchor: "end", textVerticalAnchor: "middle" },


        // ---- 前面辅助端子 95 96 (NC) / 97 98 (NO) ----
        auxHole1: { cx: 8, cy: 74, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        auxHole2: { cx: 18, cy: 74, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        auxHole3: { cx: 28, cy: 74, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        auxHole4: { cx: 38, cy: 74, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },

        // ================= 本体底部主接线块（3 孔）=================
        botBlock: { x: 1.5, y: 78, width: 43, height: 8, fill: "#475569", stroke: "#1E293B", strokeWidth: 0.5, rx: 1 },
        botHole1: { cx: 9.5, cy: 82, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        botHole2: { cx: 23, cy: 82, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },
        botHole3: { cx: 36.5, cy: 82, r: 2.5, fill: "#0F172A", stroke: "#94A3B8", strokeWidth: 0.5 },

        // ================= 附件底部两个 Ø6.5 安装孔 =================
        botMountHole1: { cx: 14, cy: 104, r: 3.2, fill: "#F0F9FF", stroke: "#0284C7", strokeWidth: 0.5 },
        botMountHole2: { cx: 32, cy: 104, r: 3.2, fill: "#F0F9FF", stroke: "#0284C7", strokeWidth: 0.5 },

        // 用户标签
        label: { text: "FR1", x: 23, y: 116, fill: "#E2E8F0", fontSize: 7, fontWeight: "bold", textAnchor: "middle", textVerticalAnchor: "middle" }
    }),

    ports: []
};

// 1P 熔断器底座带指示灯 (RT18-32: 18×80mm)
SYMBOL_DEFS.Graph_Fuse_1P = {
    width: 18, height: 80, color: "#FACC15",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "rect", selector: "cartridge" },
        { tagName: "circle", selector: "indicator" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        body: { x: 0, y: 0, width: 18, height: 80, fill: "#F1F5F9", stroke: "#475569", strokeWidth: 0.5, rx: 2 },
        cartridge: { x: 3, y: 25, width: 12, height: 32, fill: "#CBD5E1", stroke: "#94A3B8", strokeWidth: 0.5 },
        indicator: { cx: 9, cy: 41, r: 2.5, fill: "#EF4444" }, // 熔断报警红灯
        label: { text: "FU1", x: 9, y: 16, fill: "#0F172A", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 3P 熔断器组合 (54×80mm)
SYMBOL_DEFS.Graph_Fuse_3P = {
    width: 54, height: 80, color: "#FACC15",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "rect", selector: "cartridge1" },
        { tagName: "rect", selector: "cartridge2" },
        { tagName: "rect", selector: "cartridge3" },

        { tagName: "line", selector: "div1" }, { tagName: "line", selector: "div2" },
        { tagName: "circle", selector: "ind1" }, { tagName: "circle", selector: "ind2" }, { tagName: "circle", selector: "ind3" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        body: { x: 0, y: 0, width: 54, height: 80, fill: "#F1F5F9", stroke: "#475569", strokeWidth: 0.5, rx: 2 },
        cartridge1: { x: 3, y: 25, width: 12, height: 32, fill: "#CBD5E1", stroke: "#94A3B8", strokeWidth: 0.5 },
        cartridge2: { x: 21, y: 25, width: 12, height: 32, fill: "#CBD5E1", stroke: "#94A3B8", strokeWidth: 0.5 },
        cartridge3: { x: 39, y: 25, width: 12, height: 32, fill: "#CBD5E1", stroke: "#94A3B8", strokeWidth: 0.5 },

        div1: { x1: 18, y1: 0, x2: 18, y2: 80, stroke: "#CBD5E1", strokeWidth: 0.5 },
        div2: { x1: 36, y1: 0, x2: 36, y2: 80, stroke: "#CBD5E1", strokeWidth: 0.5 },
        ind1: { cx: 9, cy: 40, r: 2.5, fill: "#EF4444" },
        ind2: { cx: 27, cy: 40, r: 2.5, fill: "#EF4444" },
        ind3: { cx: 45, cy: 40, r: 2.5, fill: "#EF4444" },
        label: { text: "FU", x: 27, y: 18, fill: "#0F172A", fontSize: 10, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 导轨式熔断器底座
SYMBOL_DEFS.Graph_Fuse_Terminal = {
    width: 17,
    height: 80,
    color: "#64748B",
    markup: [
        // 1. 底部露出的银白色冲压金属 DIN 导轨弹簧卡爪 (底座金属脚)
        { tagName: "path", selector: "metalRailFoot" },

        // 2. 纯黑工程塑料主体机身 (17 × 80，顶部带斜倒角)
        { tagName: "path", selector: "casing" },

        // 3. 上部接线螺钉沉孔 (左上螺丝孔 + 右侧接线端)
        { tagName: "circle", selector: "screwHoleTop" },
        { tagName: "line", selector: "screwSlotTop" },
        { tagName: "rect", selector: "screwSlotRight" },

        // 4. 顶部中央抽拉式熔丝翻盖把手 (杠杆断开手柄)
        { tagName: "polygon", selector: "fuseLever" },
        { tagName: "circle", selector: "testProbeHole" }, // 探针孔
        { tagName: "text", selector: "brandLogo" },

        // 5. 侧下方 3 道横向散热百叶排气风槽 (实物标志性弧槽)
        { tagName: "line", selector: "vent1" },
        { tagName: "line", selector: "vent2" },
        { tagName: "line", selector: "vent3" },

        // 6. 底部接线沉孔
        { tagName: "circle", selector: "screwHoleBottom" },
        { tagName: "line", selector: "screwSlotBottom" },

        // 7. 用户自定义位号 (如 FU1) 与规格
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 底部金属导轨卡爪：在底部探出 (x: 4~13, y: 78~83，金属冷轧钢板色 #CBD5E1)
        metalRailFoot: {
            d: "M 4 78 L 4 82 A 1 1 0 0 0 5 83 L 12 83 A 1 1 0 0 0 13 82 L 13 78 Z",
            fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5
        },

        // 炭黑色主体外壳 (宽 17, 高 80，左上角和右上角带多段式阶梯折角)
        casing: {
            d: "M 0 6 L 3 3 L 3 0 L 14 0 L 14 3 L 17 6 L 17 78 L 0 78 Z",
            fill: "#1A1E21", stroke: "#0D1012", strokeWidth: 0.5
        },

        // ============ 顶部左侧沉头接线孔 (x=5.5, y=10) ============
        screwHoleTop: { cx: 5.5, cy: 10, r: 2.2, fill: "#333A40", stroke: "#1E2225", strokeWidth: 0.5 },
        screwSlotTop: { x1: 4, y1: 10, x2: 7, y2: 10, stroke: "#94A3B8", strokeWidth: 0.5 },

        // 右上接线端凹槽
        screwSlotRight: { x: 13, y: 8, width: 3.5, height: 7, fill: "#0D1012", stroke: "none" },

        // ============ 顶部中央熔丝抽拉翻盖手柄 (y: 16~35) ============
        fuseLever: {
            points: "4,18 13,18 14,34 3,34",
            fill: "#282E33", stroke: "#1A1E21", strokeWidth: 0.5
        },
        // 翻盖顶部的圆形测试插孔
        testProbeHole: { cx: 8.5, cy: 21, r: 1.2, fill: "#0D1012", stroke: "none" },
        // 手柄上的微型白色 Logo 标识
        brandLogo: {
            text: "PHOENIX", x: 8.5, y: 31,
            fill: "#CBD5E1", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial", fontWeight: "bold"
        },

        // ============ 侧面 3 道横向圆角散热通风槽 (实物特征) ============
        vent1: { x1: 4, y1: 54, x2: 13, y2: 54, stroke: "#0D1012", strokeWidth: 0.5, strokeLinecap: "round" },
        vent2: { x1: 4, y1: 58, x2: 13, y2: 58, stroke: "#0D1012", strokeWidth: 0.5, strokeLinecap: "round" },
        vent3: { x1: 5, y1: 62, x2: 12, y2: 62, stroke: "#0D1012", strokeWidth: 0.5, strokeLinecap: "round" },

        // 底部接线沉孔 (x=8.5, y=70)
        screwHoleBottom: { cx: 8.5, cy: 70, r: 2.2, fill: "#333A40", stroke: "#1E2225", strokeWidth: 0.5 },
        screwSlotBottom: { x1: 7, y1: 70, x2: 10, y2: 70, stroke: "#94A3B8", strokeWidth: 0.5 },

        // 用户位号标注 (如 FU1)
        label: {
            text: "FU1", x: 8.5, y: 44,
            fill: "#FFFFFF", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },
        spec: {
            text: "10×38", x: 8.5, y: 50,
            fill: "#94A3B8", fontSize: 4.2, textAnchor: "middle", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 中间继电器 (底座 + 透明上盖: 28×80mm)
SYMBOL_DEFS.Graph_Relay_Base = {
    width: 28, height: 80, color: "#38BDF8",
    markup: [
        { tagName: "rect", selector: "socket" },
        { tagName: "rect", selector: "transparentCase" },
        { tagName: "rect", selector: "coil" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        socket: { x: 0, y: 0, width: 28, height: 80, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5, rx: 2 },
        transparentCase: { x: 2, y: 20, width: 24, height: 40, fill: "rgba(56, 189, 248, 0.2)", stroke: "#38BDF8", strokeWidth: 0.5 },
        coil: { x: 6, y: 26, width: 16, height: 18, fill: "#F59E0B", stroke: "none", rx: 1 },
        label: { text: "KA1", x: 14, y: 14, fill: "#FFFFFF", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 时间继电器 (数显/拨码式: 30×80mm)
SYMBOL_DEFS.Graph_TimeRelay = {
    width: 30, height: 80, color: "#A855F7",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "rect", selector: "screen" },
        { tagName: "text", selector: "timeDisplay" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        body: { x: 0, y: 0, width: 30, height: 80, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5, rx: 2 },
        screen: { x: 4, y: 26, width: 22, height: 26, fill: "#0F172A", stroke: "#A855F7", strokeWidth: 0.5, rx: 1 },
        timeDisplay: { text: "9.9S", x: 15, y: 43, fill: "#EF4444", fontSize: 8, textAnchor: "middle", fontFamily: "Courier New", fontWeight: "bold" },
        label: { text: "KT1", x: 15, y: 15, fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 交换机 (带 5 个 RJ45 网络接口: 40×110mm)
SYMBOL_DEFS.Graph_Switch = {
    width: 40, height: 110, color: "#10B981",
    markup: [
        { tagName: "rect", selector: "caseBody" },
        // 5 个 RJ45 网口
        { tagName: "rect", selector: "port1" }, { tagName: "rect", selector: "port2" }, { tagName: "rect", selector: "port3" },
        { tagName: "rect", selector: "port4" }, { tagName: "rect", selector: "port5" },
        { tagName: "circle", selector: "powerLed" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        caseBody: { x: 0, y: 0, width: 40, height: 110, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 3 },
        powerLed: { cx: 20, cy: 12, r: 2, fill: "#22C55E" },
        port1: { x: 10, y: 22, width: 20, height: 12, fill: "#1E293B", stroke: "#64748B", strokeWidth: 0.5 },
        port2: { x: 10, y: 38, width: 20, height: 12, fill: "#1E293B", stroke: "#64748B", strokeWidth: 0.5 },
        port3: { x: 10, y: 54, width: 20, height: 12, fill: "#1E293B", stroke: "#64748B", strokeWidth: 0.5 },
        port4: { x: 10, y: 70, width: 20, height: 12, fill: "#1E293B", stroke: "#64748B", strokeWidth: 0.5 },
        port5: { x: 10, y: 86, width: 20, height: 12, fill: "#1E293B", stroke: "#64748B", strokeWidth: 0.5 },
        label: { text: "SW1", x: 20, y: 105, fill: "#38BDF8", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};


// 西门子 S7-200 SMART CPU ST40
SYMBOL_DEFS.Graph_PLC_ST40 = {
    width: 125,
    height: 100,
    color: "#00646E", // 青绿
    markup: [
        // 1. 主机身外壳 (深灰阻燃塑壳，带轻微圆角与侧边安装卡扣痕)
        { tagName: "rect", selector: "casing" },

        // 2. 左上角西门子经典绿色标牌
        { tagName: "rect", selector: "siemensBadge" },
        { tagName: "text", selector: "siemensText" },

        // 3. 右上角系列与型号印刷
        { tagName: "text", selector: "seriesText1" },
        { tagName: "text", selector: "seriesText2" },
        { tagName: "text", selector: "cpuModelText" },

        // 4. 中间左侧两块可翻开的端子盖板与轴槽 (y: 35~65)
        { tagName: "rect", selector: "flapLeft" },
        { tagName: "rect", selector: "flapMid" },
        { tagName: "line", selector: "hingeTop" },
        { tagName: "line", selector: "hingeBottom" },

        // 5. 中间右侧状态与 I/O LED 指示灯区
        { tagName: "rect", selector: "ledPanelBg" },
        // 系统状态灯 (RUN, STOP, ERR)
        { tagName: "rect", selector: "ledRun" },
        { tagName: "rect", selector: "ledStop" },
        { tagName: "rect", selector: "ledErr" },
        { tagName: "text", selector: "ledSysText" },
        // 数字量通道指示灯点阵阵列 (5 行微型小方点)
        { tagName: "path", selector: "ioDots" },
        { tagName: "text", selector: "ioLabels" },

        // 6. 右下角 RS485 (X20) 金属 DB9 串口底座
        { tagName: "rect", selector: "db9Cavity" },      // 安装凹槽
        { tagName: "path", selector: "db9Flange" },      // 金属法兰耳朵
        { tagName: "circle", selector: "db9NutTop" },    // 上锁紧螺母
        { tagName: "circle", selector: "db9NutBottom" }, // 下锁紧螺母
        { tagName: "path", selector: "db9Core" },        // 梯形内插座
        { tagName: "text", selector: "rs485Label" },     // 垂直标注 "RS485 X20"

        // 7. 用户自定义标签 (位号)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 主机身：西门子标志性钛灰阻燃外壳 (#383E42)，带深黑边线
        casing: {
            x: 0, y: 0, width: 125, height: 100,
            fill: "#383E42", stroke: "#1E2225", strokeWidth: 0.5, rx: 3
        },

        // ============ 左上角西门子色标 ============
        siemensBadge: {
            x: 4, y: 4, width: 22, height: 8,
            fill: "#00646E", stroke: "none", rx: 1
        },
        siemensText: {
            text: "SIEMENS", x: 15, y: 6,
            fill: "#FFFFFF", fontSize: 4.8, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 右上角型号字样 ============
        seriesText1: {
            text: "SIMATIC S7-200", x: 118, y: 6,
            fill: "#E2E8F0", fontSize: 6.5, textAnchor: "end", fontFamily: "Arial"
        },
        seriesText2: {
            text: "SMART", x: 118, y: 12,
            fill: "#E2E8F0", fontSize: 7, textAnchor: "end", fontWeight: "bold", fontFamily: "Arial"
        },
        cpuModelText: {
            text: "CPU ST40", x: 122, y: 48,
            fill: "#E2E8F0", fontSize: 4, textAnchor: "end", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 中部端子盖板与转轴线 ============
        flapLeft: {
            x: 5, y: 36, width: 35, height: 27,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        flapMid: {
            x: 42, y: 36, width: 34, height: 27,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        hingeTop: { x1: 2, y1: 34, x2: 2, y2: 40, stroke: "#1E2225", strokeWidth: 0.5 },
        hingeBottom: { x1: 2, y1: 62, x2: 2, y2: 68, stroke: "#1E2225", strokeWidth: 0.5 },

        // ============ 指示灯面板 (y: 36~63, x: 78~101) ============
        ledPanelBg: {
            x: 78, y: 36, width: 23, height: 27,
            fill: "#24282B", stroke: "#1A1D1F", strokeWidth: 0.5, rx: 1
        },
        // 运行灯、停止灯、错误灯
        ledRun: { x: 92, y: 38, width: 1.8, height: 1.8, fill: "#22C55E", stroke: "none" },
        ledStop: { x: 95, y: 38, width: 1.8, height: 1.8, fill: "#EF4444", stroke: "none" },
        ledErr: { x: 98, y: 38, width: 1.8, height: 1.8, fill: "#F59E0B", stroke: "none" },
        ledSysText: {
            text: "RUN STOP ERR", x: 96, y: 40,
            fill: "#64748B", fontSize: 1.2, textAnchor: "middle", fontFamily: "Arial"
        },
        // I/O 矩阵小亮点点位 (5 排绿色指示灯)
        ioDots: {
            d: `M 80 43 H 81 M 83 43 H 84 M 86 43 H 87 M 89 43 H 90 
                M 80 48 H 81 M 83 48 H 84 M 86 48 H 87 M 89 48 H 90 
                M 80 53 H 81 M 83 53 H 84 M 86 53 H 87 M 89 53 H 90 
                M 80 58 H 81 M 83 58 H 84 M 86 58 H 87 M 89 58 H 90`,
            stroke: "#22C55E", strokeWidth: 0.5, strokeLinecap: "square"
        },
        ioLabels: {
            text: "DIa  DIb  DQa  DQb", x: 86, y: 62,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle"
        },

        // ============ 右下角 RS485 DB9 串口 ============
        db9Cavity: {
            x: 102, y: 60, width: 19, height: 35,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        // 金属冲压法兰安装板
        db9Flange: {
            d: "M 106 63 H 117 A 3 3 0 0 1 120 66 V 89 A 3 3 0 0 1 117 92 H 106 A 3 3 0 0 1 103 89 V 66 A 3 3 0 0 1 106 63 Z",
            fill: "#8C9297", stroke: "#6E757B", strokeWidth: 0.5
        },
        // 上下螺丝孔
        db9NutTop: { cx: 111.5, cy: 66.5, r: 1.8, fill: "#475569", stroke: "#CBD5E1", strokeWidth: 0.5 },
        db9NutBottom: { cx: 111.5, cy: 88.5, r: 1.8, fill: "#475569", stroke: "#CBD5E1", strokeWidth: 0.5 },
        // DB9 经典梯形孔座 (9孔)
        db9Core: {
            d: "M 117 69 L 117 86 L 106 85 L 106 70 Z", fill: "#1E2225", stroke: "#000000", strokeWidth: 0.5 ,"stroke-linejoin":"round" ,"stroke-linecap":"round"
},
        // 垂直文字 "RS485 X20"
        rs485Label: {
            text: "RS485 X20", x: 123, y: 78,
            fill: "#94A3B8", fontSize: 3.5, textAnchor: "middle",
            transform: "rotate(90, 123, 78)"
        },

        // 位号标注 (PLC1)
        label: {
            text: "PLC1", x: 20, y: 85,
            fill: "#FFFFFF", fontSize: 13, fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: [] // 物理装配图元，不设电气连线端口，直接导轨卡扣
};

// 西门子 S7-200 SMART 扩展模块 (EM QT16)
SYMBOL_DEFS.Graph_PLC_EM_DQ16 = {
    width: 45,
    height: 100,
    color: "#00646E",
    markup: [
        // 1. 纯净机身矩形外壳 (45 × 100)
        { tagName: "rect", selector: "casing" },

        // 2. 右上角系列标识
        { tagName: "text", selector: "seriesText1" },
        { tagName: "text", selector: "seriesText2" },

        // 3. 上端子翻盖与把手槽 (y: 40~52)
        { tagName: "rect", selector: "flapTop" },
        { tagName: "line", selector: "handleTop" },

        // 4. 上组通道状态指示灯与丝印 (.0 ~ .7 + DIAG)
        { tagName: "rect", selector: "diagLed" },
        { tagName: "path", selector: "ledGroup1" },
        { tagName: "text", selector: "ledLabel1" },

        // 5. 中间型号标识 (EM QT16)
        { tagName: "text", selector: "moduleModel" },

        // 6. 下端子翻盖与把手槽 (y: 60~72)
        { tagName: "rect", selector: "flapBottom" },
        { tagName: "line", selector: "handleBottom" },

        // 7. 下组通道状态指示灯与丝印 (.0 ~ .7)
        { tagName: "path", selector: "ledGroup2" },
        { tagName: "text", selector: "ledLabel2" },

        // 8. 用户自定义位号 (如 A1 或 EM1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 主机身：西门子标志性钛灰外壳 (#383E42)，带深黑边框
        casing: {
            x: 0, y: 0, width: 45, height: 100,
            fill: "#383E42", stroke: "#1E2225", strokeWidth: 0.5, rx: 2
        },

        // ============ 右上角印刷标识 ============
        seriesText1: {
            text: "SIMATIC S7-200", x: 42, y: 11,
            fill: "#E2E8F0", fontSize: 4.2, textAnchor: "end", fontFamily: "Arial"
        },
        seriesText2: {
            text: "SMART", x: 42, y: 16,
            fill: "#E2E8F0", fontSize: 4.8, textAnchor: "end", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 上排端子翻盖与把手横杆 ============
        flapTop: {
            x: 2, y: 40, width: 41, height: 12,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        handleTop: {
            x1: 4, y1: 46, x2: 41, y2: 46,
            stroke: "#1E2225", strokeWidth: 0.5, strokeLinecap: "round"
        },

        // 上排 DIAG 诊断绿灯与 8 个输出状态微型小方灯
        diagLed: { x: 14, y: 49, width: 1.5, height: 1.5, fill: "#22C55E", stroke: "none" },
        ledGroup1: {
            d: "M 22 49 H 23 M 25 49 H 26 M 28 49 H 29 M 31 49 H 32 M 34 49 H 35 M 37 49 H 38 M 40 49 H 41",
            stroke: "#22C55E", strokeWidth: 0.5, strokeLinecap: "square"
        },
        ledLabel1: {
            text: "DIAG  .0 .1 .2 .3 .4 .5 .6 .7", x: 28, y: 53.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },

        // ============ 中部型号 ============
        moduleModel: {
            text: "EM QT16", x: 30, y: 58.5,
            fill: "#FFFFFF", fontSize: 5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 下排端子翻盖与把手横杆 ============
        flapBottom: {
            x: 2, y: 61, width: 41, height: 12,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        handleBottom: {
            x1: 4, y1: 67, x2: 41, y2: 67,
            stroke: "#1E2225", strokeWidth: 0.5, strokeLinecap: "round"
        },

        // 下排 8 个输出状态指示灯
        ledGroup2: {
            d: "M 22 70 H 23 M 25 70 H 26 M 28 70 H 29 M 31 70 H 32 M 34 70 H 35 M 37 70 H 38 M 40 70 H 41",
            stroke: "#22C55E", strokeWidth: 0.5, strokeLinecap: "square"
        },
        ledLabel2: {
            text: ".0 .1 .2 .3 .4 .5 .6 .7", x: 31, y: 74.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },

        // 用户位号标注 (如 EM1)
        label: {
            text: "EM1", x: 22.5, y: 88,
            fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 西门子 S7-200 SMART 8路模拟量输入模块 (EM AE08)
SYMBOL_DEFS.Graph_PLC_EM_AE08 = {
    width: 45,
    height: 100,
    color: "#00646E",
    markup: [
        // 1. 机身外壳 (45 × 100)
        { tagName: "rect", selector: "casing" },

        // 2. 右上角系列标识
        { tagName: "text", selector: "seriesText1" },
        { tagName: "text", selector: "seriesText2" },

        // 3. 上端子翻盖与把手横杆 (y: 40~52)
        { tagName: "rect", selector: "flapTop" },
        { tagName: "line", selector: "handleTop" },

        // 4. 上组模拟量通道指示灯与丝印 (DIAG + 0 1 2 3 AI)
        { tagName: "rect", selector: "diagLed" },
        { tagName: "path", selector: "ledGroup1" },
        { tagName: "text", selector: "ledLabel1" },

        // 5. 中部型号标识 (EM AE08)
        { tagName: "text", selector: "moduleModel" },

        // 6. 下端子翻盖与把手横杆 (y: 60~72)
        { tagName: "rect", selector: "flapBottom" },
        { tagName: "line", selector: "handleBottom" },

        // 7. 下组模拟量通道指示灯与丝印 (4 5 6 7 AI)
        { tagName: "path", selector: "ledGroup2" },
        { tagName: "text", selector: "ledLabel2" },

        // 8. 用户自定义位号 (如 EM2 或 AI1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 主机身：西门子标志性钛灰阻燃外壳 (#383E42)
        casing: {
            x: 0, y: 0, width: 45, height: 100,
            fill: "#383E42", stroke: "#1E2225", strokeWidth: 0.5, rx: 2
        },

        // ============ 右上角印刷标识 ============
        seriesText1: {
            text: "SIMATIC S7-200", x: 42, y: 11,
            fill: "#E2E8F0", fontSize: 4.2, textAnchor: "end", fontFamily: "Arial"
        },
        seriesText2: {
            text: "SMART", x: 42, y: 16,
            fill: "#E2E8F0", fontSize: 4.8, textAnchor: "end", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 上排端子翻盖与把手横杆 ============
        flapTop: {
            x: 2, y: 40, width: 41, height: 12,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        handleTop: {
            x1: 4, y1: 46, x2: 41, y2: 46,
            stroke: "#1E2225", strokeWidth: 0.5, strokeLinecap: "round"
        },

        // 上排 DIAG 诊断指示灯与 4 个模拟量通道状态点阵
        diagLed: { x: 13, y: 49, width: 1.5, height: 1.5, fill: "#22C55E", stroke: "none" },
        ledGroup1: {
            d: "M 22 49 H 23.5 M 26.5 49 H 28 M 31 49 H 32.5 M 35.5 49 H 37",
            stroke: "#22C55E", strokeWidth: 0.5, strokeLinecap: "square"
        },
        // ★ 核心特征：模拟量输入通道丝印 "DIAG | 0  1  2  3  AI |"
        ledLabel1: {
            text: "DIAG  | 0   1   2   3   AI |", x: 28, y: 53.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },

        // ============ 中部型号丝印 ============
        moduleModel: {
            text: "EM AE08", x: 30, y: 58.5,
            fill: "#FFFFFF", fontSize: 5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 下排端子翻盖与把手横杆 ============
        flapBottom: {
            x: 2, y: 61, width: 41, height: 12,
            fill: "#2E3337", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        handleBottom: {
            x1: 4, y1: 67, x2: 41, y2: 67,
            stroke: "#1E2225", strokeWidth: 0.5, strokeLinecap: "round"
        },

        // 下排 4 个通道状态指示灯点阵
        ledGroup2: {
            d: "M 22 70 H 23.5 M 26.5 70 H 28 M 31 70 H 32.5 M 35.5 70 H 37",
            stroke: "#22C55E", strokeWidth: 0.5, strokeLinecap: "square"
        },
        // ★ 核心特征：下排通道丝印 "| 4   5   6   7   AI |"
        ledLabel2: {
            text: "| 4   5   6   7   AI |", x: 30, y: 74.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },

        // 用户位号标注 (如 EM2 或 AI1)
        label: {
            text: "EM2", x: 22.5, y: 88,
            fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 开关电源
SYMBOL_DEFS.Graph_PowerSupply_24V = {
    width: 45,
    height: 90,
    color: "#06B6D4",
    markup: [
        { tagName: "rect", selector: "metalCase" },
        { tagName: "line", selector: "coolingVent1" },
        { tagName: "line", selector: "coolingVent2" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "outText" }
    ],
    attrs: c => ({
        metalCase: { x: 0, y: 0, width: 45, height: 90, fill: "#475569", stroke: "#1E293B", strokeWidth: 0.5, rx: 2 },
        coolingVent1: { x1: 8, y1: 50, x2: 37, y2: 50, stroke: "#1E293B", strokeWidth: 0.5, strokeDasharray: "4,3" },
        coolingVent2: { x1: 8, y1: 56, x2: 37, y2: 56, stroke: "#1E293B", strokeWidth: 0.5, strokeDasharray: "4,3" },
        label: { text: "PS1", x: 22.5, y: 25, fill: "#FFFFFF", fontSize: 11, textAnchor: "middle", fontWeight: "bold" },
        outText: { text: "24V 5A", x: 22.5, y: 38, fill: "#38BDF8", fontSize: 8, textAnchor: "middle" }
    }),
    ports: []
};

// 西门子 S7-200 SMART 开关电源 (PM207 24V/5A)
SYMBOL_DEFS.Graph_PowerSupply_PM207 = {
    width: 45,
    height: 100,
    color: "#00646E",
    markup: [
        // 1. 机身主体外壳 (西门子钛灰 #383E42)
        { tagName: "rect", selector: "casing" },

        // 2. 顶部 DC 24V 输出端子沉槽与 4 个压线螺丝 (+ + - -)
        { tagName: "rect", selector: "topTerminalSlot" },
        { tagName: "text", selector: "topTerminalTag" },
        { tagName: "circle", selector: "screwT1" }, { tagName: "line", selector: "slotT1" },
        { tagName: "circle", selector: "screwT2" }, { tagName: "line", selector: "slotT2" },
        { tagName: "circle", selector: "screwT3" }, { tagName: "line", selector: "slotT3" },
        { tagName: "circle", selector: "screwT4" }, { tagName: "line", selector: "slotT4" },
        { tagName: "text", selector: "polarityText" },

        // 3. 西门子品牌与型号印刷
        { tagName: "rect", selector: "siemensBadge" },
        { tagName: "text", selector: "siemensText" },
        { tagName: "text", selector: "seriesText" },
        { tagName: "text", selector: "modelText" },

        // 4. 右侧状态灯与微调旋钮
        { tagName: "circle", selector: "ledOk" },
        { tagName: "text", selector: "ledOkText" },
        { tagName: "circle", selector: "adjustPot" },
        { tagName: "line", selector: "adjustSlot" },
        { tagName: "text", selector: "adjustText1" },
        { tagName: "text", selector: "adjustText2" },

        // 5. 订货号与编号框
        { tagName: "text", selector: "orderNo" },
        { tagName: "path", selector: "gridBox" },
        { tagName: "text", selector: "gridNumbers" },

        // 6. 底部 AC 输入端子沉槽与 3 个螺丝 (L, N, PE)
        { tagName: "rect", selector: "bottomTerminalSlot" },
        { tagName: "text", selector: "bottomTerminalTag" },
        { tagName: "circle", selector: "screwB1" }, { tagName: "line", selector: "slotB1" },
        { tagName: "circle", selector: "screwB2" }, { tagName: "line", selector: "slotB2" },
        { tagName: "circle", selector: "screwB3" }, { tagName: "line", selector: "slotB3" },
        { tagName: "text", selector: "acInputText" },

        // 7. 用户自定义位号 (PS1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 机身外壳：标准 45×100，深钛灰 (#383E42)
        casing: {
            x: 0, y: 0, width: 45, height: 100,
            fill: "#383E42", stroke: "#1E2225", strokeWidth: 0.5, rx: 2
        },

        // ============ 顶部 DC 24V 输出端子槽 (y: 6~14) ============
        topTerminalTag: {
            text: "OUTPUT DC 24V/5A", x: 26, y: 5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },
        topTerminalSlot: {
            x: 14, y: 6.5, width: 25, height: 8,
            fill: "#1E2225", stroke: "none", rx: 1
        },
        // 4 个螺钉沉头沉孔 (x: 17, 23, 29, 35，带一字斜槽)
        screwT1: { cx: 17, cy: 10.5, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotT1: { x1: 15.5, y1: 12, x2: 18.5, y2: 9, stroke: "#1E2225", strokeWidth: 0.5 },

        screwT2: { cx: 23, cy: 10.5, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotT2: { x1: 21.5, y1: 12, x2: 24.5, y2: 9, stroke: "#1E2225", strokeWidth: 0.5 },

        screwT3: { cx: 29, cy: 10.5, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotT3: { x1: 27.5, y1: 12, x2: 30.5, y2: 9, stroke: "#1E2225", strokeWidth: 0.5 },

        screwT4: { cx: 35, cy: 10.5, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotT4: { x1: 33.5, y1: 12, x2: 36.5, y2: 9, stroke: "#1E2225", strokeWidth: 0.5 },

        polarityText: {
            text: "+     +     -     -", x: 26, y: 17.5,
            fill: "#CBD5E1", fontSize: 2.5, textAnchor: "middle", fontFamily: "Arial", fontWeight: "bold"
        },

        // ============ 中部西门子品牌与型号印刷 ============
        siemensBadge: {
            x: 11.5, y: 19, width: 22, height: 7,
            fill: "#00646E", stroke: "none", rx: 0.8
        },
        siemensText: {
            text: "SIEMENS", x: 22.5, y: 24.2,
            fill: "#FFFFFF", fontSize: 4.5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },
        seriesText: {
            text: "SIMATIC", x: 22.5, y: 31,
            fill: "#94A3B8", fontSize: 4.8, textAnchor: "middle", fontFamily: "Arial"
        },
        modelText: {
            text: "PM207 5A", x: 22.5, y: 36,
            fill: "#94A3B8", fontSize: 4.5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 右侧 24V OK 灯与电位器 ============
        ledOk: { cx: 35, cy: 40, r: 1.5, fill: "#22C55E", stroke: "#166534", strokeWidth: 0.5 },
        ledOkText: {
            text: "24V O.K.", x: 35, y: 44.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },

        adjustPot: { cx: 35, cy: 50, r: 2.5, fill: "#1E2225", stroke: "#475569", strokeWidth: 0.5 },
        adjustSlot: { x1: 33.5, y1: 50, x2: 36.5, y2: 50, stroke: "#CBD5E1", strokeWidth: 0.5 },
        adjustText1: {
            text: "ADJUST", x: 35, y: 55,
            fill: "#64748B", fontSize: 2, textAnchor: "middle", fontFamily: "Arial"
        },
        adjustText2: {
            text: "22,8...26,4V", x: 35, y: 58,
            fill: "#64748B", fontSize: 1.8, textAnchor: "middle", fontFamily: "Arial"
        },

        // ============ 订货号与 1~5 标号框 ============
        orderNo: {
            text: "6ES7288-0ED10-0AA0", x: 22.5, y: 64,
            fill: "#64748B", fontSize: 2.5, textAnchor: "middle", fontFamily: "Arial"
        },
        gridBox: {
            d: "M 15 65.5 H 35 V 70.5 H 15 Z M 19 65.5 V 70.5 M 23 65.5 V 70.5 M 27 65.5 V 70.5 M 31 65.5 V 70.5",
            stroke: "#64748B", strokeWidth: 0.5, fill: "none"
        },
        gridNumbers: {
            text: "1   2   3   4   5", x: 25, y: 69.5,
            fill: "#64748B", fontSize: 2.6, textAnchor: "middle", fontFamily: "Arial"
        },

        // ============ 底部 AC 100-240V 输入端子槽 (y: 83~91) ============
        acInputText: {
            text: "L       N      PE", x: 27, y: 81.5,
            fill: "#CBD5E1", fontSize: 2.5, textAnchor: "middle", fontFamily: "Arial", fontWeight: "bold"
        },
        bottomTerminalSlot: {
            x: 16, y: 83, width: 22, height: 8,
            fill: "#1E2225", stroke: "none", rx: 1
        },
        // 3 个螺钉沉头孔 (x: 19.5, 27, 34.5)
        screwB1: { cx: 19.5, cy: 87, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotB1: { x1: 18, y1: 88.5, x2: 21, y2: 85.5, stroke: "#1E2225", strokeWidth: 0.5 },

        screwB2: { cx: 27, cy: 87, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotB2: { x1: 25.5, y1: 88.5, x2: 28.5, y2: 85.5, stroke: "#1E2225", strokeWidth: 0.5 },

        screwB3: { cx: 34.5, cy: 87, r: 2.2, fill: "#8C9297", stroke: "#475569", strokeWidth: 0.5 },
        slotB3: { x1: 33, y1: 88.5, x2: 36, y2: 85.5, stroke: "#1E2225", strokeWidth: 0.5 },

        bottomTerminalTag: {
            text: "INPUT AC 100-240V 50/60Hz", x: 27, y: 94.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "middle", fontFamily: "Arial"
        },

        // 用户位号标注 (PS1)
        label: {
            text: "PS1", x: 7, y: 88,
            fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 西门子 SITOP PSU2200 24V/20A 大功率电源
SYMBOL_DEFS.Graph_PowerSupply_SITOP = {
    width: 56,
    height: 123,
    color: "#06B6D4",
    markup: [
        // 1. 金属机身外壳与银白铝合金两侧包边
        { tagName: "rect", selector: "casing" },
        { tagName: "line", selector: "sideBorderL" },
        { tagName: "line", selector: "sideBorderR" },

        // 2. 顶部重载输出端子 (4位大端子: +1, +2, -1, -2)
        { tagName: "text", selector: "outPolarity" },
        { tagName: "rect", selector: "topSlot" },
        { tagName: "circle", selector: "screwT1" }, { tagName: "path", selector: "crossT1" },
        { tagName: "circle", selector: "screwT2" }, { tagName: "path", selector: "crossT2" },
        { tagName: "circle", selector: "screwT3" }, { tagName: "path", selector: "crossT3" },
        { tagName: "circle", selector: "screwT4" }, { tagName: "path", selector: "crossT4" },
        { tagName: "line", selector: "divLineT1" },
        { tagName: "text", selector: "tagOutput" },
        { tagName: "line", selector: "divLineT2" },

        // 3. 左侧标志性垂直框与文字 "SITOP PSU2200"
        { tagName: "path", selector: "sitopSideBox" },
        { tagName: "text", selector: "sitopText" },

        // 4. 西门子品牌字样 "SIEMENS"
        { tagName: "text", selector: "siemensText" },

        // 5. 右侧电压微调旋钮与状态指示灯
        { tagName: "circle", selector: "knobBase" },
        { tagName: "path", selector: "knobCross" },
        { tagName: "text", selector: "knobText" },
        { tagName: "circle", selector: "ledDcOk" },
        { tagName: "text", selector: "ledDcOkText" },

        // 6. 中间二维码、参数与订货号
        { tagName: "text", selector: "paramText" },
        { tagName: "rect", selector: "qrCode" },
        { tagName: "path", selector: "gridBox" },
        { tagName: "text", selector: "orderNo" },
        { tagName: "rect", selector: "labelArea" }, // 空白标签框

        // 7. 底部交流输入端子区 (3位大端子: L1, N, PE)
        { tagName: "line", selector: "divLineB1" },
        { tagName: "text", selector: "tagInput" },
        { tagName: "line", selector: "divLineB2" },
        { tagName: "rect", selector: "bottomSlot" },
        { tagName: "circle", selector: "screwB1" }, { tagName: "path", selector: "crossB1" },
        { tagName: "circle", selector: "screwB2" }, { tagName: "path", selector: "crossB2" },
        { tagName: "circle", selector: "screwB3" }, { tagName: "path", selector: "crossB3" },
        { tagName: "text", selector: "acPinLabels" },

        // 8. 用户位号标注 (PS2)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 机身外壳：标准 56×123，深色金属质感钛灰黑 (#3F454A)
        casing: {
            x: 0, y: 0, width: 56, height: 123,
            fill: "#3F454A", stroke: "#24282B", strokeWidth: 0.5, rx: 1
        },
        // 左右银白铝合金阳极氧化包边
        sideBorderL: { x1: 1, y1: 0, x2: 1, y2: 123, stroke: "#E2E8F0", strokeWidth: 0.5 },
        sideBorderR: { x1: 55, y1: 0, x2: 55, y2: 123, stroke: "#E2E8F0", strokeWidth: 0.5 },

        // ============ 顶部 4 位大电流端子区 ============
        outPolarity: {
            text: "+1   +2   -1   -2", x: 28, y: 6.5,
            fill: "#CBD5E1", fontSize: 3.5, textAnchor: "middle", fontFamily: "Arial", fontWeight: "bold"
        },
        topSlot: {
            x: 10, y: 8, width: 36, height: 12,
            fill: "#1E2225", stroke: "#2A3035", strokeWidth: 0.5, rx: 1
        },
        // 4 个带一字十字沉头螺孔 (x: 14.5, 23.5, 32.5, 41.5)
        screwT1: { cx: 14.5, cy: 14, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT1: { d: "M 12.5 14 H 16.5 M 14.5 12 V 16", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwT2: { cx: 23.5, cy: 14, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT2: { d: "M 21.5 14 H 25.5 M 23.5 12 V 16", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwT3: { cx: 32.5, cy: 14, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT3: { d: "M 30.5 14 H 34.5 M 32.5 12 V 16", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwT4: { cx: 41.5, cy: 14, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT4: { d: "M 39.5 14 H 43.5 M 41.5 12 V 16", stroke: "#CBD5E1", strokeWidth: 0.5 },

        divLineT1: { x1: 3, y1: 23, x2: 17, y2: 23, stroke: "#7A828A", strokeWidth: 0.5 },
        tagOutput: {
            text: "OUTPUT DC 24V/20A", x: 28, y: 24,
            fill: "#CBD5E1", fontSize: 2.6, textAnchor: "middle", fontFamily: "Arial"
        },
        divLineT2: { x1: 39, y1: 23, x2: 53, y2: 23, stroke: "#7A828A", strokeWidth: 0.5 },

        // ============ 左侧标志性垂直框与 "SITOP PSU2200" ============
        sitopSideBox: {
            d: "M 9 27 H 5 V 95 H 9", fill: "none", stroke: "#7A828A", strokeWidth: 0.5
        },
        sitopText: {
            text: "SITOP PSU2200", x: 7, y: 61,
            fill: "#E2E8F0", fontSize: 5, textAnchor: "middle", fontFamily: "Arial", fontWeight: "bold",
            transform: "rotate(-90, 7, 61)"
        },

        // ============ 西门子标牌 ============
        siemensText: {
            text: "SIEMENS", x: 29, y: 31,
            fill: "#FFFFFF", fontSize: 5.5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 右侧电压微调旋钮与状态灯 ============
        knobBase: { cx: 44, cy: 37, r: 3.2, fill: "#1D4ED8", stroke: "#1E2225", strokeWidth: 0.5 },
        knobCross: { d: "M 42 37 H 46 M 44 35 V 39", stroke: "#FACC15", strokeWidth: 0.5 }, // 十字电位器
        knobText: {
            text: "24......\n28V", x: 49, y: 36,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "start", fontFamily: "Arial"
        },

        ledDcOk: { cx: 44, cy: 45, r: 1.8, fill: "#22C55E", stroke: "#166534", strokeWidth: 0.5 },
        ledDcOkText: {
            text: "DC\nO.K.", x: 49, y: 44.5,
            fill: "#94A3B8", fontSize: 2.2, textAnchor: "start", fontFamily: "Arial"
        },

        // ============ 中间二维码与参数 ============
        paramText: {
            text: "DC24V/20A", x: 20, y: 56,
            fill: "#CBD5E1", fontSize: 3.5, textAnchor: "start", fontFamily: "Arial"
        },
        qrCode: {
            x: 20, y: 59, width: 9, height: 9,
            fill: "#CBD5E1", stroke: "#24282B", strokeWidth: 0.5
        },
        gridBox: {
            d: "M 20 70 H 35 V 74 H 20 Z M 23 70 V 74 M 26 70 V 74 M 29 70 V 74 M 32 70 V 74",
            stroke: "#7A828A", strokeWidth: 0.5, fill: "none"
        },

        orderNo: {
            text: "6EP3336-\n3SA00-0AY0", x: 20, y: 81,
            fill: "#CBD5E1", fontSize: 3.2, textAnchor: "start", fontFamily: "Arial"
        },
        labelArea: {
            x: 20, y: 86, width: 15, height: 10,
            fill: "none", stroke: "#7A828A", strokeWidth: 0.5
        },

        // ============ 底部 3 位 AC 输入端子槽 (y: 102~114) ============
        divLineB1: { x1: 3, y1: 101, x2: 17, y2: 101, stroke: "#7A828A", strokeWidth: 0.5 },
        tagInput: {
            text: "INPUT AC 100V/240V", x: 28, y: 102,
            fill: "#CBD5E1", fontSize: 2.6, textAnchor: "middle", fontFamily: "Arial"
        },
        divLineB2: { x1: 39, y1: 101, x2: 53, y2: 101, stroke: "#7A828A", strokeWidth: 0.5 },

        bottomSlot: {
            x: 14, y: 104, width: 28, height: 12,
            fill: "#1E2225", stroke: "#2A3035", strokeWidth: 0.5, rx: 1
        },
        // 3 个螺孔 (x: 18.5, 28, 37.5)
        screwB1: { cx: 18.5, cy: 110, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB1: { d: "M 16.5 110 H 20.5 M 18.5 108 V 112", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwB2: { cx: 28, cy: 110, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB2: { d: "M 26 110 H 30 M 28 108 V 112", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwB3: { cx: 37.5, cy: 110, r: 3.2, fill: "#5A626A", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB3: { d: "M 35.5 110 H 39.5 M 37.5 108 V 112", stroke: "#CBD5E1", strokeWidth: 0.5 },

        acPinLabels: {
            text: "L1       N       PE", x: 28, y: 119.5,
            fill: "#CBD5E1", fontSize: 3.2, textAnchor: "middle", fontFamily: "Arial", fontWeight: "bold"
        },

        // 用户自定义位号 (PS2)
        label: {
            text: "PS2", x: 7, y: 108,
            fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 1. 控制柜前面板 (Door Panel: 800mm × 600mm)
SYMBOL_DEFS.Panel_Door = {
    width: 800,
    height: 600,
    color: "#64748B",
    // ★ 同 Panel_Backplate：门锁 / 标题随尺寸走，需触发旧图迁移。
    sizeRelativeAttrs: true,
    markup: [
        { tagName: "rect", selector: "doorBody" },    // 喷塑钢板门板
        { tagName: "rect", selector: "innerFrame" },  // 门内压框
        { tagName: "circle", selector: "lockHole" },  // 工业门锁孔
        { tagName: "rect", selector: "lockKey" },     // 门锁转舌把手
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // ★ 本体与内框跟随节点尺寸（同 Panel_Backplate）：安装板布局页里门板按
        //   「前面板安装区」的条状区域呈现，高度由构建脚本按需给出。
        doorBody: { x: 0, y: 0, refWidth: "100%", refHeight: "100%", fill: "#1E222A", stroke: "#334155", strokeWidth: 3, rx: 4 },
        innerFrame: { x: 0, y: 0, refWidth: "100%", refHeight: "100%", fill: "none", stroke: "#2A303C", strokeWidth: 0.5, strokeDasharray: "8,4" },
        // 右侧门锁位置（★ 同 Panel_Backplate：锁孔/锁舌随尺寸走，
        //   refDx 数值 = corner + n；refDy 百分比 = corner + 高 × n → "-50%" 即垂直居中。
        //   旧写法写死 cy:300，门板高 520 时锁孔会明显偏下 40px。）
        lockHole: { cx: 0, cy: 0, refDx: -40, refDy: "-50%", r: 12, fill: "#0F172A", stroke: "#64748B", strokeWidth: 0.5 },
        lockKey: { x: 0, y: -8, refDx: -43, refDy: "-50%", width: 6, height: 16, fill: "#CBD5E1", stroke: "none", rx: 1 },
        label: { text: "控制柜门板（前面板操作面）", x: 0, refDx: "-50%", y: 35, fill: "#64748B", fontSize: 13, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 2. Φ22mm 平头启动/停止按钮 (LA39-A11 / 绿色启动, 尺寸: 32×32mm)
SYMBOL_DEFS.Graph_Button_NO = {
    width: 32,
    height: 32,
    color: "#22C55E",
    markup: [
        { tagName: "circle", selector: "bezelMetal" },   // 外层金属压圈 (高光银白)
        { tagName: "circle", selector: "bezelShadow" },  // 黑色内倒角
        { tagName: "circle", selector: "buttonCore" },   // 绿色按键主体
        { tagName: "circle", selector: "innerGlow" },    // 塑料半透反光圈
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 金属外圈 (直径 30mm)
        bezelMetal: { cx: 16, cy: 16, r: 15, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
        bezelShadow: { cx: 16, cy: 16, r: 13, fill: "#1E293B", stroke: "none" },
        // 绿色启动核心键帽 (直径 22mm)
        buttonCore: { cx: 16, cy: 16, r: 11, fill: "#16A34A", stroke: "#15803D", strokeWidth: 0.5 },
        innerGlow: { cx: 16, cy: 16, r: 9.5, fill: "none", stroke: "rgba(255,255,255,0.3)", strokeWidth: 0.5 },
        label: { text: "SB1", x: 16, y: 19.5, fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial" }
    }),
    ports: []
};

// 红色停止平头按钮
SYMBOL_DEFS.Graph_Button_NC = {
    width: 32,
    height: 32,
    color: "#EF4444",
    markup: [
        { tagName: "circle", selector: "bezelMetal" },
        { tagName: "circle", selector: "bezelShadow" },
        { tagName: "circle", selector: "buttonCore" },
        { tagName: "circle", selector: "innerGlow" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        bezelMetal: { cx: 16, cy: 16, r: 15, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
        bezelShadow: { cx: 16, cy: 16, r: 13, fill: "#1E293B", stroke: "none" },
        buttonCore: { cx: 16, cy: 16, r: 11, fill: "#DC2626", stroke: "#B91C1C", strokeWidth: 0.5 },
        innerGlow: { cx: 16, cy: 16, r: 9.5, fill: "none", stroke: "rgba(255,255,255,0.3)", strokeWidth: 0.5 },
        label: { text: "SB2", x: 16, y: 19.5, fill: "#FFFFFF", fontSize: 9, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial" }
    }),
    ports: []
};

// 3. Φ22mm 信号指示灯 (AD16 系列 / 亮黄色, 尺寸: 30×30mm)
SYMBOL_DEFS.Graph_PilotLight_Red = {
    width: 30,
    height: 30,
    color: "#FACC15",
    markup: [
        { tagName: "circle", selector: "bezel" },       // 金属高亮外框
        { tagName: "circle", selector: "lensBody" },    // 聚光透镜主体
        { tagName: "circle", selector: "lensRing1" },   // 导光同心圆环 1
        { tagName: "circle", selector: "lensRing2" },   // 导光同心圆环 2
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        bezel: { cx: 15, cy: 15, r: 14, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        lensBody: { cx: 15, cy: 15, r: 11.5, fill: "#DC2626", stroke: "#CA8A04", strokeWidth: 0.5 },
        lensRing1: { cx: 15, cy: 15, r: 8, fill: "none", stroke: "rgba(255,255,255,0.4)", strokeWidth: 0.5 },
        lensRing2: { cx: 15, cy: 15, r: 4.5, fill: "none", stroke: "rgba(255,255,255,0.5)", strokeWidth: 0.5 },
        label: { text: "HL1", x: 15, y: 18.5, fill: "#0F172A", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

SYMBOL_DEFS.Graph_PilotLight_Green = {
    width: 30,
    height: 30,
    color: "#FACC15",
    markup: [
        { tagName: "circle", selector: "bezel" },       // 金属高亮外框
        { tagName: "circle", selector: "lensBody" },    // 聚光透镜主体
        { tagName: "circle", selector: "lensRing1" },   // 导光同心圆环 1
        { tagName: "circle", selector: "lensRing2" },   // 导光同心圆环 2
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        bezel: { cx: 15, cy: 15, r: 14, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        lensBody: { cx: 15, cy: 15, r: 11.5, fill: "#16A34A", stroke: "#CA8A04", strokeWidth: 0.5 },
        lensRing1: { cx: 15, cy: 15, r: 8, fill: "none", stroke: "rgba(255,255,255,0.4)", strokeWidth: 0.5 },
        lensRing2: { cx: 15, cy: 15, r: 4.5, fill: "none", stroke: "rgba(255,255,255,0.5)", strokeWidth: 0.5 },
        label: { text: "HL1", x: 15, y: 18.5, fill: "#0F172A", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

SYMBOL_DEFS.Graph_PilotLight_Yellow = {
    width: 30,
    height: 30,
    color: "#FACC15",
    markup: [
        { tagName: "circle", selector: "bezel" },       // 金属高亮外框
        { tagName: "circle", selector: "lensBody" },    // 聚光透镜主体
        { tagName: "circle", selector: "lensRing1" },   // 导光同心圆环 1
        { tagName: "circle", selector: "lensRing2" },   // 导光同心圆环 2
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        bezel: { cx: 15, cy: 15, r: 14, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        lensBody: { cx: 15, cy: 15, r: 11.5, fill: "#EAB308", stroke: "#CA8A04", strokeWidth: 0.5 },
        lensRing1: { cx: 15, cy: 15, r: 8, fill: "none", stroke: "rgba(255,255,255,0.4)", strokeWidth: 0.5 },
        lensRing2: { cx: 15, cy: 15, r: 4.5, fill: "none", stroke: "rgba(255,255,255,0.5)", strokeWidth: 0.5 },
        label: { text: "HL1", x: 15, y: 18.5, fill: "#0F172A", fontSize: 8, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// Φ40mm 急停旋转复位按钮 (E-Stop)
SYMBOL_DEFS.Graph_Button_EStop = {
    width: 44,
    height: 44,
    color: "#EF4444",
    markup: [
        { tagName: "circle", selector: "baseFlange" },   // 金属安装底圈
        { tagName: "circle", selector: "knurlEdge" },   // 蘑菇头外缘细滚花齿槽
        { tagName: "circle", selector: "mushroomCap" },
        // 3. 内部同心装饰凹槽圆
        { tagName: "circle", selector: "innerGroove" },
        // 4.  绝对三等分顺时针旋转箭头 (基准组 + 120°旋转 + 240°旋转) 
        { tagName: "path", selector: "arrowGroup1" },
        { tagName: "path", selector: "arrowGroup2" },
        { tagName: "path", selector: "arrowGroup3" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => {
        // 单个标准弧形箭头路径数据：
        // 轨道圆心 (22, 22)，半径 R = 11
        // 起点 A (13.0, 15.7)，顺时针画弧到终点 B (24.9, 11.3)
        // 箭头尖端在 (24.9, 11.3)，两翼倒刺分别回退到 (21.5, 9.0) 和 (22.5, 14.5)
        const singleArrowD = "M 13.0 15.7 A 11 11 0 0 1 24.9 11.3 M 21.5 9.0 L 24.9 11.3 L 22.5 14.5";

        return {
            baseFlange: { cx: 22, cy: 22, r: 21, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
            // 外围防滑滚花齿纹 (虚线圆)
            knurlEdge: { cx: 22, cy: 22, r: 20, fill: "#DC2626", stroke: "#B91C1C", strokeWidth: 0.5, strokeDasharray: "2,1" },

            // 红色蘑菇头主盖面 (半径 18.5)
            mushroomCap: { cx: 22, cy: 22, r: 18.5, fill: "#DC2626", stroke: "#991B1B", strokeWidth: 0.5 },

            // 盖面上同心深色细装饰槽 (半径 14)
            innerGroove: { cx: 22, cy: 22, r: 14, fill: "none", stroke: "rgba(0,0,0,0.15)", strokeWidth: 0.5 },

            // ★ 箭头 1：基准角度 (0°)
            arrowGroup1: {
                d: singleArrowD,
                fill: "none",
                stroke: "#991B1B",
                strokeWidth: 0.5,
                strokeLinecap: "round",
                strokeLinejoin: "round"
            },

            // ★ 箭头 2：以圆心 (22, 22) 为基准旋转 120° (绝对三等分！)
            arrowGroup2: {
                d: singleArrowD,
                fill: "none",
                stroke: "#991B1B",
                strokeWidth: 0.5,
                strokeLinecap: "round",
                strokeLinejoin: "round",
                transform: "rotate(120, 22, 22)"
            },

            // ★ 箭头 3：以圆心 (22, 22) 为基准旋转 240° (绝对三等分！)
            arrowGroup3: {
                d: singleArrowD,
                fill: "none",
                stroke: "#991B1B",
                strokeWidth: 0.5,
                strokeLinecap: "round",
                strokeLinejoin: "round",
                transform: "rotate(240, 22, 22)"
            },

            label: { text: "ES1", x: 22, y: 41, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" }
        };
    },
    ports: []
};

// 5. Φ22mm 旋钮选择开关 (Selector Switch / LA39-A)
SYMBOL_DEFS.Graph_Switch_Selector = {
    width: 40,
    height: 40,
    color: "#0F172A",
    markup: [
        // 1. 双层金属外框 (高光金属压圈 + 倒角阴影)
        { tagName: "circle", selector: "bezelOuter" },
        { tagName: "circle", selector: "bezelInner" },
        // 2. 黑色旋转底盘 (内嵌，不越界)
        { tagName: "circle", selector: "rotaryDial" },
        // 3. 人体工学倾斜操作手柄 (严格内聚在圆内，长 26px, 宽 9px, 倾斜 45°)
        { tagName: "rect", selector: "leverBody" },
        // 4. 手柄顶部的白色高亮导向指示条
        { tagName: "line", selector: "pointerLine" },
        // 5. 标牌文字
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 外层银白金属圈 (圆心 20,20, 半径 19)
        bezelOuter: { cx: 20, cy: 20, r: 19, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        bezelInner: { cx: 20, cy: 20, r: 16.5, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },

        // 黑色核心旋转盘 (半径 14)
        rotaryDial: { cx: 20, cy: 20, r: 14, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5 },

        // ★ 核心修复：手柄采用矩形带圆角，中心刚好在 (20,20)，长24, 宽8，以自身中心顺时针倾斜 45°！
        // 几何保证：最大对角距 24/2 = 12 < 14(内盘半径)，绝对 100% 锁在圆框内！
        leverBody: {
            x: 16, y: 8, width: 8, height: 24,
            fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5, rx: 3,
            transform: "rotate(-45, 30, 15)"
        },

        // 手柄中央的白色指示条 (长 16px，同样倾斜 45°)
        pointerLine: {
            x1: 20, y1: 12, x2: 20, y2: 24,
            stroke: "#FFFFFF", strokeWidth: 0.5, strokeLinecap: "round",
            transform: "rotate(-45, 30, 15)"
        },

        label: { text: "SA1", x: 20, y: 38, fill: "#64748B", fontSize: 7, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 导轨式五孔插座 (EA9XN5210: 35mm × 82mm)
SYMBOL_DEFS.Graph_Socket = {
    width: 35,
    height: 82,
    color: "#00A859", // 施耐德品牌绿
    markup: [
        // 1. 纯白阻燃底壳 (35 × 82)
        { tagName: "rect", selector: "baseBody" },

        // 2. 顶部接线螺丝沉孔 (1 个中心螺孔，接 L)
        { tagName: "circle", selector: "screwTop" },
        { tagName: "line", selector: "slotTop" },

        // 3. 中部凸起的插座操作面板 (y: 20~66)
        { tagName: "rect", selector: "plugPanel" },
        { tagName: "line", selector: "schneiderBar" },
        { tagName: "text", selector: "brand" },

        // 4. 标准五孔插孔群 (深黑镂空插孔)
        // (A) 上二扁插孔 (两个垂直细孔)
        { tagName: "rect", selector: "hole2P_L" },
        { tagName: "rect", selector: "hole2P_R" },
        // (B) 下三孔地线插孔 (中间垂直接地扁孔)
        { tagName: "rect", selector: "holeGround" },
        // (C) 下三孔左右斜扁插孔 (八字倾斜)
        { tagName: "line", selector: "hole3P_L" },
        { tagName: "line", selector: "hole3P_R" },

        // 5. 铭牌文字 (Easy9 / 10A / EA9XN5210)
        { tagName: "text", selector: "seriesText" },
        { tagName: "text", selector: "ratingText" },
        { tagName: "text", selector: "modelText" },

        // 6. 底部接线螺丝沉孔 (2 个对称螺孔，接 N 和 PE)
        { tagName: "circle", selector: "screwB1" }, { tagName: "line", selector: "slotB1" },
        { tagName: "circle", selector: "screwB2" }, { tagName: "line", selector: "slotB2" },

        // 7. 用户自定义位号 (如 XS1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 底壳：工程阻燃白 (#F8FAFC)，外轮廓带深灰细线
        baseBody: {
            x: 0, y: 0, width: 35, height: 82,
            fill: "#F8FAFC", stroke: "#475569", strokeWidth: 0.5, rx: 2
        },

        // ============ 顶部螺丝沉孔 (x=17.5, y=10) ============
        screwTop: { cx: 17.5, cy: 10, r: 3.5, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotTop: { x1: 15, y1: 10, x2: 20, y2: 10, stroke: "#64748B", strokeWidth: 0.5 },

        // ============ 中部凸起插座面板 (宽 31, 高 46) ============
        plugPanel: {
            x: 2, y: 20, width: 31, height: 46,
            fill: "#FFFFFF", stroke: "#94A3B8", strokeWidth: 0.5, rx: 1.5
        },
        // 施耐德标志性绿条 (右上角)
        schneiderBar: { x1: 19, y1: 23, x2: 30, y2: 23, stroke: "#00A859", strokeWidth: 0.5 },
        brand: { text: "Schneider", x: 11, y: 24, fill: "#00A859", fontSize: 4.2, fontWeight: "bold" },

        // ============ 标准五孔插座插孔 (深黑 #0F172A) ============
        // 上二扁插孔 (长 5px, 宽 1.5px)
        hole2P_L: { x: 15.5, y: 28, width: 1.6, height: 5.5, fill: "#0F172A", stroke: "none", rx: 0.5 },
        hole2P_R: { x: 23.5, y: 28, width: 1.6, height: 5.5, fill: "#0F172A", stroke: "none", rx: 0.5 },

        // 下三孔接地垂直孔 (居中 x=19.5, y: 34~40)
        holeGround: { x: 19.2, y: 34.5, width: 1.6, height: 5.5, fill: "#0F172A", stroke: "none", rx: 0.5 },

        // 下三孔左右八字倾斜插孔 (倾斜 30° 倒八字)
        hole3P_L: { x1: 14.5, y1: 45, x2: 17.5, y2: 49.5, stroke: "#0F172A", strokeWidth: 0.5, strokeLinecap: "round" },
        hole3P_R: { x1: 25.5, y1: 45, x2: 22.5, y2: 49.5, stroke: "#0F172A", strokeWidth: 0.5, strokeLinecap: "round" },

        // 铭牌参数
        seriesText: { text: "Easy9", x: 8, y: 35.5, fill: "#334155", fontSize: 4, fontWeight: "bold" },
        ratingText: { text: "10A", x: 8, y: 40.5, fill: "#0F172A", fontSize: 4.5, fontWeight: "bold" },
        modelText: { text: "EA9XN5210", x: 8, y: 44.5, fill: "#64748B", fontSize: 3.2 },

        // ============ 底部螺丝沉孔 (x: 10, 25, y: 73) ============
        screwB1: { cx: 10, cy: 73, r: 3.5, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotB1: { x1: 7.5, y1: 73, x2: 12.5, y2: 73, stroke: "#64748B", strokeWidth: 0.5 },

        screwB2: { cx: 25, cy: 73, r: 3.5, fill: "#E2E8F0", stroke: "#94A3B8", strokeWidth: 0.5 },
        slotB2: { x1: 22.5, y1: 73, x2: 27.5, y2: 73, stroke: "#64748B", strokeWidth: 0.5 },

        // 用户位号标注 (如 XS1)
        label: {
            text: "XS1", x: 17.5, y: 62,
            fill: "#334155", fontSize: 8, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 中间继电器底座 (PYF08A / 8脚DIN导轨插座: 22mm × 75mm)
SYMBOL_DEFS.Graph_Relay_Base = {
    width: 22,
    height: 75,
    color: "#64748B",
    markup: [
        // 1. 底部露出的红色 DIN 导轨卡扣塑料舌片
        { tagName: "polygon", selector: "redRailClip" },

        // 2. 纯黑工程塑料主体机身 (22 × 75)
        { tagName: "rect", selector: "casing" },

        // 3. 对角螺栓安装通孔 (左上角 + 右下角)
        { tagName: "circle", selector: "mountHoleTL" },
        { tagName: "circle", selector: "mountHoleBR" },

        // 4. 顶部两排接线端子与螺钉沉孔 (4 个十字螺钉)
        { tagName: "circle", selector: "screwT1" }, { tagName: "path", selector: "crossT1" },
        { tagName: "circle", selector: "screwT2" }, { tagName: "path", selector: "crossT2" },
        { tagName: "circle", selector: "screwT3" }, { tagName: "path", selector: "crossT3" },
        { tagName: "circle", selector: "screwT4" }, { tagName: "path", selector: "crossT4" },

        // 5. 中间继电器插拔凹槽与限位凸台
        { tagName: "rect", selector: "centerSocketArea" },
        { tagName: "rect", selector: "centerRib" },
        { tagName: "circle", selector: "locatingPinHole" },

        // 6. 左右两侧扁平插针母孔 (8 个微型插孔)
        { tagName: "rect", selector: "pinL1" }, { tagName: "rect", selector: "pinL2" },
        { tagName: "rect", selector: "pinL3" }, { tagName: "rect", selector: "pinL4" },
        { tagName: "rect", selector: "pinR1" }, { tagName: "rect", selector: "pinR2" },
        { tagName: "rect", selector: "pinR3" }, { tagName: "rect", selector: "pinR4" },

        // 7. 底部两排接线端子与螺钉沉孔 (4 个十字螺钉)
        { tagName: "circle", selector: "screwB1" }, { tagName: "path", selector: "crossB1" },
        { tagName: "circle", selector: "screwB2" }, { tagName: "path", selector: "crossB2" },
        { tagName: "circle", selector: "screwB3" }, { tagName: "path", selector: "crossB3" },
        { tagName: "circle", selector: "screwB4" }, { tagName: "path", selector: "crossB4" },

        // 8. 用户自定义位号 (如 KA1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 底部导轨红色锁扣：在底部探出 3px (y: 75~78)
        redRailClip: {
            points: "7,75 15,75 14,78 8,78",
            fill: "#DC2626", stroke: "#991B1B", strokeWidth: 0.5
        },

        // 主体机身：炭黑色阻燃尼龙 (#1A1E21)，带微圆角
        casing: {
            x: 0, y: 0, width: 22, height: 75,
            fill: "#1A1E21", stroke: "#0D1012", strokeWidth: 0.5, rx: 1.5
        },

        // 对角安装螺栓通孔 (孔径 3.2mm)
        mountHoleTL: { cx: 4.5, cy: 9, r: 2.2, fill: "#E2E8F0", stroke: "#475569", strokeWidth: 0.5 },
        mountHoleBR: { cx: 17.5, cy: 66, r: 2.2, fill: "#E2E8F0", stroke: "#475569", strokeWidth: 0.5 },

        // ============ 顶部 4 个十字接线螺孔 (错落两排) ============
        screwT1: { cx: 11, cy: 10, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT1: { d: "M 9.5 10 H 12.5 M 11 8.5 V 11.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwT2: { cx: 17.5, cy: 10, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT2: { d: "M 16 10 H 19 M 17.5 8.5 V 11.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwT3: { cx: 6.5, cy: 20, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT3: { d: "M 5 20 H 8 M 6.5 18.5 V 21.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwT4: { cx: 15.5, cy: 20, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossT4: { d: "M 14 20 H 17 M 15.5 18.5 V 21.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        // ============ 中部继电器插座槽与定位凸台 (y: 25~50) ============
        centerSocketArea: {
            x: 2, y: 25, width: 18, height: 26,
            fill: "#121517", stroke: "#2B3237", strokeWidth: 0.5, rx: 1
        },
        centerRib: {
            x: 8.5, y: 27, width: 5, height: 16,
            fill: "#1A1E21", stroke: "#0D1012", strokeWidth: 0.5
        },
        locatingPinHole: { cx: 11, cy: 46, r: 1.5, fill: "#0A0C0E", stroke: "none" },

        // 左右 8 个母插针孔 (宽 1.2, 高 2.5)
        pinL1: { x: 4, y: 29, width: 2, height: 1.2, fill: "#000000", stroke: "none" },
        pinL2: { x: 4, y: 34, width: 2, height: 1.2, fill: "#000000", stroke: "none" },
        pinL3: { x: 4, y: 39, width: 2, height: 1.2, fill: "#000000", stroke: "none" },
        pinL4: { x: 4, y: 44, width: 2, height: 1.2, fill: "#000000", stroke: "none" },

        pinR1: { x: 16, y: 29, width: 2, height: 1.2, fill: "#000000", stroke: "none" },
        pinR2: { x: 16, y: 34, width: 2, height: 1.2, fill: "#000000", stroke: "none" },
        pinR3: { x: 16, y: 39, width: 2, height: 1.2, fill: "#000000", stroke: "none" },
        pinR4: { x: 16, y: 44, width: 2, height: 1.2, fill: "#000000", stroke: "none" },

        // ============ 底部 4 个十字接线螺孔 (错落两排) ============
        screwB1: { cx: 6.5, cy: 55, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB1: { d: "M 5 55 H 8 M 6.5 53.5 V 56.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwB2: { cx: 15.5, cy: 55, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB2: { d: "M 14 55 H 17 M 15.5 53.5 V 56.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwB3: { cx: 4.5, cy: 65, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB3: { d: "M 3 65 H 6 M 4.5 63.5 V 66.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        screwB4: { cx: 11, cy: 65, r: 2.2, fill: "#475569", stroke: "#2E343A", strokeWidth: 0.5 },
        crossB4: { d: "M 9.5 65 H 12.5 M 11 63.5 V 66.5", stroke: "#CBD5E1", strokeWidth: 0.5 },

        // 用户位号标注 (KA1 居中亮字)
        label: {
            text: "KA1", x: 11, y: 52,
            fill: "#38BDF8", fontSize: 5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// 菲尼克斯 PT 2,5-PE 直插式弹簧接地端子 (5.2mm × 48.6mm 1:1 毫米严格复刻)
SYMBOL_DEFS.Graph_Terminal_PE = {
    width: 5.2,
    height: 48.6,
    color: "#22C55E",
    markup: [
        // 1. 底部突出的镀锡金属导轨接地卡紧弹片 (直接咬合在 TS35 导轨上)
        { tagName: "path", selector: "groundRailFoot" },

        // 2. 黄绿双色拼接尼龙外壳主体 (5.2 × 48.6)
        { tagName: "rect", selector: "yellowBase" },
        { tagName: "path", selector: "greenStripes" },

        // 3. 上端插线孔与测试孔沉槽 (上下两端)
        { tagName: "circle", selector: "wireHoleTop" },
        { tagName: "circle", selector: "wireHoleBottom" },

        // 4. 内部核心标志：左右两个醒目的橙色退线塑料按键 (带十字槽)
        { tagName: "rect", selector: "orangeBtnTop" },
        { tagName: "path", selector: "btnSlotTop" },
        { tagName: "rect", selector: "orangeBtnBottom" },
        { tagName: "path", selector: "btnSlotBottom" },

        // 5. 中间不锈钢直通接地导电铜排微反光细线
        { tagName: "line", selector: "groundBusBar" },

        // 6. 中央白色记号牌条 (标有 PE)
        { tagName: "rect", selector: "markerTag" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 底部导轨金属接地咬合脚：在底部探出到导轨槽内 (x: 1.2~4.0, y: 46~48.6，镀锌银白钢色 #CBD5E1)
        groundRailFoot: {
            d: "M 1.2 45 L 1.2 48.6 L 4.0 48.6 L 4.0 45 Z",
            fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5
        },

        // 外壳黄色基体 (明亮工程黄 #FACC15)
        yellowBase: {
            x: 0, y: 0, width: 5.2, height: 48.6,
            fill: "#EAB308", stroke: "#475569", strokeWidth: 0.5, rx: 0.6
        },

        // 外壳绿色斜向注塑条纹 (黄绿相间双色标志性工业外观)
        greenStripes: {
            d: "M 0 0 L 5.2 6 V 14 L 0 8 Z M 0 18 L 5.2 24 V 32 L 0 26 Z M 0 36 L 5.2 42 V 48.6 L 0 42.6 Z",
            fill: "#22C55E", stroke: "none"
        },

        // 上下两侧导线进线插孔 (深色圆形孔，直径 1.8mm)
        wireHoleTop: { cx: 2.6, cy: 5.5, r: 1.1, fill: "#1E293B", stroke: "none" },
        wireHoleBottom: { cx: 2.6, cy: 43.1, r: 1.1, fill: "#1E293B", stroke: "none" },

        // ============ 实物核心特征：橙色退线操作按键 (宽 3.4, 高 3.6) ============
        // 顶部橙色按键 (y=9.5) 带白色小十字
        orangeBtnTop: { x: 0.9, y: 9.5, width: 3.4, height: 3.6, fill: "#EA580C", stroke: "#C2410C", strokeWidth: 0.5, rx: 0.5 },
        btnSlotTop: { d: "M 1.7 11.3 H 3.5 M 2.6 10.4 V 12.2", stroke: "#FFFFFF", strokeWidth: 0.5 },

        // 底部橙色按键 (y=35.5) 带白色小十字
        orangeBtnBottom: { x: 0.9, y: 35.5, width: 3.4, height: 3.6, fill: "#EA580C", stroke: "#C2410C", strokeWidth: 0.5, rx: 0.5 },
        btnSlotBottom: { d: "M 1.7 37.3 H 3.5 M 2.6 36.4 V 38.2", stroke: "#FFFFFF", strokeWidth: 0.5 },

        // 中间贯通式金属接地铜排 (银亮金属实线)
        groundBusBar: { x1: 2.6, y1: 15, x2: 2.6, y2: 34, stroke: "#E2E8F0", strokeWidth: 0.5 },

        // 中央白色记号牌条 (宽 4.4, 高 8)
        markerTag: { x: 0.4, y: 20.3, width: 4.4, height: 8, fill: "#FFFFFF", stroke: "#94A3B8", strokeWidth: 0.5, rx: 0.5 },

        // 绿字大写 "PE"
        label: {
            text: "PE", x: 2.6, y: 26.5,
            fill: "#15803D", fontSize: 4.5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        }
    }),
    ports: []
};

// UK 2,5 B 接线端子 (6.2 × 42.5 mm)
SYMBOL_DEFS.Graph_Terminal = {
    width: 6.2,
    height: 42.5,
    color: "#64748B",
    markup: [
        // 1. 浅灰工程阻燃尼龙外壳主体 (6.2 × 42.5，微圆角)
        { tagName: "rect", selector: "casing" },

        // 2. 上部螺钉沉头孔与压线金属框
        { tagName: "circle", selector: "screwHoleTop" },
        { tagName: "line", selector: "screwSlotTop" },

        // 3. 中间跨接导电桥接槽与中央凹槽 (y: 16~26.5)
        { tagName: "rect", selector: "bridgeRecess" },
        { tagName: "rect", selector: "centerSlot" },

        // 4. 白色标记牌插槽 (ZB6 标牌: 宽 5, 高 9)
        { tagName: "rect", selector: "zbMarkerTag" },
        { tagName: "text", selector: "pinLabel" },

        // 5. 下部螺钉沉头孔与压线金属框
        { tagName: "circle", selector: "screwHoleBottom" },
        { tagName: "line", selector: "screwSlotBottom" },

        // 6. 底部导轨金属卡脚微阴影
        { tagName: "line", selector: "railFootLine" }
    ],
    attrs: c => ({
        // 外壳机身：菲尼克斯经典工程浅灰 (#A4ACB8)，带深灰金属外边线
        casing: {
            x: 0, y: 0, width: 6.2, height: 42.5,
            fill: "#A4ACB8", stroke: "#475569", strokeWidth: 0.5, rx: 0.5
        },

        // ============ 顶部螺钉压线沉孔 (中心 x=3.1, y=6.5) ============
        screwHoleTop: { cx: 3.1, cy: 6.5, r: 1.8, fill: "#2B323B", stroke: "#64748B", strokeWidth: 0.5 },
        screwSlotTop: { x1: 2.1, y1: 6.5, x2: 4.1, y2: 6.5, stroke: "#E2E8F0", strokeWidth: 0.5 },

        // ============ 中部桥接通道凹陷区 (深色通道) ============
        bridgeRecess: { x: 1, y: 15, width: 4.2, height: 12.5, fill: "#868E9B", stroke: "none" },
        centerSlot: { x: 2.1, y: 19.5, width: 2, height: 3.5, fill: "#2B323B", stroke: "none" },

        // ★ 中央白色 ZB6 标识牌条 (宽 4.8, 高 8)
        zbMarkerTag: { x: 0.7, y: 17.2, width: 4.8, height: 8, fill: "#FFFFFF", stroke: "#CBD5E1", strokeWidth: 0.5, rx: 0.5 },
        pinLabel: {
            text: "1", x: 3.1, y: 23.5,
            fill: "#0F172A", fontSize: 5, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // ============ 底部螺钉压线沉孔 (中心 x=3.1, y=36) ============
        screwHoleBottom: { cx: 3.1, cy: 36, r: 1.8, fill: "#2B323B", stroke: "#64748B", strokeWidth: 0.5 },
        screwSlotBottom: { x1: 2.1, y1: 36, x2: 4.1, y2: 36, stroke: "#E2E8F0", strokeWidth: 0.5 },

        // 底部 DIN 导轨卡紧金属脚细线
        railFootLine: { x1: 0.5, y1: 42, x2: 5.7, y2: 42, stroke: "#475569", strokeWidth: 0.5 }
    }),
    ports: []
};



// 2. 【2D 机柜物理图形库】物理接地铜排 (Physical Copper Busbar: 220 × 40 mm)
// 特征：紫铜高光拉丝金属条 + 两端红色绝缘支撑柱 + 8 个带十字垫片的镀锌螺栓孔

SYMBOL_DEFS.Graph_Ground_Busbar = {
    width: 220,
    height: 40,
    color: "#D97706", // 紫铜金属光泽
    markup: [
        // 1. 左右两端绝缘高压树脂绝缘子 (深红环氧树脂支座)
        { tagName: "rect", selector: "insulatorL" },
        { tagName: "rect", selector: "insulatorR" },
        { tagName: "circle", selector: "insBoltL" },
        { tagName: "circle", selector: "insBoltR" },

        // 2. 紫铜排主体厚板 (宽 200, 高 20, 位于 x: 10~210, y: 10~30)
        { tagName: "rect", selector: "copperBar" },
        { tagName: "line", selector: "copperHighlight" }, // 紫铜表面金属拉丝高光线

        // 3. 8 个 M6 镀锌螺栓沉孔与垫圈 (等距排布，带十字冲压螺钉)
        { tagName: "circle", selector: "washer1" }, { tagName: "circle", selector: "screw1" }, { tagName: "path", selector: "cross1" },
        { tagName: "circle", selector: "washer2" }, { tagName: "circle", selector: "screw2" }, { tagName: "path", selector: "cross2" },
        { tagName: "circle", selector: "washer3" }, { tagName: "circle", selector: "screw3" }, { tagName: "path", selector: "cross3" },
        { tagName: "circle", selector: "washer4" }, { tagName: "circle", selector: "screw4" }, { tagName: "path", selector: "cross4" },
        { tagName: "circle", selector: "washer5" }, { tagName: "circle", selector: "screw5" }, { tagName: "path", selector: "cross5" },
        { tagName: "circle", selector: "washer6" }, { tagName: "circle", selector: "screw6" }, { tagName: "path", selector: "cross6" },
        { tagName: "circle", selector: "washer7" }, { tagName: "circle", selector: "screw7" }, { tagName: "path", selector: "cross7" },
        { tagName: "circle", selector: "washer8" }, { tagName: "circle", selector: "screw8" }, { tagName: "path", selector: "cross8" },

        // 4. 黄绿安全接地标识贴纸 (带小 PE 符号)
        { tagName: "rect", selector: "peTagBg" },
        { tagName: "text", selector: "peTagText" },

        // 5. 元件位号 (PE_BAR)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => {
        // 螺丝孔宏定义 (生成 8 个螺孔坐标: x = 25, 48, 71, 94, 117, 140, 163, 186)
        const makeScrew = (cx) => ({
            washer: { cx: cx, cy: 20, r: 5, fill: "#CBD5E1", stroke: "#94A3B8", strokeWidth: 0.5 },
            screw: { cx: cx, cy: 20, r: 3.2, fill: "#E2E8F0", stroke: "#475569", strokeWidth: 0.5 },
            cross: { d: `M ${cx - 2} 20 H ${cx + 2} M ${cx} 18 V 22`, stroke: "#334155", strokeWidth: 0.5 }
        });

        const s1 = makeScrew(25); const s2 = makeScrew(48);
        const s3 = makeScrew(71); const s4 = makeScrew(94);
        const s5 = makeScrew(117); const s6 = makeScrew(140);
        const s7 = makeScrew(163); const s8 = makeScrew(186);

        return {
            // 绝缘支座 (环氧红 #991B1B，高 32px，卡在铜排两端下方)
            insulatorL: { x: 5, y: 4, width: 14, height: 32, fill: "#991B1B", stroke: "#7F1D1D", strokeWidth: 0.5, rx: 2 },
            insulatorR: { x: 201, y: 4, width: 14, height: 32, fill: "#991B1B", stroke: "#7F1D1D", strokeWidth: 0.5, rx: 2 },
            insBoltL: { cx: 12, cy: 20, r: 2.5, fill: "#CBD5E1", stroke: "#475569", strokeWidth: 0.5 },
            insBoltR: { cx: 208, cy: 20, r: 2.5, fill: "#CBD5E1", stroke: "#475569", strokeWidth: 0.5 },

            // ★ 紫铜排板身：金属铜色 (#D97706 / 橙铜拉丝)，厚实圆角
            copperBar: {
                x: 10, y: 10, width: 200, height: 20,
                fill: "#B45309", stroke: "#78350F", strokeWidth: 0.5, rx: 2
            },
            // 铜排表面亮光拉丝
            copperHighlight: { x1: 12, y1: 13, x2: 208, y2: 13, stroke: "#FBBF24", strokeWidth: 0.5, opacity: 0.8 },

            // 8 个 M6 镀锌螺栓
            washer1: s1.washer, screw1: s1.screw, cross1: s1.cross,
            washer2: s2.washer, screw2: s2.screw, cross2: s2.cross,
            washer3: s3.washer, screw3: s3.screw, cross3: s3.cross,
            washer4: s4.washer, screw4: s4.screw, cross4: s4.cross,
            washer5: s5.washer, screw5: s5.screw, cross5: s5.cross,
            washer6: s6.washer, screw6: s6.screw, cross6: s6.cross,
            washer7: s7.washer, screw7: s7.screw, cross7: s7.cross,
            washer8: s8.washer, screw8: s8.screw, cross8: s8.cross,

            // 黄绿地线色标安全标签贴纸 (宽 16, 高 7，贴在中间)
            peTagBg: { x: 102, y: 4, width: 16, height: 6, fill: "#15803D", stroke: "#FACC15", strokeWidth: 0.5, rx: 1 },
            peTagText: { text: "PE", x: 110, y: 8.5, fill: "#FFFFFF", fontSize: 4.5, textAnchor: "middle", fontWeight: "bold" },

            label: { text: "PE_BUSBAR", x: 110, y: 36, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" }
        };
    },
    ports: []
};



// 2. 【2D 机柜物理图形】圆形温度变送器模块 (Rosemount 644 / 44mm × 44mm 1:1 复刻)
// 特征：耐温阻燃圆盘 + 对角安装通孔 + 5 个接线螺丝端子 (1/2接回路, 3/4/5接探头)

SYMBOL_DEFS.Physical_Transmitter_Temp = {
    width: 44,
    height: 44,
    color: "#06B6D4",
    markup: [
        // 1. 圆盘外壳主体 (深色耐温塑料 Φ44mm)
        { tagName: "circle", selector: "puckBody" },
        { tagName: "circle", selector: "innerRing" },

        // 2. 对角安装螺栓通孔 (用于用 M4 螺钉固定在接线盒底部)
        { tagName: "circle", selector: "mountHoleL" },
        { tagName: "circle", selector: "mountHoleR" },

        // 3. 顶部 4-20mA 输出端子沉孔 (端子 1: 正极 +, 端子 2: 负极 -)
        { tagName: "circle", selector: "term1" }, { tagName: "line", selector: "slot1" },
        { tagName: "circle", selector: "term2" }, { tagName: "line", selector: "slot2" },
        { tagName: "text", selector: "term1Text" },
        { tagName: "text", selector: "term2Text" },

        // 4. 底部传感器接线端子沉孔 (端子 3, 4, 5 接 Pt100)
        { tagName: "circle", selector: "term3" },
        { tagName: "circle", selector: "term4" },
        { tagName: "circle", selector: "term5" },

        // 5. 铭牌与参数丝印
        { tagName: "text", selector: "brand" },
        { tagName: "text", selector: "typeText" },
        { tagName: "text", selector: "rangeText" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        puckBody: { cx: 22, cy: 22, r: 21, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5 },
        innerRing: { cx: 22, cy: 22, r: 18.5, fill: "#0F172A", stroke: "#334155", strokeWidth: 0.5 },

        // 左右对角安装孔 (供螺栓穿过)
        mountHoleL: { cx: 7, cy: 22, r: 2.2, fill: "#E2E8F0", stroke: "#64748B", strokeWidth: 0.5 },
        mountHoleR: { cx: 37, cy: 22, r: 2.2, fill: "#E2E8F0", stroke: "#64748B", strokeWidth: 0.5 },

        // ============ 顶部 2 线制 4-20mA 输出回路端子 (x: 16, 28, y: 9) ============
        term1: { cx: 16, cy: 9, r: 2.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        slot1: { x1: 14.5, y1: 9, x2: 17.5, y2: 9, stroke: "#E2E8F0", strokeWidth: 0.5 },
        term2: { cx: 28, cy: 9, r: 2.5, fill: "#475569", stroke: "#94A3B8", strokeWidth: 0.5 },
        slot2: { x1: 26.5, y1: 9, x2: 29.5, y2: 9, stroke: "#E2E8F0", strokeWidth: 0.5 },

        term1Text: { text: "1(+)", x: 16, y: 15, fill: "#EF4444", fontSize: 3.5, textAnchor: "middle", fontWeight: "bold" },
        term2Text: { text: "2(-)", x: 28, y: 15, fill: "#38BDF8", fontSize: 3.5, textAnchor: "middle", fontWeight: "bold" },

        // ============ 底部 Pt100 探头接线端子 (x: 14, 22, 30, y: 35) ============
        term3: { cx: 14, cy: 35, r: 2, fill: "#334155", stroke: "#64748B", strokeWidth: 0.5 },
        term4: { cx: 22, cy: 35, r: 2, fill: "#334155", stroke: "#64748B", strokeWidth: 0.5 },
        term5: { cx: 30, cy: 35, r: 2, fill: "#334155", stroke: "#64748B", strokeWidth: 0.5 },

        // 铭牌标识
        brand: { text: "TRANSMITTER", x: 22, y: 20, fill: "#94A3B8", fontSize: 3.2, textAnchor: "middle", fontFamily: "Arial" },
        typeText: { text: "2-WIRE 4-20mA", x: 22, y: 24, fill: "#06B6D4", fontSize: 3.5, textAnchor: "middle", fontWeight: "bold" },
        rangeText: { text: "Pt100 0..150℃", x: 22, y: 28, fill: "#CBD5E1", fontSize: 3, textAnchor: "middle" },

        label: { text: "TT101", x: 22, y: 41, fill: "#FACC15", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 3. 【2D 机柜物理图形】现场防雨型旋钮选择开关 (Φ48mm 安装法兰 + 透明防雨罩)
// 与 Graph_Switch_Selector（裸操作件图形符号）的区别：这是**现场安装实物**——
// 带金属安装法兰、对角固定螺钉、半透明防雨护罩与两档位状态刻点。
SYMBOL_DEFS.Physical_Switch_Selector = {
    width: 48,
    height: 48,
    color: "#64748B",
    markup: [
        { tagName: "circle", selector: "mountFlange" },
        { tagName: "circle", selector: "flangeScrewT" },
        { tagName: "circle", selector: "flangeScrewB" },
        { tagName: "circle", selector: "rainHood" },
        { tagName: "circle", selector: "dialPlate" },
        { tagName: "rect", selector: "lever" },
        { tagName: "line", selector: "pointer" },
        { tagName: "circle", selector: "posMark1" },
        { tagName: "circle", selector: "posMark2" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 金属安装法兰 (Φ48，压铸铝阳极氧化)
        mountFlange: { cx: 24, cy: 24, r: 23, fill: "#334155", stroke: "#0F172A", strokeWidth: 0.5 },
        flangeScrewT: { cx: 24, cy: 4, r: 1.8, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
        flangeScrewB: { cx: 24, cy: 44, r: 1.8, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },

        // 半透明防雨护罩 (虚线轮廓 = 透明件)
        rainHood: { cx: 24, cy: 24, r: 20, fill: "rgba(148,163,184,0.16)", stroke: "#94A3B8", strokeWidth: 0.5, strokeDasharray: "3,2" },

        // 黑色旋转盘 + 45° 操作手柄（几何保证锁在盘内：半对角 12.65 < 14）
        dialPlate: { cx: 24, cy: 24, r: 14, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5 },
        lever: { x: 20, y: 12, width: 8, height: 24, fill: "#0F172A", stroke: "#475569", strokeWidth: 0.5, rx: 3, transform: "rotate(-45, 24, 24)" },
        pointer: { x1: 24, y1: 15, x2: 24, y2: 27, stroke: "#F8FAFC", strokeWidth: 0.5, strokeLinecap: "round", transform: "rotate(-45, 24, 24)" },

        // 两档位状态刻点（就地 / 远控）
        posMark1: { cx: 12, cy: 34, r: 1.6, fill: "#22C55E", stroke: "none" },
        posMark2: { cx: 36, cy: 34, r: 1.6, fill: "#FACC15", stroke: "none" },

        label: { text: "SA1", x: 24, y: 45, fill: "#FACC15", fontSize: 7, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 4. 【2D 机柜物理图形】现场急停按钮 (Φ48 黄色警示底盘 + 红色蘑菇头 + 旋转复位指示)
// 与 Graph_Button_EStop 的区别：现场型带**黄色警示底盘**（GB 标准急停色标）与防误碰护圈。
SYMBOL_DEFS.Physical_Button_EStop = {
    width: 48,
    height: 48,
    color: "#EF4444",
    markup: [
        { tagName: "circle", selector: "warnBase" },
        { tagName: "circle", selector: "hoodRing" },
        { tagName: "circle", selector: "mushroomCap" },
        { tagName: "circle", selector: "capHighlight" },
        { tagName: "circle", selector: "rotMark" },
        { tagName: "path", selector: "arrowHead" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 黄色警示底盘（现场急停标准色标）
        warnBase: { cx: 24, cy: 24, r: 23, fill: "#FACC15", stroke: "#A16207", strokeWidth: 0.5 },
        // 黑色防误碰护圈
        hoodRing: { cx: 24, cy: 24, r: 19, fill: "#1E293B", stroke: "#0F172A", strokeWidth: 0.5 },
        // 红色蘑菇头
        mushroomCap: { cx: 24, cy: 24, r: 16, fill: "#DC2626", stroke: "#991B1B", strokeWidth: 0.5 },
        capHighlight: { cx: 19, cy: 19, r: 6, fill: "rgba(255,255,255,0.18)", stroke: "none" },

        // 旋转复位指示（虚线圆环 + 单个箭头）
        rotMark: { cx: 24, cy: 24, r: 11, fill: "none", stroke: "#FEE2E2", strokeWidth: 0.5, strokeDasharray: "6,3" },
        arrowHead: { d: "M 21 10.5 L 24 13 L 21.5 16", fill: "none", stroke: "#FEE2E2", strokeWidth: 0.5, strokeLinecap: "round", strokeLinejoin: "round" },

        label: { text: "SB0", x: 24, y: 45, fill: "#0F172A", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};

// 5. 【2D 机柜物理图形】现场微型断路器 (IP65 透明窗防护盒 + 上下电缆格兰头)
// 与 Graph_Breaker_1P（裸断路器图形符号）的区别：这是**现场安装实物**——
// 灰色防护外壳 + 透明观察窗（可见内部拨柄与 ON 指示）+ 上下进出线格兰头 + 四角固定螺钉。
SYMBOL_DEFS.Physical_Breaker_1P = {
    width: 44,
    height: 66,
    color: "#94A3B8",
    markup: [
        { tagName: "rect", selector: "enclosure" },
        { tagName: "rect", selector: "enclosureInner" },
        { tagName: "rect", selector: "viewWindow" },
        { tagName: "rect", selector: "handle" },
        { tagName: "rect", selector: "onFlag" },
        { tagName: "circle", selector: "glandTop" },
        { tagName: "circle", selector: "glandBottom" },
        { tagName: "circle", selector: "screwTL" },
        { tagName: "circle", selector: "screwTR" },
        { tagName: "circle", selector: "screwBL" },
        { tagName: "circle", selector: "screwBR" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 灰色 IP65 防护外壳
        enclosure: { x: 0, y: 0, width: 44, height: 66, fill: "#475569", stroke: "#1E293B", strokeWidth: 0.5, rx: 3 },
        enclosureInner: { x: 3, y: 3, width: 38, height: 60, fill: "#334155", stroke: "none", rx: 2 },

        // 透明观察窗（半透明填充 + 虚线边框）
        viewWindow: { x: 9, y: 12, width: 26, height: 28, fill: "rgba(226,232,240,0.10)", stroke: "#94A3B8", strokeWidth: 0.5, strokeDasharray: "3,2", rx: 2 },
        // 窗内可见的黑色拨柄与 ON 指示
        handle: { x: 16, y: 18, width: 12, height: 16, fill: "#0F172A", stroke: "#64748B", strokeWidth: 0.5, rx: 2 },
        onFlag: { x: 17, y: 20, width: 10, height: 4, fill: "#22C55E", stroke: "none", rx: 1 },

        // 上下进出线格兰头
        glandTop: { cx: 22, cy: 6, r: 3.2, fill: "#64748B", stroke: "#1E293B", strokeWidth: 0.5 },
        glandBottom: { cx: 22, cy: 60, r: 3.2, fill: "#64748B", stroke: "#1E293B", strokeWidth: 0.5 },

        // 四角固定螺钉
        screwTL: { cx: 7, cy: 7, r: 1.6, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
        screwTR: { cx: 37, cy: 7, r: 1.6, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
        screwBL: { cx: 7, cy: 59, r: 1.6, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },
        screwBR: { cx: 37, cy: 59, r: 1.6, fill: "#CBD5E1", stroke: "#64748B", strokeWidth: 0.5 },

        label: { text: "QF11", x: 22, y: 50, fill: "#FACC15", fontSize: 6, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: []
};