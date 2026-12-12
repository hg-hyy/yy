

// 系统电缆连接图专用「示意图符号」族（Sys_*）
//
//   ★ 与「原理图元件符号」严格区分：本族**不显示任何端子号**，
//     只表达"这里有一台设备 + 名称"。
//   ★ 但本族**带可吸附的电缆连接端口**（见文件末尾 attachSystemCablePorts）：
//     端口为"只吸附、不显示端子号"的隐藏磁吸点，导线可以直接接到系统符号上
//     （需求：系统图要有一个端口用来连接电缆），又不会出现"一片悬空端子"。
//   ★ 也不属于「安装板 / 2D 机柜」图形（Panel_* / Graph_*）。
//   ★ 供「AI系统图」与系统电缆连接图使用；由 AI 输出 {nodes,edges} 时引用。


// 1. 箱 / 柜示意（接线箱、配电箱、控制箱、操作柱…）
SYMBOL_DEFS.Sys_Cabinet = {
    width: 220,
    height: 76,
    color: "#38BDF8",
    markup: [
        { tagName: "rect", selector: "body" },
        { tagName: "text", selector: "label" }
    ],
    attrs: (c) => ({
        body: { x: 0, y: 0, width: 220, height: 76, fill: "#0B1220", stroke: c, strokeWidth: 0.5, rx: 3, ry: 3 },
        label: {
            text: "设备名",
            x: 110,
            y: 38,
            fill: "#E2E8F0",
            fontSize: 13,
            fontFamily: "Arial, sans-serif",
            textAnchor: "middle",
            textVerticalAnchor: "middle",
            textWrap: { width: -28, breakWord: true }
        }
    }),
    ports: []
};

// 2. 电磁阀
SYMBOL_DEFS.Sys_Valve = {
    width: 40,
    height: 40,
    color: "#E2E8F0",
    markup: [

        // 顶部水平半圆操作膜头 (宽 18, 高 9，圆弧朝上凸)
        { tagName: "path", selector: "actuatorDome" },

        // 中轴垂直阀杆
        { tagName: "line", selector: "valveStem" },

        // 三通阀体：三个在 (20, 36) 交汇的对顶三角形！
        { tagName: "polygon", selector: "valveLeft" },   // 左侧三角形
        { tagName: "polygon", selector: "valveRight" },  // 右侧三角形

        { tagName: "line", selector: "coilStem" },  //虚线

        { tagName: "rect", selector: "coilBottom" },    // 底部矩形 

        // 左右水平工艺管道延伸线
        { tagName: "line", selector: "pipeLeft" },
        { tagName: "line", selector: "pipeRight" },

        // 文字标注
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({

        // 顶部半圆膜头 (起点 11,21，半圆向上凸，终点 29,21，用 Z 封平底)
        actuatorDome: {
            d: "M 10 10 A 10 10 0 0 1 30 10 Z",
            fill: "#0A0E1A",
            stroke: c,
            strokeWidth: 0.5
        },

        // 中轴阀杆
        valveStem: { x1: 20, y1: 10, x2: 20, y2: 25, stroke: c, strokeWidth: 0.5 },

        // (A) 左侧三角形
        valveLeft: { points: "5,10 5,30 20,20", fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // (B) 右侧三角形
        valveRight: { points: "35,10 35,30 20,20", fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        coilStem: { x1: 20, y1: 20, x2: 20, y2: 30, stroke: c, strokeWidth: 0.5, strokeDasharray: "1,1" },

        // (C) 底部矩形 
        coilBottom: { x: 10, y: 30, width: 20, height: 10, fill: "#0B1220", stroke: c, strokeWidth: 0.5, rx: 1, ry: 1 },

        // 左右水平流体管道短线
        pipeLeft: { x1: 0, y1: 20, x2: 5, y2: 20, stroke: c, strokeWidth: 0.5 },
        pipeRight: { x1: 35, y1: 20, x2: 40, y2: 20, stroke: c, strokeWidth: 0.5 },

        label: { text: "电磁阀", x: 50, y: 40, fill: "#E2E8F0", fontSize: 8, textAnchor: "left" }
    }),
    ports: [
        // 底部 1 个电缆接入端口，挂接控制电缆！
        { g: "bottom", ids: ["cableIn"], xs: [20], ys: [40] }
    ]
};

// 3. 变送器（温度、流量）
SYMBOL_DEFS.Sys_Sensor = {
    width: 30, height: 60, color: "#E2E8F0",
    markup: [
        { tagName: "line", selector: "cableLead" },   // 顶部接电缆引线
        { tagName: "rect", selector: "headBox" },     // 探头接线盒 (大矩形)
        { tagName: "rect", selector: "flange" },      // 安装法兰/螺纹底座 (小矩形)
        { tagName: "rect", selector: "stemRod" },     // 细长金属保护套管
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        cableLead: { x1: 15, y1: 0, x2: 15, y2: 12, stroke: c, strokeWidth: 0.5 },
        // 探头接线盒 (宽 22, 高 11)
        headBox: { x: 4, y: 12, width: 22, height: 11, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // 安装过渡凸台 (宽 14, 高 4)
        flange: { x: 8, y: 23, width: 14, height: 4, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // 细长插入套管 (宽 6, 长 33)
        stemRod: { x: 12, y: 27, width: 6, height: 33, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        label: { text: "光池箱温度", x: 15, y: 68, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [15], ys: [0] }
    ]
};

// 4. 电加热器
SYMBOL_DEFS.Sys_Heater_Element = {
    width: 20, height: 80, color: "#E2E8F0",
    markup: [
        { tagName: "circle", selector: "jboxtop" },      // 顶部接线盒圆圈
        { tagName: "line", selector: "stem" },        // 下引线
        { tagName: "rect", selector: "heaterBody" },  // 6 节电热排管外框
        // 内部 5 道水平分割线 (构成 6 个格子)
        { tagName: "line", selector: "grid1" }, { tagName: "line", selector: "grid2" },
        { tagName: "line", selector: "grid3" }, { tagName: "line", selector: "grid4" },
        { tagName: "line", selector: "grid5" },
        { tagName: "line", selector: "bottomStem" },
        { tagName: "circle", selector: "jboxbottom" },      // 底部接线盒圆圈

        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 就地圆形接线接头 (圆心 15,14, 半径 4)
        jboxtop: { cx: 10, cy: 3.5, r: 3.5, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        stem: { x1: 10, y1: 7, x2: 10, y2: 19.5, stroke: c, strokeWidth: 0.5 },

        // 6 格电热管柱 (宽 14, 高 42, 位于 x: 8~22, y: 30~72)
        heaterBody: { x: 3, y: 19.5, width: 14, height: 42, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        grid1: { x1: 3, y1: 26.5, x2: 17, y2: 26.5, stroke: c, strokeWidth: 0.5 },
        grid2: { x1: 3, y1: 33.5, x2: 17, y2: 33.5, stroke: c, strokeWidth: 0.5 },
        grid3: { x1: 3, y1: 40.5, x2: 17, y2: 40.5, stroke: c, strokeWidth: 0.5 },
        grid4: { x1: 3, y1: 47.5, x2: 17, y2: 47.5, stroke: c, strokeWidth: 0.5 },
        grid5: { x1: 3, y1: 54.5, x2: 17, y2: 54.5, stroke: c, strokeWidth: 0.5 },
        bottomStem: { x1: 10, y1: 61.5, x2: 10, y2: 73, stroke: c, strokeWidth: 0.5 },
        jboxbottom: { cx: 10, cy: 76.5, r: 3.5, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },


        label: { text: "电加热器", x: 10, y: 88, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [10], ys: [5] }
    ]
};

// 5. 照明灯
SYMBOL_DEFS.Sys_Lighting_Lamp = {
    width: 20, height: 40, color: "#E2E8F0",
    markup: [
        { tagName: "circle", selector: "jboxtop" },      // 顶部接线圆圈
        { tagName: "line", selector: "stem" },        // 下挂杆
        { tagName: "circle", selector: "lampCircle" },// 圆形灯具
        { tagName: "line", selector: "cross1" },      // 十字叉 1
        { tagName: "line", selector: "cross2" },      // 十字叉 2
        { tagName: "line", selector: "bottomStem" },
        { tagName: "circle", selector: "jboxbottom" },      // 底部部接线圆圈

        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        jboxtop: { cx: 10, cy: 3.5, r: 3.5, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        stem: { x1: 10, y1: 7, x2: 10, y2: 12, stroke: c, strokeWidth: 0.5 },

        // 灯具圆 (圆心 15,48, 半径 8，内嵌十字叉)
        lampCircle: { cx: 10, cy: 19.5, r: 8, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        cross1: { x1: 4.5, y1: 14, x2: 15.5, y2: 25, stroke: c, strokeWidth: 0.5 },
        cross2: { x1: 4.5, y1: 25, x2: 15.5, y2: 14, stroke: c, strokeWidth: 0.5 },
        bottomStem: { x1: 10, y1: 27.5, x2: 10, y2: 33.5, stroke: c, strokeWidth: 0.5 },
        jboxbottom: { cx: 10, cy: 36.5, r: 3.5, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        label: { text: "荧光灯", x: 10, y: 45, fill: "#94A3B8", fontSize: 6.5, textAnchor: "left" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [10], ys: [5] }
    ]
};

// 6. 插座
SYMBOL_DEFS.Sys_Power_Socket = {
    width: 30, height: 50, color: "#E2E8F0",
    markup: [
        { tagName: "circle", selector: "jbox" },      // 顶部接线圆圈
        { tagName: "line", selector: "stem" },        // 下接线
        { tagName: "circle", selector: "socketBody" },// 插座圆面
        // 三个扁插孔虚线插槽
        { tagName: "line", selector: "pinTop" },
        { tagName: "line", selector: "pinLeft" },
        { tagName: "line", selector: "pinRight" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        jbox: { cx: 15, cy: 3.5, r: 3, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        stem: { x1: 15, y1: 7, x2: 15, y2: 17, stroke: c, strokeWidth: 0.5},

        // 插座正圆 (圆心 15,48, 半径 11)
        socketBody: { cx: 15, cy: 28, r: 11, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // 三孔虚线插孔 (接地孔 + 左右相零孔)
        pinTop: { x1: 15, y1: 20, x2: 15, y2: 25, stroke: c, strokeWidth: 0.5, strokeDasharray: "1,1" },
        pinLeft: { x1: 10, y1: 27, x2: 10, y2: 32, stroke: c, strokeWidth: 0.5, strokeDasharray: "1,1" },
        pinRight: { x1: 20, y1: 27, x2: 20, y2: 32, stroke: c, strokeWidth: 0.5, strokeDasharray: "1,1" },
        label: { text: "检修插座", x: 15, y: 55, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [15], ys: [5] }
    ]
};

// 7. 防爆声光报警器
SYMBOL_DEFS.Sys_Alarm_SoundLight = {
    width: 50,
    height: 70,
    color: "#EF4444", // 警报红
    markup: [
        // 底部电缆接入端子线（2026-10-24 用户报障：原来在顶部，声光报警器实际从底部接线盒进线）
        { tagName: "line", selector: "cableIn" },
        // 顶部频闪发光半球灯罩 (带有向外散射的光芒线条)
        { tagName: "path", selector: "strobeDome" },
        { tagName: "line", selector: "rayL" },
        { tagName: "line", selector: "rayT" },
        { tagName: "line", selector: "rayR" },
        // 中部喇叭扩散发音筒 (梯形对顶腔体)
        { tagName: "polygon", selector: "hornCone" },
        // 底部隔爆接线盒底座
        { tagName: "rect", selector: "baseJunction" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        // 底部电缆接入端子线（从接线基座底边 y58 伸到符号底边 y70；走右下 x=42 让开居中文字）
        cableIn: { x1: 25, y1: 58, x2: 25, y2: 70, stroke: c, strokeWidth: 0.5 },
        // 顶部频闪透明灯罩 (y: 12~24, 半径 9)
        strobeDome: { d: "M 16 24 A 9 9 0 0 1 34 24 Z", fill: "#DC2626", stroke: "#B91C1C", strokeWidth: 0.5 },
        // 三道向外散射的声光射线 (代表声光一体报警)
        rayL: { x1: 14, y1: 16, x2: 9, y2: 12, stroke: "#FACC15", strokeWidth: 0.5 },
        rayT: { x1: 25, y1: 11, x2: 25, y2: 5, stroke: "#FACC15", strokeWidth: 0.5 },
        rayR: { x1: 36, y1: 16, x2: 41, y2: 12, stroke: "#FACC15", strokeWidth: 0.5 },

        // 中部喇叭发音号筒 (梯形: 宽 18 扩散到宽 30, y: 24~44)
        hornCone: { points: "20,24 30,24 38,44 12,44", fill: "#1E293B", stroke: c, strokeWidth: 0.5 },

        // 底部隔爆接线基座 (宽 26, 高 14, y: 44~58)
        baseJunction: { x: 12, y: 44, width: 26, height: 14, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5, rx: 2 },

        label: { text: "AL", x: 50, y: 60, fill: "#FFFFFF", fontSize: 8, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "声光报警", x: 50, y: 70, fill: "#94A3B8", fontSize: 7, textAnchor: "middle" }
    }),
    ports: [
        { g: "bottom", ids: ["IN+"], xs: [40], ys: [70] }
    ]
};

// 8. 增压泵
SYMBOL_DEFS.Sys_Pump_Booster = {
    width: 50,
    height: 60,
    color: "#E2E8F0",
    markup: [
        // 1. 顶部电缆进线 (y: 0~15)
        { tagName: "line", selector: "cableLead" },
        // 2. 泵体/电机外圆 (圆心 25, 35, 半径 20)
        { tagName: "circle", selector: "pumpCircle" },
        // 3. 内部大写字母 "M"
        { tagName: "text", selector: "mSymbol" },
        // 4. 下方文字标签 (如: 增压泵 1)
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        // 顶部电缆线 (中轴 x=25，从 y=0 直插到圆顶 y=15)
        cableLead: { x1: 25, y1: 0, x2: 25, y2: 15, stroke: c, strokeWidth: 0.5 },

        // 电机泵体正圆 (直径 40px)
        pumpCircle: { cx: 25, cy: 35, r: 20, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 内部核心文字 "M" (绝对居中)
        mSymbol: {
            text: "M", x: 25, y: 39,
            fill: "#FFFFFF", fontSize: 13, textAnchor: "middle", fontWeight: "bold", fontFamily: "Arial"
        },

        // 下方泵位号
        label: {
            text: "增压泵 1", x: 25, y: 68,
            fill: "#94A3B8", fontSize: 7.5, textAnchor: "middle", fontFamily: "Arial"
        }
    }),
    ports: [
        // ★ 核心要求：仅保留顶部 1 个电缆接入端口，挂接动力电缆！
        { g: "top", ids: ["cableIn"], xs: [25], ys: [0] }
    ]
};

// 9. 可燃气体传感器
SYMBOL_DEFS.Sys_Gas_Detector_LEL = {
    width: 50,
    height: 70,
    color: "#FACC15", // 警示黄
    markup: [
        { tagName: "line", selector: "cableLead" },
        { tagName: "circle", selector: "meterRound" },  // 防爆大圆壳
        { tagName: "circle", selector: "exBadge" },     // 微型 Ex 标识圆
        { tagName: "text", selector: "exText" },
        { tagName: "line", selector: "centerLine" },    // 中部分割线
        { tagName: "text", selector: "codeAIT" },       // "AIT"
        { tagName: "text", selector: "unitLEL" },       // "LEL%"
        // 底部气体传感探头
        { tagName: "rect", selector: "probeHead" },
        { tagName: "line", selector: "filterMesh1" },
        { tagName: "line", selector: "filterMesh2" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        cableLead: { x1: 25, y1: 0, x2: 25, y2: 12, stroke: c, strokeWidth: 0.5 },
        // 仪表正圆 (圆心 25,30, 半径 18)
        meterRound: { cx: 25, cy: 30, r: 18, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 左上方防爆标志 "Ex"
        exBadge: { cx: 16, cy: 20, r: 4, fill: "#FACC15", stroke: "none" },
        exText: { text: "Ex", x: 16, y: 18, fill: "#0A0E1A", fontSize: 5, textAnchor: "middle", fontWeight: "bold" },

        centerLine: { x1: 10, y1: 30, x2: 40, y2: 30, stroke: "#475569", strokeWidth: 0.5 },
        codeAIT: { text: "GD", x: 25, y: 26, fill: "#38BDF8", fontSize: 9, textAnchor: "middle", fontWeight: "bold" },
        unitLEL: { text: "LEL %", x: 25, y: 37, fill: "#FACC15", fontSize: 7, textAnchor: "middle", fontWeight: "bold" },

        // 底部金属探头 (带防爆双重细滤网)
        probeHead: { x: 18, y: 48, width: 14, height: 16, fill: "#1E293B", stroke: c, strokeWidth: 0.5, rx: 1.5 },
        filterMesh1: { x1: 18, y1: 53, x2: 32, y2: 53, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },
        filterMesh2: { x1: 18, y1: 58, x2: 32, y2: 58, stroke: c, strokeWidth: 0.5, strokeDasharray: "2,2" },

        label: { text: "可燃气体", x: 25, y: 70, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [25], ys: [0] }
    ]
};

// 10. 硫化氢气体传感器
SYMBOL_DEFS.Sys_Gas_Detector_H2S = {
    width: 50,
    height: 70,
    color: "#EF4444", // 剧毒危险红
    markup: [
        { tagName: "line", selector: "cableLead" },
        { tagName: "circle", selector: "meterRound" },  // 防爆大圆壳
        { tagName: "circle", selector: "exBadge" },     // 微型 Ex 标识圆
        { tagName: "text", selector: "exText" },
        { tagName: "line", selector: "centerLine" },
        { tagName: "text", selector: "gasFormula" },    // "H2S"
        { tagName: "text", selector: "unitPPM" },       // "PPM"
        // 底部电化学传感电极探头
        { tagName: "rect", selector: "sensorCell" },
        { tagName: "circle", selector: "breathHole" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        cableLead: { x1: 25, y1: 0, x2: 25, y2: 12, stroke: c, strokeWidth: 0.5 },
        meterRound: { cx: 25, cy: 30, r: 18, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },
        // 左上方防爆标志 "Ex"
        exBadge: { cx: 16, cy: 20, r: 4, fill: "#FACC15", stroke: "none" },
        exText: { text: "Ex", x: 16, y: 18, fill: "#0A0E1A", fontSize: 5, textAnchor: "middle", fontWeight: "bold" },
        centerLine: { x1: 10, y1: 30, x2: 40, y2: 30, stroke: "#475569", strokeWidth: 0.5 },

        // 核心化学分子式 "H2S" 与浓度单位 "PPM"
        gasFormula: { text: "H₂S", x: 25, y: 25.5, fill: "#EF4444", fontSize: 9.5, textAnchor: "middle", fontWeight: "bold" },
        unitPPM: { text: "PPM", x: 25, y: 37, fill: "#E2E8F0", fontSize: 7, textAnchor: "middle", fontWeight: "bold" },

        // 底部电化学透气式探头
        sensorCell: { x: 18, y: 48, width: 14, height: 16, fill: "#1E293B", stroke: c, strokeWidth: 0.5, rx: 1.5 },
        breathHole: { cx: 25, cy: 56, r: 3, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        label: { text: "硫化氢检测", x: 25, y: 70, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [25], ys: [0] }
    ]
};

// 11. 防爆风机
SYMBOL_DEFS.Sys_Ex_Fan_Motor = {
    width: 60,
    height: 60,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "cableLead" },
        // 外壳正圆 (圆心 30, 35, 半径 22)
        { tagName: "circle", selector: "outerCircle" },
        // 内部三叶风扇旋转叶片
        { tagName: "path", selector: "blade1" },
        { tagName: "path", selector: "blade2" },
        { tagName: "path", selector: "blade3" },
        // ★ 标志性防爆小六边形与 "Ex" 标志 (位于左上方 14, 18)
        { tagName: "polygon", selector: "exBadge" },
        { tagName: "text", selector: "exText" },
        { tagName: "text", selector: "label" },
        { tagName: "text", selector: "spec" }
    ],
    attrs: c => ({
        cableLead: { x1: 30, y1: 0, x2: 30, y2: 13, stroke: c, strokeWidth: 0.5 },
        outerCircle: { cx: 30, cy: 35, r: 22, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5 },

        // 三叶风机叶片轮廓
        blade1: { d: "M 30 15 A 18 18 0 0 1 30 35 A 18 18 0 0 0 30 15 Z", fill: "none", stroke: c, strokeWidth: 0.5 },
        blade2: { d: "M 13 45 A 18 18 0 0 1 30 35 A 18 18 0 0 0 13 45 Z", fill: "none", stroke: c, strokeWidth: 0.5 },
        blade3: { d: "M 47 45 A 18 18 0 0 1 30 35 A 18 18 0 0 0 47 45 Z", fill: "none", stroke: c, strokeWidth: 0.5 },

        // 防爆标志六边形 (金黄色)
        exBadge: { points: "14,14 18,16 18,20 14,22 10,20 10,16", fill: "#FACC15", stroke: "#CA8A04", strokeWidth: 0.5 },
        exText: { text: "Ex", x: 14, y: 15.5, fill: "#0A0E1A", fontSize: 4.8, textAnchor: "middle", fontWeight: "bold" },

        label: { text: "FAN", x: 30, y: 60, fill: "#E2E8F0", fontSize: 9, textAnchor: "middle", fontWeight: "bold" },
        spec: { text: "防爆排风机", x: 30, y: 55, fill: "#94A3B8", fontSize: 6.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [30], ys: [0] }
    ]
};

// 12. 防爆工业空调
SYMBOL_DEFS.Sys_Ex_Air_Conditioner = {
    width: 80,
    height: 60,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "cableLead" },
        { tagName: "rect", selector: "caseBody" },       // 空调矩形主体
        { tagName: "line", selector: "louver1" },        // 进风百叶窗线条
        { tagName: "line", selector: "louver2" },
        { tagName: "line", selector: "louver3" },
        { tagName: "circle", selector: "fanVent" },      // 出风口风扇圆圈
        { tagName: "path", selector: "fanVane" },
        // 防爆标志
        { tagName: "polygon", selector: "exBadge" },
        { tagName: "text", selector: "exText" },
        { tagName: "text", selector: "acText" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        cableLead: { x1: 20, y1: 0, x2: 20, y2: 12, stroke: c, strokeWidth: 0.5 },
        caseBody: { x: 5, y: 12, width: 70, height: 44, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5, rx: 3 },

        // 左半部百叶窗进风格栅 (x: 10~35)
        louver1: { x1: 10, y1: 22, x2: 32, y2: 22, stroke: "#64748B", strokeWidth: 0.5 },
        louver2: { x1: 10, y1: 28, x2: 32, y2: 28, stroke: "#64748B", strokeWidth: 0.5 },
        louver3: { x1: 10, y1: 34, x2: 32, y2: 34, stroke: "#64748B", strokeWidth: 0.5 },

        // 右半部出风冷凝风口 (圆心 54, 30, 半径 11)
        fanVent: { cx: 54, cy: 30, r: 11, fill: "#1E293B", stroke: c, strokeWidth: 0.5 },
        fanVane: { d: "M 48 30 H 60 M 54 24 V 36", stroke: "#38BDF8", strokeWidth: 0.5 },

        // 防爆六边形标牌 (右上角 69, 17)
        exBadge: { points: "69,15 73,17 73,21 69,23 65,21 65,17", fill: "#FACC15", stroke: "none" },
        exText: { text: "Ex", x: 69, y: 17, fill: "#0A0E1A", fontSize: 4.8, textAnchor: "middle", fontWeight: "bold" },

        acText: { text: "AIR CONDITIONER", x: 28, y: 46, fill: "#38BDF8", fontSize: 4.5, textAnchor: "middle", fontWeight: "bold" },
        label: { text: "空调系统 (EX)", x: 40, y: 60, fill: "#CBD5E1", fontSize: 6.5, textAnchor: "middle", fontWeight: "bold" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [20], ys: [0] }
    ]
};

// 13. 防爆风机开关
SYMBOL_DEFS.Sys_Ex_Switch_Fan = {
    width: 40,
    height: 50,
    color: "#FACC15", // 警示黄
    markup: [
        { tagName: "line", selector: "cableLead" },
        { tagName: "rect", selector: "boxBody" },        // 铸铝密封防爆箱体
        // 四角防爆螺栓
        { tagName: "circle", selector: "boltTL" }, { tagName: "circle", selector: "boltTR" },
        { tagName: "circle", selector: "boltBL" }, { tagName: "circle", selector: "boltBR" },
        // 中间防爆旋转手柄
        { tagName: "circle", selector: "knobBase" },
        { tagName: "rect", selector: "knobLever" },
        { tagName: "text", selector: "statusText" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        cableLead: { x1: 20, y1: 0, x2: 20, y2: 12, stroke: c, strokeWidth: 0.5 },
        boxBody: { x: 5, y: 12, width: 30, height: 34, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5, rx: 2 },

        // 四角紧固螺丝沉孔
        boltTL: { cx: 9, cy: 16, r: 1.2, fill: "#64748B", stroke: "none" },
        boltTR: { cx: 31, cy: 16, r: 1.2, fill: "#64748B", stroke: "none" },
        boltBL: { cx: 9, cy: 42, r: 1.2, fill: "#64748B", stroke: "none" },
        boltBR: { cx: 31, cy: 42, r: 1.2, fill: "#64748B", stroke: "none" },

        // 防爆旋钮手柄
        knobBase: { cx: 20, cy: 28, r: 7, fill: "#1E293B", stroke: c, strokeWidth: 0.5 },
        knobLever: { x: 18.5, y: 22, width: 3, height: 12, fill: "#EF4444", stroke: "none", rx: 1 },

        statusText: { text: "0 - 1", x: 20, y: 39, fill: "#FACC15", fontSize: 5, textAnchor: "middle", fontWeight: "bold" },
        label: { text: "风机强启", x: 20, y: 50, fill: "#E2E8F0", fontSize: 5.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [20], ys: [0] }
    ]
};

// 14. 防爆照明开关
SYMBOL_DEFS.Sys_Ex_Switch_Lighting = {
    width: 40,
    height: 50,
    color: "#38BDF8",
    markup: [
        { tagName: "line", selector: "cableLead" },
        { tagName: "rect", selector: "boxBody" },
        { tagName: "circle", selector: "boltTL" }, { tagName: "circle", selector: "boltTR" },
        { tagName: "circle", selector: "boltBL" }, { tagName: "circle", selector: "boltBR" },
        // 拨动开关手柄
        { tagName: "line", selector: "toggleStem" },
        { tagName: "circle", selector: "toggleBall" },
        // 照明小灯泡符号 (带光芒线)
        { tagName: "circle", selector: "bulb" },
        { tagName: "line", selector: "cross1" },
        { tagName: "line", selector: "cross2" },
        { tagName: "text", selector: "label" }
    ],
    attrs: c => ({
        cableLead: { x1: 20, y1: 0, x2: 20, y2: 12, stroke: c, strokeWidth: 0.5 },
        boxBody: { x: 5, y: 12, width: 30, height: 34, fill: "#0A0E1A", stroke: c, strokeWidth: 0.5, rx: 2 },

        boltTL: { cx: 9, cy: 16, r: 1.2, fill: "#64748B", stroke: "none" },
        boltTR: { cx: 31, cy: 16, r: 1.2, fill: "#64748B", stroke: "none" },
        boltBL: { cx: 9, cy: 42, r: 1.2, fill: "#64748B", stroke: "none" },
        boltBR: { cx: 31, cy: 42, r: 1.2, fill: "#64748B", stroke: "none" },

        // 拨动金属杆与端头小圆球
        toggleStem: { x1: 15, y1: 30, x2: 25, y2: 24, stroke: "#CBD5E1", strokeWidth: 0.5 },
        toggleBall: { cx: 25, cy: 24, r: 2.2, fill: "#FACC15", stroke: "none" },

        // 内部照明指示小标志
        bulb: { cx: 20, cy: 37, r: 3.5, fill: "none", stroke: "#38BDF8", strokeWidth: 0.5 },
        cross1: { x1: 17.5, y1: 34.5, x2: 22.5, y2: 39.5, stroke: "#38BDF8", strokeWidth: 0.5 },
        cross2: { x1: 17.5, y1: 39.5, x2: 22.5, y2: 34.5, stroke: "#38BDF8", strokeWidth: 0.5 },

        label: { text: "照明开关", x: 20, y: 50, fill: "#E2E8F0", fontSize: 5.5, textAnchor: "middle" }
    }),
    ports: [
        { g: "top", ids: ["cableIn"], xs: [20], ys: [0] }
    ]
};


// ★ 电缆定义（Cable Definition）
//
//   需求：① 电缆定义方向要和导线走向一致 ② 支持 Tab 旋转
//   做法：把「电缆定义」当作挂在导线上的标签，朝向由 edge.data.cableLabelRot 决定：
//     · 默认朝向 = 导线走向 —— 水平线 → 文字水平放线上方；垂直线 → 文字旋转 90° 放线右侧
//     · Tab 键循环 4 个朝向：线上方 → 线右侧 → 线下方 → 线左侧（后两个是旋转态）
//   数据：edge.data.{wireNumber,cableSpec,cableUsage,cableLabelRot,isIndustrialCable}


// 4 个可选朝向（顺时针循环，Tab 步进）
window.CABLE_ROT_STATES = ["h-above", "v-right", "h-below", "v-left"];
window.CABLE_ROT_LABEL = {
    "h-above": "水平·线上方",
    "v-right": "垂直·线右侧",
    "h-below": "水平·线下方",
    "v-left": "垂直·线左侧",
};

// 导线走向：水平(h) / 垂直(v)。取首末锚点主轴判定，与线号排版规则一致。
window.cableWireAxisOf = function (edge) {
    if (!edge || !edge.isEdge || !edge.isEdge()) return "h";
    let s = null, t = null;
    try { s = edge.getSourcePoint(); t = edge.getTargetPoint(); } catch (e) { return "h"; }
    if (!s || !t) return "h";
    const dx = Math.abs(Number(t.x) - Number(s.x));
    const dy = Math.abs(Number(t.y) - Number(s.y));
    if (!isFinite(dx) || !isFinite(dy)) return "h";
    return dy > dx ? "v" : "h";
};

// 导线走向 → 默认朝向（水平线 → 线上方；垂直线 → 线右侧）
window.defaultCableRotFor = function (edge) {
    return window.cableWireAxisOf(edge) === "v" ? "v-right" : "h-above";
};

// 朝向 → 标签几何（偏移 + 文字旋转）。旋转态同时作用于底框与文字，保证整体一起转。
function cableLabelGeom(state) {
    switch (state) {
        case "v-right": return { offset: { x: 10, y: 0 }, transform: "rotate(-90)" };
        case "h-below": return { offset: { x: 0, y: 9 }, transform: "" };
        case "v-left": return { offset: { x: -10, y: 0 }, transform: "rotate(-90)" };
        default: return { offset: { x: 0, y: -9 }, transform: "" };
    }
}

// 电缆定义显示文本：如 "W1: 5*10mm² (AC380V主电源)"
//   ★ 幂等归一（2026-10-18）：spec 自带括号用途（预设清单写法 "2*2*1.5mm² (电磁阀/报警信号)"）
//     时先拆开 —— 否则与 usage 参数会拼出两遍用途
//     （"…(电磁阀/报警信号) (电磁阀/报警信号)"，蓝图/AI/水合三条新路径都踩过）。
function cableDefinitionText(code, spec, usage) {
    const c = String(code || "").trim();
    let s = String(spec || "").trim();
    let u = String(usage || "").trim();
    const m = /^(.*?)\s*\(([^()]*)\)\s*$/.exec(s);
    if (m) {
        if (!u) u = m[2].trim();
        s = m[1].trim();
    }
    let core = c;
    if (s) core = core ? (c + ": " + s) : s;
    if (u) core = core ? (core + " (" + u + ")") : ("(" + u + ")");
    return core || "电缆";
}

// 按 data 重绘标签（不改 data）
function paintCableDefinition(edge) {
    if (!edge || !edge.isEdge || !edge.isEdge()) return;
    const d = edge.getData() || {};
    const state = window.CABLE_ROT_STATES.indexOf(d.cableLabelRot) >= 0
        ? d.cableLabelRot
        : window.defaultCableRotFor(edge);
    const geom = cableLabelGeom(state);
    const text = cableDefinitionText(d.wireNumber, d.cableSpec, d.cableUsage);

    const textAttrs = {
        text: text,
        fill: "#E2E8F0",
        fontSize: 8,
        fontFamily: "Arial, sans-serif",
        fontWeight: "bold",
        // 与线号标签保持同一套居中锚点：X6 才能把标签按"中心点 + offset"对齐到导线上，
        // 否则文字会从锚点往右下铺开，看起来永远偏在一侧。
        textAnchor: "middle",
        textVerticalAnchor: "middle",
        // ★ 必须显式打开命中：X6 默认给导线标签的文字设 pointer-events:none，
        //   原来有 body(rect) 底框时底框承担命中面积，去掉底框后
        //   "电缆定义"整块区域就变成了击穿区 —— 点它命中的是画布 svg，
        //   于是既选不中导线，也拖不动，Tab 也因为没有选中而毫无反应。
        pointerEvents: "visiblePainted",
    };
    // 旋转态：文字自身旋转即可（已经没有底框，不存在"框与文字错位"）
    if (geom.transform) textAttrs.transform = geom.transform;

    // ★ 命中矩形：透明不可见，只为把"文字整块面积"变成可点可拖区域。
    //   fill:"transparent" 是"有填充颜色但全透明"，仍然参与命中测试
    //   （区别于 fill:"none" —— 那是彻底不参与命中）；
    //   再加 pointerEvents:"all" 兜底，任何情况下都能被点到。
    //   宽度按"中日韩字符算 2 个半角"估算，与工程内其它地方的字宽算法一致。
    const halfUnits = text.replace(/[^\x00-\xff]/g, "aa").length;
    const hitW = Math.max(28, Math.round(halfUnits * 4.8) + 8);
    const hitH = 14;
    // ★ 旋转态：矩形以锚点为中心且左右上下对称，所以"宽高对调"即可与竖排文字对齐，
    //   不必再给矩形挂 transform —— 这样"一个旋转标签只产生 1 条 -90° 矩阵"的
    //   既有 DOM 契约（syscable-probe 的 countRot90）保持不变。
    const boxW = geom.transform ? hitH : hitW;
    const boxH = geom.transform ? hitW : hitH;
    const hitAttrs = {
        x: -boxW / 2,
        y: -boxH / 2,
        width: boxW,
        height: boxH,
        fill: "transparent",
        stroke: "none",
        pointerEvents: "all",
    };

    edge.setLabels([
        {
            // ★ 只渲染"透明命中矩形 + 文字"，**没有任何可见边框** → 电缆定义没有边框，
            //   但依然可以点选 / 拖动 / Tab 旋转。
            //   旧实现同时给 body(rect) 和 label(text) 设 transform，X6 会把
            //   "rotate(-90)" 归一化成 matrix(0,-1,1,0,…)：两条图元各自以自身
            //   几何中心为旋转原点，结果"文字竖起来了、边框还横在别处"，
            //   视觉上就是文字与边框分离。去掉"可见"边框后问题从根上消失。
            //
            //   ★ 为什么不能只留文字（踩过的坑，反向验证过 8 条断言全红）：
            //     X6 默认给导线标签的文字设 pointer-events:none，原来靠 body(rect)
            //     承担命中面积。去掉底框后"电缆定义"整块变成击穿区 ——
            //     点它命中的是画布 svg，于是选不中、拖不动、Tab 也毫无反应。
            markup: [
                { tagName: "rect", selector: "hit" },
                { tagName: "text", selector: "label" },
            ],
            position: { distance: 0.5, offset: geom.offset },
            attrs: { hit: hitAttrs, label: textAttrs },
        },
    ]);
}

// 设置选中导线为特定电缆规格（电缆定义方向默认跟随导线走向）
window.setEdgeCableSpec = function (edgeId, cableCode, cableSpec, usageDesc, rotState) {
    const edge = graph.getCellById(edgeId);
    if (!edge || !edge.isEdge()) return { ok: false, message: "未选中导线" };

    // ★ 规格里带括号用途（预设清单写法 "2*2*1.5mm² (电磁阀/报警信号)"）时拆开归一：
    //   data 里存干净的 spec + usage（与 editCableDefinition / inferCableForNodes 的
    //   内部形态一致），避免 cableDefinitionText 拼出两遍用途。
    let spec = String(cableSpec || "").trim();
    let usage = String(usageDesc || "").trim();
    const paren = spec.indexOf("(");
    if (paren > 0) {
        if (!usage) usage = spec.slice(paren + 1).replace(/\)\s*$/, "").trim();
        spec = spec.slice(0, paren).trim();
    }

    const data = edge.getData() || {};
    data.wireNumber = cableCode || data.wireNumber || "";
    data.cableSpec = spec;
    data.cableUsage = usage;
    data.isIndustrialCable = true;
    // 已有手动朝向就沿用；否则按导线走向给默认朝向
    data.cableLabelRot = (window.CABLE_ROT_STATES.indexOf(rotState) >= 0)
        ? rotState
        : (window.CABLE_ROT_STATES.indexOf(data.cableLabelRot) >= 0
            ? data.cableLabelRot
            : window.defaultCableRotFor(edge));
    edge.setData(data);

    paintCableDefinition(edge);

    const fullCableText = cableDefinitionText(data.wireNumber, data.cableSpec, data.cableUsage);
    postToHost({
        type: "statusNotice",
        message: `已应用电缆定义: ${fullCableText}（朝向 ${window.CABLE_ROT_LABEL[data.cableLabelRot] || data.cableLabelRot}；选中导线按 Tab 可旋转）`,
    });
    return { ok: true, message: fullCableText, rot: data.cableLabelRot };
};

// Tab 旋转电缆定义：在当前朝向基础上顺时针走一步（可传 dir=±1）
window.rotateCableDefinition = function (edgeId, dir) {
    const edge = graph.getCellById(edgeId);
    if (!edge || !edge.isEdge()) return { ok: false, message: "未选中导线" };
    const data = edge.getData() || {};
    const states = window.CABLE_ROT_STATES;
    let idx = states.indexOf(data.cableLabelRot);
    if (idx < 0) idx = states.indexOf(window.defaultCableRotFor(edge));
    const step = (Number(dir) < 0) ? -1 : 1;
    idx = ((idx + step) % states.length + states.length) % states.length;
    data.cableLabelRot = states[idx];
    edge.setData(data);
    paintCableDefinition(edge);
    postToHost({
        type: "statusNotice",
        message: "电缆定义方向：" + (window.CABLE_ROT_LABEL[data.cableLabelRot] || data.cableLabelRot),
    });
    return { ok: true, rot: data.cableLabelRot };
};

// 显式指定朝向（Ribbon 可调用）
window.setCableDefinitionRot = function (edgeId, state) {
    if (window.CABLE_ROT_STATES.indexOf(state) < 0) return { ok: false, message: "未知朝向" };
    const edge = graph.getCellById(edgeId);
    if (!edge || !edge.isEdge()) return { ok: false, message: "未选中导线" };
    const data = edge.getData() || {};
    data.cableLabelRot = state;
    data.isIndustrialCable = true;
    edge.setData(data);
    paintCableDefinition(edge);
    return { ok: true, rot: state };
};


// ★ 电缆规格预置清单 + 芯数智能推断（用户需求 5）
//
//   需求：自动连接自动放置的电缆定义，要使用**宿主预置的 CommonCablePresets**，
//         并根据连接的元件智能推断"应该是几芯电缆"。
//   做法：
//     1) 宿主启动时把 CommonCablePresets 下发到 window.setCablePresets([...])，
//        前端只保存引用 —— 预置清单永远是唯一真源；
//     2) 下面按元件类型给出"类别 + 建议芯数"，再拿类别关键词去预置清单里
//        **挑出真正的那一条预置规格**（清单改了 / 加了新规格，推断自动跟着变）；
//     3) 预置清单没命中（比如宿主清空了清单）才用内置兜底表。


// 宿主下发的预置清单（形如 "5*10mm² (AC380V主电源)"）
window.__CABLE_PRESETS = [];

// ★ 兜底预置清单：与宿主 ElectricalDesignViewModel.CommonCablePresets 保持一致。
//   只在"宿主还没下发清单 / 清单里没有对应类别"时兜底使用，
//   保证自动连接永远能挂上一条像样的规格，而不是显示一个 "?"。
window.CABLE_PRESET_FALLBACK = [
    "5*10mm² (AC380V主电源)",
    "5*4mm² (增压泵配电)",
    "5*2.5mm² (电机动力)",
    "3*4mm² (空调动力)",
    "3*2.5mm² (照明/加热)",
    "3*6mm² (仪表电源)",
    "6*1.0mm² (可燃气/毒气信号)",
    "2*2*1.5mm² (电磁阀/报警信号)",
    "2*1.5mm² (流量信号 4-20mA)",
    "6*2*1.5mm² (操作柱多芯线)",
];

window.setCablePresets = function (list) {
    window.__CABLE_PRESETS = Array.isArray(list) ? list.slice() : [];
    console.log("[电缆预置] 已接收 " + window.__CABLE_PRESETS.length + " 条预置规格");
    return window.__CABLE_PRESETS.length;
};

window.getCablePresets = function () {
    return (window.__CABLE_PRESETS || []).slice();
};

// 符号类型 → { 类别关键词, 建议芯数, 用途说明 }
//   芯数取值来自 IEC/石化系统图惯例：
//     3 芯 = 单相动力(L/N/PE)  5 芯 = 三相动力(L1/L2/L3/N/PE)
//     2 芯 = 4-20mA 信号       4 芯 = 2 对(双回路/电磁阀)   6/12 芯 = 多芯控制电缆
window.CABLE_INFER_RULES = {
    // ---- 动力类 ----
    Sys_Pump_Booster: { keyword: "增压泵配电", cores: 5, usage: "增压泵配电" },
    Sys_Ex_Fan_Motor: { keyword: "电机动力", cores: 5, usage: "电机动力" },
    Sys_Ex_Air_Conditioner: { keyword: "空调动力", cores: 3, usage: "空调动力" },
    Sys_Heater_Element: { keyword: "照明/加热", cores: 3, usage: "照明/加热" },
    Sys_Lighting_Lamp: { keyword: "照明/加热", cores: 3, usage: "照明/加热" },
    Sys_Power_Socket: { keyword: "照明/加热", cores: 3, usage: "照明/加热" },
    // ---- 信号类 ----
    Sys_Sensor: { keyword: "流量信号", cores: 2, usage: "流量信号 4-20mA" },
    Sys_Gas_Detector_LEL: { keyword: "可燃气/毒气信号", cores: 6, usage: "可燃气/毒气信号" },
    Sys_Gas_Detector_H2S: { keyword: "可燃气/毒气信号", cores: 6, usage: "可燃气/毒气信号" },
    Sys_Valve: { keyword: "电磁阀/报警信号", cores: 4, usage: "电磁阀/报警信号" },
    Sys_Alarm_SoundLight: { keyword: "电磁阀/报警信号", cores: 4, usage: "电磁阀/报警信号" },
    // ---- 就地控制（按钮盒/操作柱 → 多芯控制电缆）----
    Sys_Ex_Switch_Fan: { keyword: "操作柱多芯线", cores: 12, usage: "操作柱多芯线" },
    Sys_Ex_Switch_Lighting: { keyword: "操作柱多芯线", cores: 12, usage: "操作柱多芯线" },
};

// 控制箱 ↔ 控制箱：主电源进线
window.CABLE_INFER_POWER = { keyword: "AC380V主电源", cores: 5, usage: "AC380V主电源" };
// 完全无法识别时的兜底
window.CABLE_INFER_FALLBACK = { keyword: "AC380V主电源", cores: 5, usage: "AC380V主电源" };

// 名称兜底规则（元件类型不在表里时，按中文名/英文名猜类别）
window.CABLE_INFER_NAME_RULES = [
    [/泵|Pump/i, "增压泵配电"],
    [/风机|风扇|Fan|Motor|电机/i, "电机动力"],
    [/空调|AirCond|Condenser/i, "空调动力"],
    [/加热|Heater|电热/i, "照明/加热"],
    [/照明|灯|Light|Lamp/i, "照明/加热"],
    [/插座|Socket|Outlet/i, "照明/加热"],
    [/电磁阀|Valve|Sol/i, "电磁阀/报警信号"],
    [/报警|声光|Alarm/i, "电磁阀/报警信号"],
    [/检测器|变送|Detector|Transmitter/i, "可燃气/毒气信号"],
    [/传感器|Sensor|仪表|Meter/i, "流量信号"],
    [/按钮|操作柱|开关盒|Button|SwitchBox/i, "操作柱多芯线"],
];

// 规格 → 芯数。 "5*10mm²"→5 ; "3*4mm²"→3 ; "2*2*1.5mm²"→4(2 对) ; "6*2*1.5mm²"→12(6 对)
window.cableCoreCount = function (spec) {
    const s = String(spec || "").replace(/mm.*$/i, "").trim();
    const m = /^(\d+)(?:\s*\*\s*(\d+))?\s*\*\s*([\d.]+)$/.exec(s);
    if (!m) {
        const only = /^(\d+)$/.exec(s);
        return only ? parseInt(only[1], 10) : 0;
    }
    const a = parseInt(m[1], 10);
    const b = m[2] ? parseInt(m[2], 10) : 0;
    return b ? a * b : a;
};

// 在预置清单里按类别关键词挑规格；挑不到返回 ""
function pickPresetByKeyword(keyword) {
    const kw = String(keyword || "");
    if (!kw) return "";
    const lists = [window.__CABLE_PRESETS || [], window.CABLE_PRESET_FALLBACK || []];
    for (let i = 0; i < lists.length; i++) {
        const list = lists[i];
        for (let j = 0; j < list.length; j++) {
            if (String(list[j]).indexOf(kw) >= 0) return String(list[j]);
        }
    }
    return "";
}

// 由预置规格字符串（"5*10mm² (AC380V主电源)"）拆出 { spec, usage }
function splitPreset(preset) {
    const raw = String(preset || "").trim();
    if (!raw) return { spec: "", usage: "" };
    const i = raw.indexOf("(");
    if (i < 0) return { spec: raw, usage: "" };
    return { spec: raw.slice(0, i).trim(), usage: raw.slice(i + 1).replace(/\)\s*$/, "").trim() };
}

/**
 * ★ 核心：按两端元件推断电缆规格
 * @returns {{spec:string, usage:string, cores:number, keyword:string, preset:string, reason:string}}
 */
window.inferCableForNodes = function (fromNode, toNode) {
    const typeOf = (n) => (n && n.getData ? ((n.getData() || {}).symbolType || "") : "");
    const nameOf = (n) => {
        const d = (n && n.getData ? (n.getData() || {}) : {});
        if (d.label) return String(d.label);
        const def = (typeof SYMBOL_DEFS !== "undefined") ? SYMBOL_DEFS[d.symbolType] : null;
        return (def && (def.label || def.name)) ? String(def.label || def.name) : String(d.symbolType || "");
    };
    const tA = typeOf(fromNode), tB = typeOf(toNode);
    const isCabinet = (t) => String(t) === "Sys_Cabinet";

    let rule = null, reason = "";
    if (isCabinet(tA) && isCabinet(tB)) {
        rule = window.CABLE_INFER_POWER;
        reason = "两端都是控制箱 → 主电源进线电缆";
    } else {
        // 优先用"非控制箱那一侧"（负载 / 仪表侧）来决定电缆规格
        const devNode = !isCabinet(tA) ? fromNode : toNode;
        const devType = typeOf(devNode);
        rule = window.CABLE_INFER_RULES[devType] || null;
        if (rule) {
            reason = devType + " → " + rule.usage;
        } else {
            // 类型不在表里：按名称猜
            const nm = nameOf(devNode) + " " + String(devType);
            for (let i = 0; i < window.CABLE_INFER_NAME_RULES.length; i++) {
                const pair = window.CABLE_INFER_NAME_RULES[i];
                if (pair[0].test(nm)) {
                    const kw = pair[1];
                    if (kw === "增压泵配电") rule = window.CABLE_INFER_RULES.Sys_Pump_Booster;
                    else if (kw === "电机动力") rule = window.CABLE_INFER_RULES.Sys_Ex_Fan_Motor;
                    else if (kw === "空调动力") rule = window.CABLE_INFER_RULES.Sys_Ex_Air_Conditioner;
                    else if (kw === "照明/加热") rule = window.CABLE_INFER_RULES.Sys_Lighting_Lamp;
                    else if (kw === "电磁阀/报警信号") rule = window.CABLE_INFER_RULES.Sys_Valve;
                    else if (kw === "可燃气/毒气信号") rule = window.CABLE_INFER_RULES.Sys_Gas_Detector_LEL;
                    else if (kw === "流量信号") rule = window.CABLE_INFER_RULES.Sys_Sensor;
                    else rule = window.CABLE_INFER_RULES.Sys_Ex_Switch_Fan;
                    reason = "按元件名称「" + nm.trim() + "」推断为 " + rule.usage;
                    break;
                }
            }
        }
    }
    if (!rule) {
        rule = window.CABLE_INFER_FALLBACK;
        reason = "无法识别元件类型 → 按主电源电缆兜底";
    }

    // ★ 从预置清单里取真正要用的那一条（宿主清单优先，内置兜底清单其次）
    const preset = pickPresetByKeyword(rule.keyword);
    const parts = preset ? splitPreset(preset) : { spec: "", usage: "" };
    const hostHasList = (window.__CABLE_PRESETS || []).length > 0;
    const spec = parts.spec || "";
    const usage = parts.usage || rule.usage;
    const cores = window.cableCoreCount(parts.spec) || rule.cores;

    let note = "";
    if (!preset) note = "（预置清单里没有「" + rule.keyword + "」，仅给出建议芯数）";
    else if (!hostHasList) note = "（宿主未下发预置清单，已套用内置兜底规格）";

    return {
        spec: spec,
        usage: usage,
        cores: cores,
        keyword: rule.keyword,
        preset: preset,
        reason: reason + note,
    };
};


// ★ 选中设备 → 再选中控制箱 → 自动连接电缆
//
//   需求：选中图形，再选中控制箱自动连接电缆。
//   实现：跟踪最后一次单击的「系统设备」（Sys_* 且非控制箱）；当随后单击控制箱
//         （Sys_Cabinet）时，在两元件最近的空闲端口间生成一根电缆导线，并套用电缆定义。
//   取消：点空白处 / Esc / 再次点同一设备。

window._pendingCableFrom = null;

window.clearPendingCableFrom = function () {
    const had = !!window._pendingCableFrom;
    window._pendingCableFrom = null;
    return had;
};

// 收集已被导线占用的端口（"cellId|portId"）
function busyPortKeySet() {
    const busy = new Set();
    graph.getEdges().forEach(e => {
        const s = e.getSource ? e.getSource() : {};
        const t = e.getTarget ? e.getTarget() : {};
        if (s && s.cell && s.port) busy.add(s.cell + "|" + s.port);
        if (t && t.cell && t.port) busy.add(t.cell + "|" + t.port);
    });
    return busy;
}

// 在两个节点间挑一对距离最近、且都未被占用的端口
function nearestFreePortPair(a, b, busy) {    const info = (typeof window.getPortWorldInfo === "function") ? window.getPortWorldInfo : null;
    const portsA = (a.getPorts ? a.getPorts() : []).filter(p => p && p.args && p.args.x !== undefined);
    const portsB = (b.getPorts ? b.getPorts() : []).filter(p => p && p.args && p.args.x !== undefined);
    let best = null;
    portsA.forEach(pa => {
        if (busy.has(a.id + "|" + pa.id)) return;
        const ia = info ? info(a, pa) : null;
        portsB.forEach(pb => {
            if (busy.has(b.id + "|" + pb.id)) return;
            const ib = info ? info(b, pb) : null;
            const dist = (ia && ib)
                ? Math.hypot(ia.x - ib.x, ia.y - ib.y)
                : 0;
            if (!best || dist < best.dist) best = { pa: pa.id, pb: pb.id, dist };
        });
    });
    return best;
}

/**
 * ★ 2026-10-24：控制箱端优先用「格兰头 G*」选端口（用户报障：自动连接走了固定口，没走格兰头）
 *   顺序：① 朝向对方那侧的空闲格兰头 → ② 任意侧最近的空闲格兰头 →
 *        ③ 一个空闲都没有 → 现场新建一个（同侧自动重排，端口 id 不变不断线）→ ④ 返回 null（调用方退回固定口）
 * @param {object} cell 控制箱节点
 * @param {{x:number,y:number}} towardPt 对方元件中心（用于选朝向/就近）
 * @param {Set<string>} busy 已占用端口集合，key = "cellId|portId"
 * @returns {string|null} 端口 id
 */
function pickGlandPortFor(cell, towardPt, busy, hintPort) {
    try {
        if (!cell || !window.GLAND_GROUP) return null;
        const ports = (cell.getPorts ? cell.getPorts() : []) || [];
        const glands = ports.filter(p => String(p.group || "") === window.GLAND_GROUP);
        const isFree = (p) => !busy.has(String(cell.id) + "|" + String(p.id));
        const free = glands.filter(isFree);

        const pos = cell.getPosition ? cell.getPosition() : { x: 0, y: 0 };
        const size = cell.getSize ? cell.getSize() : { width: 220, height: 76 };
        const cx = pos.x + (Number(size.width) || 220) / 2;
        const cy = pos.y + (Number(size.height) || 76) / 2;
        const dx = (towardPt ? towardPt.x : cx) - cx;
        const dy = (towardPt ? towardPt.y : cy) - cy;
        // 蓝图指定了固定口（hintPort）→ 侧向由它决定（C7 左 / C8 右 / 其余底）；
        // 否则按对方位置推。不提示时 nearestFreePortPair 会自己换口 ⇒ 箱侧端点乱跑、长线绕路。
        let side = null;
        if (hintPort) {
            side = (hintPort === "C7") ? "left" : (hintPort === "C8" ? "right" : "bottom");
        }
        if (!side) {
            side = Math.abs(dx) >= Math.abs(dy)
                ? (dx >= 0 ? "right" : "left")
                : (dy >= 0 ? "bottom" : "top");
        }

        const ptOf = (p) => {
            const a = (p.args || {});
            return { x: pos.x + (Number(a.x) || 0), y: pos.y + (Number(a.y) || 0) };
        };
        const nearest = (list) => {
            if (!list.length) return null;
            if (!towardPt) return list[0];
            let best = list[0], bd = Infinity;
            list.forEach((p) => {
                const q = ptOf(p);
                const d2 = (q.x - towardPt.x) * (q.x - towardPt.x) + (q.y - towardPt.y) * (q.y - towardPt.y);
                if (d2 < bd) { bd = d2; best = p; }
            });
            return best;
        };

        // ① 同侧空闲格兰头（最符合工艺：进线口朝对方）
        if (typeof window.glandPortSide === "function") {
            const sameSide = free.filter(p => window.glandPortSide(cell, p) === side);
            const pickSide = nearest(sameSide);
            if (pickSide) return String(pickSide.id);
        }
        // ② 任意侧最近空闲
        const pickAny = nearest(free);
        if (pickAny) return String(pickAny.id);
        // ③ 无空闲 → 现场新建（addGlandPortToCell 会做同侧重排，且不改已有端口 id）
        if (typeof window.addGlandPortToCell === "function") {
            const r = window.addGlandPortToCell(cell.id, side);
            if (r && r.ok && r.portId) return String(r.portId);
        }
    } catch (e) { /* 退回固定口 */ }
    return null;
}

// ★ 暴露给注入器复用：蓝图批量出图与交互式自动连接用**同一套**端口选择规则
window.pickGlandPortFor = pickGlandPortFor;

window.connectCableBetween = function (fromId, toId, opts) {
    const a = graph.getCellById(fromId);
    const b = graph.getCellById(toId);
    if (!a || !b || !a.isNode || !a.isNode() || !b.isNode || !b.isNode()) {
        return { ok: false, message: "未找到要连接的元件" };
    }
    if (a.id === b.id) return { ok: false, message: "不能把元件连到自己" };

    // 已直连则不重复生成
    const dup = graph.getEdges().some(e => {
        const s = e.getSource ? e.getSource() : {};
        const t = e.getTarget ? e.getTarget() : {};
        return (s.cell === a.id && t.cell === b.id) || (s.cell === b.id && t.cell === a.id);
    });
    if (dup) return { ok: false, message: "两个元件之间已经有一根电缆了" };

    const opt = opts || {};
    const busy = busyPortKeySet();
    const pair = nearestFreePortPair(a, b, busy);

    // ★ 2026-10-24：控制箱端改走格兰头（原来只挑"最近空闲端口"，固定口在边上更近 ⇒ 永远走固定口）
    const isCabinetNode = (n) => String((n.getData() || {}).symbolType || "") === "Sys_Cabinet";
    const centerOf = (n) => {
        const p = n.getPosition ? n.getPosition() : { x: 0, y: 0 };
        const s = n.getSize ? n.getSize() : { width: 60, height: 60 };
        return { x: p.x + (Number(s.width) || 60) / 2, y: p.y + (Number(s.height) || 60) / 2 };
    };
    let portA = pair ? pair.pa : null;
    let portB = pair ? pair.pb : null;
    // ★ 蓝图显式指定了端口（opt.fromPort/toPort）→ 尊重它（空闲时）。
    //   否则 nearestFreePortPair 会按"最近"自己换口，箱侧端点乱跑 ⇒ 长线 zigzag（实测 473 vs 174）。
    if (opt.fromPort && !busy.has(a.id + "|" + opt.fromPort)) portA = opt.fromPort;
    if (opt.toPort && !busy.has(b.id + "|" + opt.toPort)) portB = opt.toPort;
    // ★ opt.keepPorts：蓝图声明了显式拐点时必须保留原端口 —— 拐点坐标是按原端口算的，
    //   换端口会让折线绕路（实测 w2[-W1] len=264 > manh=224）。
    if (!opt.keepPorts) {
        if (isCabinetNode(a)) { const g = pickGlandPortFor(a, centerOf(b), busy, opt.fromPort); if (g) portA = g; }
        if (isCabinetNode(b)) { const g = pickGlandPortFor(b, centerOf(a), busy, opt.toPort); if (g) portB = g; }
    }

    const source = portA ? { cell: a.id, port: portA } : { cell: a.id };
    const target = portB ? { cell: b.id, port: portB } : { cell: b.id };

    // ★ 2026-10-24 方案B：批量建图（skill 蓝图出图）复用本函数 —— 支持指定编号/拐点/edgeId，
    //   批量模式不逐条选中，避免污染选区与状态栏。
    const wireNum = opt.wireNumber
        || ((typeof window.nextWireNumber === "function")
            ? window.nextWireNumber()
            : ("W" + (graph.getEdges().length + 1)));

    const hasVerts = Array.isArray(opt.vertices) && opt.vertices.length > 0;

    let edge = null;
    try {
        edge = graph.addEdge({
            id: opt.edgeId || undefined,
            router: hasVerts ? { name: "normal" } : window.manhattanWireRouter(),
            connector: hasVerts ? { name: "normal" } : { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } },
            source: source,
            target: target,
            vertices: hasVerts ? opt.vertices : undefined,
            zIndex: 10,
            attrs: {
                line: {
                    stroke: window.WIRE_DEFAULT_STROKE || "#38BDF8",
                    strokeWidth: 0.5,
                    targetMarker: null,
                    sourceMarker: null,
                },
            },
            data: { wireNumber: wireNum, isCable: true },
        });
        if (hasVerts) {
            try { edge.setData(Object.assign({}, edge.getData() || {}, { manualRouting: true })); } catch (e0) { }
        }
    } catch (e) {
        return { ok: false, message: "生成电缆失败: " + (e && e.message ? e.message : e) };
    }
    if (!edge) return { ok: false, message: "生成电缆失败" };

    if (typeof window.applyWireLabel === "function") { try { window.applyWireLabel(edge, wireNum); } catch (e) { } }

    // ★ 智能推断电缆规格：没显式指定时，按两端元件推断"应该是几芯电缆"，
    //   并从宿主下发的 CommonCablePresets 里挑出对应的那一条预置规格。
    const infer = (typeof window.inferCableForNodes === "function")
        ? window.inferCableForNodes(a, b)
        : { spec: "", usage: "", cores: 0, reason: "" };
    const spec = (opts && opts.spec) || infer.spec || "";
    const usage = (opts && opts.usage) || infer.usage || "";

    // 立刻套用电缆定义（方向默认跟随导线走向）
    window.setEdgeCableSpec(edge.id, wireNum, spec, usage);

    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();

    // 选中新生成的电缆，便于右侧属性面板 / Ribbon 电缆规格联动
    // ★ 批量建图（opts.batch）跳过：蓝图一次建几十根，逐条选中会污染选区/刷新属性面板
    if (!opt.batch) {
        try {
            const sel = graph.getPlugin("selection");
            if (sel && sel.cleanSelection) sel.cleanSelection();
            if (sel && typeof sel.select === "function") sel.select(edge);
        } catch (e) { }
        window.lastSelectedCell = edge;
        // 复用导线选中通知通道，让 WPF 右侧属性面板同步到这根新电缆
        try { graph.trigger("cell:click", { cell: edge, e: null }); } catch (e) { }
    }

    // 把"推断成了几芯"说清楚，用户才知道自动挂上去的规格是怎么来的
    let detail = "";
    if (!(opts && opts.spec) && infer.cores) {
        detail = "，已智能推断为 " + infer.cores + " 芯（" + infer.reason + "）";
    }
    return {
        ok: true,
        edgeId: edge.id,
        wireNumber: wireNum,
        spec: spec,
        usage: usage,
        cores: infer.cores,
        inferred: !(opts && opts.spec),
        message: "已生成电缆 " + wireNum + (spec ? "（" + spec + "，" + infer.cores + " 芯）" : "") + detail,
    };
};

// 系统图内单击：设备 ↔ 控制箱 两段式配对
graph.on("node:click", ({ node }) => {
    // 放置端口模式优先，避免与格兰头放置冲突
    if (window._pendingGlandSide) return;
    // 刚刚放置完格兰头的那一次单击不参与电缆配对（两个钩子同源触发）
    if (window.__glandPlacedAt && Date.now() - window.__glandPlacedAt < 400) return;
    if (!node || !node.isNode || !node.isNode()) return;

    const st = (node.getData && node.getData() || {}).symbolType;
    if (window.__symbolKindOf(st) !== "system") { window._pendingCableFrom = null; return; }

    if (st === "Sys_Cabinet") {
        const from = window._pendingCableFrom;
        window._pendingCableFrom = null;
        if (!from || from.id === node.id || !graph.getCellById(from.id)) return;
        const res = window.connectCableBetween(from.id, node.id);
        if (typeof postToHost === "function") {
            postToHost({ type: "statusNotice", message: res.message, ok: !!res.ok });
        }
        return;
    }

    // 设备：记为待连接源；重复点同一设备视为取消
    if (window._pendingCableFrom && window._pendingCableFrom.id === node.id) {
        window._pendingCableFrom = null;
        if (typeof postToHost === "function") {
            postToHost({ type: "statusNotice", message: "已取消电缆连接起点" });
        }
        return;
    }
    window._pendingCableFrom = node;
    const name = (node.getData && node.getData() || {}).label || st;
    if (typeof postToHost === "function") {
        postToHost({
            type: "statusNotice",
            message: "已选「" + name + "」为电缆起点，再单击控制箱即可自动连接电缆（Esc / 点空白取消）",
        });
    }
});

// 点空白 / Esc → 取消配对
graph.on("blank:click", () => { window._pendingCableFrom = null; });
window.addEventListener("keydown", e => {
    if (e.key === "Escape") window._pendingCableFrom = null;
});



// 规范化：给每个图元定义补上 symbolType 字段
//   —— buildPortsConfig / createComponentAt / 端口分组等大量逻辑都用
//      def.symbolType 判定元件类别（例如"中断点引出桩"、"电缆标记隐藏端口文字"），
//      但 SYMBOL_DEFS 里从未写入该字段，导致这些判定恒为 false。
//      这里统一补齐，避免逐个定义手工添加（也顺手让 def 自带类型信息）。

Object.keys(SYMBOL_DEFS).forEach(function (key) {
    const def = SYMBOL_DEFS[key];
    if (def && typeof def === 'object' && !def.symbolType) {
        def.symbolType = key;
    }
});

// 电缆标记：两端端口只用于"套在导线上做对齐吸附"，
// 绝不能把端口 id（in/out）当作元件文字画出来 → 隐藏端口标签与圆圈
if (SYMBOL_DEFS.Cable_Marker) {
    SYMBOL_DEFS.Cable_Marker.hidePortLabels = true;
}

// 中断点：提供"可见 + 大命中半径"的引出桩（grab_port），
// 让用户可以从中断点直接拉出一根悬空导线
if (SYMBOL_DEFS.InterruptionPoint) {
    SYMBOL_DEFS.InterruptionPoint.grabPort = true;
}


// ★ 系统符号「电缆连接端口」：给每个系统示意图符号挂上可吸附的电缆连接口
//
//   需求：系统图要有一个端口用来连接电缆 —— 导线可直接吸附到系统符号上。
//   做法：为每个 Sys_* 声明 1~3 个沿边端口（左/右/上/下），坐标吸附网格；
//        并把整个符号置为 hidePortLabels=true →
//          · 端口走透明的 aux_port 组（只保留命中面积，不画端子圆/端子号）；
//          · 从根上不产生"悬空端子"字样（沿用上一轮的约束）。
//   控制箱等需要"看得见"的格兰头（电缆进线口）时，由属性面板 / Ribbon 动态
//   追加 sys_gland 组端口（见 5.interactions.js addGlandPortToCell）。
//
//   位置比例 at：0=边上端 / 0.5=居中 / 1=边下端，最终吸附到当前网格步长。

(function attachSystemCablePorts() {
    // 仅给「自己没声明端口」的系统符号补默认电缆口；已声明的（如 Sys_Valve 底口）保持原样。
    //
    // ★ 控制箱：底部给**一排**电缆进线口（左→右 C1..C6），另保留左/右各一个备用口。
    //   现实里控制箱底部就是一排格兰头；只给一个底口时，现场设备侧的每根电缆
    //   都只能挤到同一个点上，导线必然在同一段通道上叠着画（用户报障："不允许导线共线"）。
    //   多口之后每根电缆各有各的进线口，走线天然分离。
    const PLAN = {
        Sys_Cabinet: [
            { g: "bottom", at: 0.14 }, { g: "bottom", at: 0.28 }, { g: "bottom", at: 0.42 },
            { g: "bottom", at: 0.58 }, { g: "bottom", at: 0.72 }, { g: "bottom", at: 0.86 },
            { g: "left", at: 0.5 }, { g: "right", at: 0.5 },
            // ★ Round 8：第 9 个口（底口，右侧）—— 追加在**数组末尾**，
            //   于是 id 顺延为 C9，前 8 个口（C1..C6 底 / C7 左 / C8 右）的
            //   编号与坐标**全部不变**，既有图纸的接线引用不受影响。
            //   用途：系统电缆图里「控制柜」要给两个电源箱各留一个进线口
            //   （C7 左口 ← 公共电源配电箱、C8 右口 ← 仪表电源配电箱），
            //   现场第 7 台设备（声光报警）改接 C9，避免与箱间电缆抢口。
            { g: "bottom", at: 0.93 },
        ],
    };
    const snap = (v) => window.snapToGridStep(v);

    const buildBuckets = (specs, W, H) => {
        const bySide = {};
        let seq = 0;
        specs.forEach((s) => {
            const id = "C" + (seq + 1);
            seq += 1;
            const vertical = (s.g === "left" || s.g === "right");
            const along = snap((vertical ? H : W) * s.at);
            const bucket = bySide[s.g] || (bySide[s.g] = { g: s.g, ids: [], xs: [], ys: [] });
            bucket.ids.push(id);
            if (vertical) {
                bucket.xs.push(s.g === "left" ? 0 : W);
                bucket.ys.push(along);
            } else {
                bucket.xs.push(along);
                // ★ 2026-10-24：y 也要吸附网格（原来直接 H=76，不是 5 的倍数 ⇒ 端口对不齐）
                bucket.ys.push(s.g === "top" ? 0 : snap(H));
            }
        });
        return Object.keys(bySide).map((side) => bySide[side]);
    };

    Object.keys(SYMBOL_DEFS).forEach((key) => {
        if (String(key).indexOf("Sys_") !== 0) return;
        const def = SYMBOL_DEFS[key];
        if (!def || typeof def !== "object") return;

        const hasOwn = Array.isArray(def.ports) && def.ports.length > 0;
        if (!hasOwn) {
            const W = Number(def.width) || 0;
            const H = Number(def.height) || 0;
            def.ports = buildBuckets(PLAN[key] || [{ g: "top", at: 0.5 }], W, H);
        }
        // 只提供吸附点，不显示端子号（不产生"悬空端子"字样）
        def.hidePortLabels = true;
    });
})();



// EPLAN 级「穿越相交自动捕获」引擎（Intersection Auto-Capturing）
//
//   ① 电缆定义线：一条横向蓝线穿过若干根导线 → 自动求交 + 在每个交点打线色标
//      （BK/BN/GNYE…）+ 按相交芯数自动改写规格（3x1.5mm²）。
//   ② 端子排穿越线：横向拉一条线穿过 3 根动力线 → 在 3 个交点自动生成
//      XT:1 / XT:2 / XT:3 三个接线端子。
//
//   三种图元（电缆定义线 / 电位定义点 / 设备连接点）的**几何定义**在 2.symboldef.js，
//   这里只管行为。所有入口都挂 window（项目约定：不依赖脚本加载顺序）。


// -------------------------------------------------------------------------
// 1. 核心数学：线段 AB 与线段 CD 是否实质相交（0<=s<=1 且 0<=t<=1），返回交点
//    ★ 坐标**绝不取整**：本工程网格步长的唯一真源是 window.getGridStep()（默认 5），
//      取整到"世界单位整数"反而会把交点从网格上挪下来。
// -------------------------------------------------------------------------
window.getLineSegmentsIntersection = function (p0x, p0y, p1x, p1y, p2x, p2y, p3x, p3y) {
    const s1x = p1x - p0x, s1y = p1y - p0y;
    const s2x = p3x - p2x, s2y = p3y - p2y;
    const denom = -s2x * s1y + s1x * s2y;
    // 平行 / 共线：不算相交（共线重叠在工程上不该被当成"穿过"）
    if (Math.abs(denom) < 1e-9) return null;
    const s = (-s1y * (p0x - p2x) + s1x * (p0y - p2y)) / denom; // CD 段参数
    const t = (s2x * (p0y - p2y) - s2y * (p0x - p2x)) / denom;  // AB 段参数
    if (s >= 0 && s <= 1 && t >= 0 && t <= 1) {
        return { x: p0x + t * s1x, y: p0y + t * s1y };
    }
    return null;
};

// -------------------------------------------------------------------------
// 2. 取一条边的**真实渲染折线**（世界坐标）
//    ★ 绝不能用 edge.getVertices()：它只有"用户手工拐点"，manhattan（正交）路由
//      自动生成的绕行段完全不在里面 —— 实测真实路径能跑到 y=200 而 cell bbox
//      从 y=220 才开始。只有渲染出来的 <path> 才是唯一真相
//      （同 1.graph.js 的 edgeHitsRect / 6.junctions.js 的 getPathEnds）。
//    ★ 边的 <path> 位于 viewport 之内、不含自身 transform → getPointAtLength()
//      返回的就是世界坐标（1.graph.js 的 edgeHitsRect 也是这么直接和世界矩形比的）。
// -------------------------------------------------------------------------
window.edgeWorldPolyline = function (edge) {
    const view = graph.renderer && typeof graph.renderer.findViewByCell === "function"
        ? graph.renderer.findViewByCell(edge)
        : null;
    const path = view && view.container ? view.container.querySelector("path") : null;
    if (path && typeof path.getTotalLength === "function" && typeof path.getPointAtLength === "function") {
        let len = 0;
        try { len = path.getTotalLength(); } catch (err) { len = 0; }
        if (len > 0) {
            const n = Math.max(2, Math.min(600, Math.ceil(len / 3)));
            const pts = [];
            for (let i = 0; i <= n; i += 1) {
                const p = path.getPointAtLength((len * i) / n);
                pts.push({ x: p.x, y: p.y });
            }
            return pts;
        }
    }
    // 退路：声明式折线（没有渲染路径时至少还能用）
    const pts = [edge.getSourcePoint()];
    (edge.getVertices ? edge.getVertices() : []).forEach(v => pts.push({ x: v.x, y: v.y }));
    pts.push(edge.getTargetPoint());
    return pts;
};

// 可被"穿越"的导线：真实导线（排除尺寸标注 / 手绘几何图元 / 端子跳线 / 预览线）
window.__isCrossableWire = function (edge) {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return false;
    const d = (edge.getData && edge.getData()) || {};
    if (d.isDimension || d.isGeometricPrimitive || d.isTerminalJumper) return false;
    if (d.isTerminalCrossingPreview) return false;
    return true;
};

// 一条线段与全图导线的所有交点（世界坐标；0.5 单位内去重；按 x 再按 y 排序）
window.collectWireCrossings = function (x1, y1, x2, y2) {
    const hits = [];
    graph.getEdges().forEach(edge => {
        if (!window.__isCrossableWire(edge)) return;
        const pts = window.edgeWorldPolyline(edge);
        for (let i = 0; i + 1 < pts.length; i += 1) {
            const inter = window.getLineSegmentsIntersection(
                x1, y1, x2, y2, pts[i].x, pts[i].y, pts[i + 1].x, pts[i + 1].y);
            if (!inter) continue;
            // 采样得到的相邻点都很近，同一条导线会在同一处命中多次 → 必须去重
            if (hits.some(h => Math.abs(h.x - inter.x) < 0.5 && Math.abs(h.y - inter.y) < 0.5)) continue;
            hits.push({ x: inter.x, y: inter.y, edge: edge });
        }
    });
    hits.sort((a, b) => (a.x - b.x) || (a.y - b.y));
    return hits;
};

// -------------------------------------------------------------------------
// 3. 电缆定义线：自动求交打标 + 自动改规格
//    线色序列按 IEC 60446 / GB/T 6995（从左到右依次分配）
// -------------------------------------------------------------------------
window.CABLE_CORE_COLORS = ["BK", "BN", "GNYE", "BU", "GY", "WH", "RD", "OG", "VT", "PK", "TQ", "YE"];

// 深色画布上的可读文字色：黑(BK)用红字、棕(BN)用琥珀字、黄绿(GNYE)用绿字…
window.CABLE_CORE_COLOR_HEX = {
    BK: "#DC2626",
    BN: "#B45309",
    GNYE: "#16A34A",
    BU: "#3B82F6",
    GY: "#94A3B8",
    WH: "#E2E8F0",
    RD: "#EF4444",
    OG: "#FB923C",
    VT: "#A855F7",
    PK: "#F472B6",
    TQ: "#2DD4BF",
    YE: "#FACC15",
};

// "3x1.5mm²" → "1.5mm²"（只取截面部分，供自动改写芯数时保留用户手填的截面）
window.cableSectionPart = function (specText) {
    const m = /x\s*([0-9]+(?:\.[0-9]+)?\s*(?:mm²|mm2)?)/i.exec(String(specText || ""));
    return m && m[1] ? m[1].trim() : "1.5mm²";
};

window.isCableDefinitionLine = function (cell) {
    if (!cell || typeof cell.isNode !== "function" || !cell.isNode()) return false;
    const d = (cell.getData && cell.getData()) || cell.data || {};
    return d.symbolType === "Cable_Definition_Line";
};

// 取电缆定义线蓝线的**世界坐标**线段
//   ★ 线长不是常量：工具箱里放出来的是默认 420，而"画一条线"生成的是**拖出来的长度**
//     （本体 cableLine.x2 = 节点宽度）→ 必须优先读本体 attrs，读不到才退回几何常量。
window.cableDefinitionWorldLine = function (cell) {
    const G = window.CABLE_DEF_LINE_GEOM || {};
    const pos = cell.getPosition();
    const lineX1 = (G.lineX1 !== undefined) ? G.lineX1 : 180;
    let lineX2 = (G.lineX2 !== undefined) ? G.lineX2 : 420;
    try {
        const a = cell.getAttrs ? cell.getAttrs() : null;
        const v = (a && a.cableLine) ? Number(a.cableLine.x2) : NaN;
        if (isFinite(v) && v > lineX1) lineX2 = v;
    } catch (err) { /* 读不到就用几何常量 */ }
    return {
        x1: pos.x + lineX1,
        x2: pos.x + lineX2,
        y: pos.y + (G.lineY !== undefined ? G.lineY : 46),
    };
};

window.updateCableIntersections = function (cableNode) {
    if (!window.isCableDefinitionLine(cableNode)) return 0;

    const G = window.CABLE_DEF_LINE_GEOM || {};
    const slots = G.markSlotCount || 12;
    const markY = G.markY !== undefined ? G.markY : 42;
    const geom = window.cableDefinitionWorldLine(cableNode);
    const hits = window.collectWireCrossings(geom.x1, geom.y, geom.x2, geom.y);
    const baseX = cableNode.getPosition().x;

    // ★ 一次性批量改 attrs：逐槽 setAttrByPath 会把一次拖动打散成几十次重绘。
    //   注意 setAttrs 是"按 selector 整块替换"，所以每块都必须**合并当前值**后再写
    //   （否则会丢掉 fontSize / textAnchor / fontFamily，文字立刻跑版）。
    const cur = (cableNode.getAttrs && cableNode.getAttrs()) || {};
    const merged = (sel, extra) => Object.assign({}, cur[sel] || {}, extra);
    const patch = {};
    for (let i = 1; i <= slots; i += 1) {
        const sel = "colorMark" + i;
        const hit = i <= hits.length ? hits[i - 1] : null;
        patch[sel] = merged(sel, hit ? {
            x: hit.x - baseX + 2, // 压在交点上、略偏右（与 EPLAN 原厂版式一致）
            y: markY,
            text: window.CABLE_CORE_COLORS[i - 1] || ("C" + i),
            fill: window.CABLE_CORE_COLOR_HEX[window.CABLE_CORE_COLORS[i - 1]] || "#7C2D12",
        } : { text: "" }); // 清掉多余的旧标（同一根电缆常从"穿 4 根"挪到"只穿 2 根"）
    }
    try { cableNode.setAttrs(patch); } catch (err) { console.warn("[电缆定义线] 打标失败:", err); }

    // 自动改规格：保留原有截面，只改芯数
    // ★ data.cableSpecLocked === true 时跳过（规格由蓝图/属性面板显式锁定，如按产品
    //   BuildCommonCablePresets 预设填写的 "5*10mm²"），芯色标记仍然自动刷新。
    const lockedSpec = !!(cableNode.getData && cableNode.getData() && cableNode.getData().cableSpecLocked);
    let spec = "";
    if (!lockedSpec && hits.length > 0) {
        let cur = "";
        try { cur = cableNode.getAttrByPath("tagSpec/text") || ""; } catch (err) { cur = ""; }
        spec = hits.length + "x" + window.cableSectionPart(cur);
        try { cableNode.setAttrByPath("tagSpec/text", spec); } catch (err) { }
    }

    const data = cableNode.getData() || {};
    // 锁定规格时芯数也以蓝图/面板为准（否则「5 芯规格 + 4 芯统计」自相矛盾）
    if (!lockedSpec) data.cableCoreCount = hits.length;
    if (spec) data.cableSpec = spec;
    if (data.attributes) {
        if (spec) data.attributes["规格型号"] = spec;
    }
    try { cableNode.setData(data); } catch (err) { }

    return hits.length;
};

// 「属性(元件): 电缆」对话框回写后同步铭牌（-W1 / 2x1.5mm² / 300/500V / 防爆风机电缆）
//   ★ 属性字典的键与铭牌槽位一一对应（CABLE_TAG_FIELDS 的反方向）；改了规格型号要
//     重新推断截面基准（cableSectionPart 读铭牌当前文字），所以顺手刷一次求交。
window.syncCableDefNameplate = function (cell, attributes) {
    if (!window.isCableDefinitionLine(cell)) return 0;
    const map = {
        tagBmk: "显示设备标识符",
        tagSpec: "规格型号",
        tagVoltage: "额定电压",
        tagDesc: "功能文本",
    };
    Object.keys(map).forEach((sel) => {
        const v = attributes ? attributes[map[sel]] : undefined;
        if (v === undefined || v === null) return;
        try { cell.setAttrByPath(sel + "/text", String(v)); } catch (err) { }
    });
    window.updateCableIntersections(cell);
    return 1;
};

window.refreshAllCableDefinitionLines = function () {
    let n = 0;
    graph.getNodes().forEach(node => {
        if (window.isCableDefinitionLine(node)) {
            window.updateCableIntersections(node);
            n += 1;
        }
    });
    return n;
};

// 导线网络变化（画线 / 删线 / 挪元件 / 拖拐点）后重算：防抖合并，图上没有电缆定义线就秒退
window.hasCableDefinitionLines = function () {
    return graph.getNodes().some(node => window.isCableDefinitionLine(node));
};

let _cableDefRefreshTimer = null;
window.scheduleCableDefinitionRefresh = function () {
    if (!window.hasCableDefinitionLines()) return;
    clearTimeout(_cableDefRefreshTimer);
    _cableDefRefreshTimer = setTimeout(() => {
        window.refreshAllCableDefinitionLines();
    }, 60);
};

// -------------------------------------------------------------------------
// 4. 电位定义点：按电位名自动配色 + 回写 data
//    ★ Round 5：配色**唯一真源** = window.POTENTIAL_COLORS（交流 L1/L2/L3/L/N/PE）
//      + window.POTENTIAL_DC_COLORS（直流 +24V / 0V）。
//      旧版这里自持一套硬编码色（PE=#22C55E、L1~L3=#EF4444、N=#06B6D4），
//      与导线配色表不一致 → 同一个"L1"在 PDP 上是红、在导线上是黄，用户一眼看出错。
// -------------------------------------------------------------------------
window.potentialThemeColor = function (potName) {
    const raw = String(potName || "").trim();
    const up = raw.toUpperCase().replace(/\s+/g, "");
    const ac = window.POTENTIAL_COLORS || {};
    const dc = window.POTENTIAL_DC_COLORS || {};
    if (up && up !== "NONE" && ac[up]) return ac[up].stroke;   // L1/L2/L3/L/N/PE
    if (dc[up]) return dc[up].stroke;                          // +24V / 0V
    // 别名兜底（地→PE、零→N、火→L、24V→+24V …）
    if (typeof window.normalizePotential === "function") {
        const k = window.normalizePotential(raw);
        if (k !== "NONE") {
            if (ac[k]) return ac[k].stroke;
            if (dc[k]) return dc[k].stroke;
        }
    }
    return window.WIRE_DEFAULT_STROKE || "#38BDF8";
};

window.updatePotentialPoint = function (cellId, potName, voltage, crossSection, wireColor) {
    const cell = graph.getCellById(cellId);
    if (!cell || typeof cell.isNode !== "function" || !cell.isNode()) return null;
    const data0 = cell.getData() || {};
    if (!/^Potential_(Definition|Connection)_Point$/.test(String(data0.symbolType || ""))) return null;

    const attrs0 = data0.attributes || {};
    const pick = (v, fallback) => (v === undefined || v === null || v === "" ? String(fallback || "") : String(v));
    const pName = pick(potName, attrs0["电位名称"] || "+24V").trim() || "+24V";
    // ★ 2026-10-27 新符号（6×6 微型斜划）的属性键改为「电压 / 截面」，
    //   旧图纸仍是「电压等级 / 导线截面」→ 两个键名都认，写回统一用新键。
    const vVal = pick(voltage, attrs0["电压"] || attrs0["电压等级"] || "").trim();
    const sec = pick(crossSection, attrs0["截面"] || attrs0["导线截面"] || "1.5mm²").trim();
    const colorCode = pick(wireColor, attrs0["导线颜色"] || "").trim();

    const specText = (vVal ? vVal + " " : "") + sec;
    const theme = window.potentialThemeColor(pName);

    // 1. 深度持久化回写 data（属性面板 / 图纸序列化都读这里）
    const data = cell.getData() || {};
    data.potentialName = pName;
    data.voltage = vVal;
    data.crossSection = sec;
    data.wireColor = colorCode;
    const nextAttrs = Object.assign({}, data.attributes || {});
    delete nextAttrs["电压等级"];
    delete nextAttrs["导线截面"];
    delete nextAttrs["导线颜色"];
    nextAttrs["电位名称"] = pName;
    nextAttrs["电压"] = vVal;
    nextAttrs["截面"] = sec;
    data.attributes = nextAttrs;
    try { cell.setData(data); } catch (err) { }

    // 2. 图面几何与文字同步（颜色跟着电位走）
    //   ★ 新符号只有 slashLine / potName / voltageSpec 三个 selector；
    //     旧图纸可能还在用 stem + ring（迁移函数会换成新 markup），两套都写一遍无害。
    try {
        cell.setAttrByPath("slashLine/stroke", theme);
        cell.setAttrByPath("stem/stroke", theme);
        cell.setAttrByPath("ring/stroke", theme);
        cell.setAttrByPath("potName/text", pName);
        cell.setAttrByPath("potName/fill", theme);
        cell.setAttrByPath("voltageSpec/text", specText);
    } catch (err) { console.warn("[电位定义点] 图面更新失败:", err); }

    return { name: pName, theme: theme, spec: specText };
};

// -------------------------------------------------------------------------
// 5. 端子排穿越线：在交点处自动生成 XT:1 / XT:2 / XT:3 …
// -------------------------------------------------------------------------
window.createTerminalsByCrossingLine = function (startX, startY, endX, endY, stripName) {
    const strip = (stripName && String(stripName).trim()) || "XT";
    const def = (typeof SYMBOL_DEFS !== "undefined") ? SYMBOL_DEFS.Terminal : null;
    if (!def) return [];

    const hits = window.collectWireCrossings(startX, startY, endX, endY);

    // ★ 先把**全部**走向算完，再落图：落下一个端子就会改动 manhattan 的障碍图，
    //   后面再算走向就可能被刚落的端子带偏。
    const plan = hits.map(function (h) {
        let axis = "vertical";
        try {
            if (typeof window.wireAxisAtPoint === "function") {
                axis = window.wireAxisAtPoint(h.edge, h.x, h.y);
            }
        } catch (err) { axis = "vertical"; }
        return { hit: h, axis: axis };
    });

    const made = [];
    plan.forEach(function (item, idx) {
        const h = item.hit;
        const number = String(idx + 1);
        const label = strip + ":" + number;
        let attrs = {};
        try {
            attrs = (typeof def.attrs === "function")
                ? def.attrs(def.color)
                : JSON.parse(JSON.stringify(def.attrs || {}));
        } catch (err) { attrs = {}; }
        if (attrs.label) attrs.label.text = number;
        if (attrs.stripTag) attrs.stripTag.text = strip;
        if (attrs.funcTag) attrs.funcTag.text = "";

        // ★ 端子本地竖轴在 x=10、圆心在 y=10 —— 直接以交点为圆心落位，
        //   绝不 snapToGridStep：端子必须**正好**骑在这根导线上（导线本身已是网格对齐的）。
        const node = graph.addNode({
            shape: "electrical-symbol",
            x: h.x - def.width / 2,
            y: h.y - def.height / 2,
            width: def.width,
            height: def.height,
            zIndex: 30, // 骑在导线上方，别被导线盖住
            data: {
                symbolType: "Terminal",
                strip: strip,
                number: number,
                label: label,
                isMainTerminal: true,
                attributes: { "端子排": strip, "功能": "" },
            },
            attrs: attrs,
            markup: def.markup,
            ports: (typeof buildPortsConfig === "function") ? buildPortsConfig(def, "Terminal") : [],
        });

        // ★ 端子朝向必须与**导线走向**一致（竖直导线 → 端子 vertical 贯穿；
        //   水平导线 → 端子 horizontal 贯穿）。朝向不对的话两段导线会拐着弯接过来。
        const want = item.axis === "horizontal" ? "horizontal" : "vertical";
        try {
            const cur = (node.getData() && node.getData().direction) || "vertical";
            if (cur !== want && typeof window.rotateTerminal === "function") {
                window.rotateTerminal(node);
            }
        } catch (err) { /* 朝向旋转失败不阻断生成 */ }

        // ★★ 真连接（本轮核心修复）：把被穿过的导线在交点处**真的打断成两段**，
        //    两段分别接到端子的 1 / 2 端口 —— 这样网表里才真的是"串进去一个端子"。
        //    老实现只把端子"浮"在导线上，原导线照样直通，两端根本没进端子。
        //    ★ 打断点必须**精确落在交点**上（opts.snap=false），不能吸附网格：
        //      端子圆心在交点上，两段导线端点就必须也在交点上，否则错开半个格。
        let split = null;
        if (typeof window.splitWireAtPoint === "function") {
            split = window.splitWireAtPoint(h.edge, h.x, h.y, node, "1", "2", { snap: false });
        }

        made.push({
            id: node.id,
            number: number,
            label: label,
            x: h.x,
            y: h.y,
            direction: want,
            broken: !!(split && split.before && split.after),
            edgeBefore: (split && split.before) ? split.before.id : null,
            edgeAfter: (split && split.after) ? split.after.id : null,
        });
    });

    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
    if (typeof postToHost === "function") {
        postToHost({
            type: "statusNotice",
            message: made.length > 0
                ? "端子排穿越线：已在 " + made.length + " 个交点断开导线并串入端子 "
                    + strip + ":1…" + made.length
                : "端子排穿越线：这条线没有穿过任何导线，未生成端子",
        });
    }
    console.log("[端子穿越生成] 划线相交生成端子 " + made.length + " 个（" + strip + "），已打断导线并串接");
    return made;
};

// -------------------------------------------------------------------------
// 6. 电缆定义线：划一条线 → 生成一条**保留**的电缆定义线
//    ★ 与"划线端子"是**同一个手势**：在导线上横向拖一条线、松开即落图；
//      区别是这条线**不消失**（它本身就是图纸上的电缆定义线），
//      而划线端子的预览线松手后被端子取代。
//    ★ 落图后由 updateCableIntersections 在每个交点打线色标（BK/BN/GNYE…），
//      并在左端显示电缆定义铭牌（-W1 / 3x1.5mm² / 300/500V / 用途）。
// -------------------------------------------------------------------------
window.createCableDefinitionByLine = function (x1, y1, x2, y2) {
    const def = (typeof SYMBOL_DEFS !== "undefined") ? SYMBOL_DEFS.Cable_Definition_Line : null;
    const G = window.CABLE_DEF_LINE_GEOM;
    if (!def || !G) return null;

    // 电缆定义线恒为水平线（EPLAN 的"电缆连接线"）：取拖拽的 Y 当线高，X 范围当线长
    const left = Math.min(x1, x2);
    const right = Math.max(x1, x2);
    const y = y1;

    // 蓝线本地从 lineX1 到 lineX2 → 反推节点位置与宽度，使**世界线正好等于拖出来的那段**：
    //   worldLine = [pos.x + lineX1, pos.x + width]  ⇒  pos.x = left - lineX1
    const step = (typeof window.getGridStep === "function") ? window.getGridStep() : 5;
    const width = Math.max(G.lineX1 + step, (right - left) + G.lineX1);

    let attrs = {};
    try {
        attrs = (typeof def.attrs === "function")
            ? def.attrs(def.color)
            : JSON.parse(JSON.stringify(def.attrs || {}));
    } catch (err) { attrs = {}; }
    // ★ 本体蓝线/命中带跟着画出长度走（几何常量只管"默认 420"，画线出来的不是 420）
    const stretch = { refX: 0, refY: 0, x2: width };
    if (attrs.cableLine) Object.assign(attrs.cableLine, stretch);
    if (attrs.cableHit) Object.assign(attrs.cableHit, stretch);

    const node = graph.addNode({
        shape: "electrical-symbol",
        x: left - G.lineX1,
        y: y - G.lineY,
        width: width,
        height: G.nodeHeight,
        zIndex: 20, // 标注线压在导线上方（EPLAN 原厂版式里蓝线是连续贯穿的）
        data: {
            symbolType: "Cable_Definition_Line",
            isEplanAnnotation: true,
            attributes: JSON.parse(JSON.stringify(def.defaultAttributes || {})),
        },
        attrs: attrs,
        markup: def.markup,
        ports: [], // 标注图元：不参与电气连接
    });

    // ★ 注释图元刚进图，导线的 manhattan 绕行要等一帧才被撤销 → 先立刻算一次，
    //   再延后一帧补算一次（node:added 钩子同样会补算，这里只是让首帧就尽量正确）。
    window.updateCableIntersections(node);
    setTimeout(function () {
        if (graph.getCellById(node.id) !== node) return;
        window.updateCableIntersections(node);
    }, 0);

    if (typeof postToHost === "function") {
        const n = (node.getData() && node.getData().cableCoreCount) || 0;
        postToHost({
            type: "statusNotice",
            message: n > 0
                ? "电缆定义线：已穿过 " + n + " 根导线，交点上打了线色标，规格自动改为 "
                    + (node.getAttrByPath("tagSpec/text") || "") + "；双击铭牌可改电缆定义"
                : "电缆定义线：已放置（这条线没有穿过任何导线，暂无线色标）；双击铭牌可改电缆定义",
        });
    }
    console.log("[电缆定义线] 划线段 (" + left + "," + y + ")-(" + right + "," + y + ") 已生成");
    return node;
};

// -------------------------------------------------------------------------
// 7. 穿越线绘制会话：划线端子 / 电缆定义线**共用同一套手势**
//    window.CROSSING_LINE_MODE = null | "terminal" | "cable"
//      · "terminal"：松开 → 每个交点**打断导线并串入端子**；预览线消失，可连续划
//      · "cable"   ：松开 → 生成**保留**的电缆定义线（打线色标 + 左端铭牌），画完即退出
// -------------------------------------------------------------------------
window.CROSSING_LINE_MODE = null;
window._crossingLineSession = null;
window._crossingLineOpts = {};
// ★ 向后兼容：老调用方 / 老探针读的布尔量（"是否处于端子划线模式"）
window.CURRENT_TERMINAL_LINE_MODE = false;

const CROSSING_LINE_HELP = {
    terminal: "【端子排穿越线】在若干根导线上按住左键拖一条线，松开即在每个交点**断开导线并串入** "
        + "XT:1…N 端子（端子朝向自动随导线走向）；可继续划线，按 Esc / 右键退出",
    cable: "【电缆定义线】在若干根导线上按住左键**横向**拖一条线，松开即生成一条保留的电缆定义线："
        + "交点自动打线色标（BK/BN/GNYE…），左端自动给出电缆定义铭牌，双击铭牌可改；"
        + "可继续划线，按 Esc / 右键退出",
};

window.startCrossingLine = function (mode, opts) {
    if (mode !== "terminal" && mode !== "cable") return false;
    // 与"绘制几何图元 / 待放置元件"互斥，避免两套捕获层互相打断
    if (typeof window.cancelDrawPrimitive === "function") window.cancelDrawPrimitive();
    if (typeof window.cancelPendingComponent === "function") window.cancelPendingComponent();

    window.CROSSING_LINE_MODE = mode;
    window.CURRENT_TERMINAL_LINE_MODE = (mode === "terminal");
    const o = opts || {};
    window._crossingLineOpts = {
        strip: (o.strip && String(o.strip).trim()) || "XT",
    };

    const container = document.getElementById("container");
    if (container) container.style.cursor = "crosshair";
    const selection = graph.getPlugin("selection");
    if (selection && selection.disableRubberband) selection.disableRubberband();

    if (typeof postToHost === "function") {
        postToHost({ type: "statusNotice", message: CROSSING_LINE_HELP[mode] });
    }
    return true;
};

window.startTerminalCrossingLine = function (stripName) {
    return window.startCrossingLine("terminal", { strip: stripName });
};

window.startCableDefinitionLine = function () {
    return window.startCrossingLine("cable", {});
};

window.cancelCrossingLine = function (notice) {
    window.CROSSING_LINE_MODE = null;
    window.CURRENT_TERMINAL_LINE_MODE = false;
    const sess = window._crossingLineSession;
    window._crossingLineSession = null;
    if (sess && sess.cell && graph.getCellById(sess.cell.id) === sess.cell) {
        graph.removeCell(sess.cell);
    }
    const container = document.getElementById("container");
    if (container) container.style.cursor = "default";
    const selection = graph.getPlugin("selection");
    if (selection && selection.enableRubberband) selection.enableRubberband();
    if (notice && typeof postToHost === "function") {
        postToHost({ type: "statusNotice", message: notice });
    }
};

// 兼容旧的"退出端子划线"
window.cancelTerminalCrossingLine = function () {
    window.cancelCrossingLine("已退出【端子排穿越线】模式");
};
window.cancelCableDefinitionLine = function () {
    window.cancelCrossingLine("已退出【电缆定义线】模式");
};

(function initCrossingLineDraw() {
    const container = document.getElementById("container");
    if (!container) return;

    // 捕获阶段接管 mousedown（与 initPrimitiveDrawing 同一策略）：
    // 否则第二笔起会被 X6 判成"点中导线/元件"，压根收不到 blank 事件。
    container.addEventListener("mousedown", function (e) {
        if (!window.CROSSING_LINE_MODE || e.button !== 0) return;
        e.stopPropagation();
        e.preventDefault();
        const p = graph.clientToLocal(e.clientX, e.clientY);
        const sx = window.snapToGridStep(p.x);
        const sy = window.snapToGridStep(p.y);
        window._crossingLineSession = { x1: sx, y1: sy, x2: sx, y2: sy, cell: null };
    }, true);

    window.addEventListener("mousemove", function (e) {
        const sess = window._crossingLineSession;
        if (!sess) return;
        const isCable = window.CROSSING_LINE_MODE === "cable";
        const p = graph.clientToLocal(e.clientX, e.clientY);
        sess.x2 = window.snapToGridStep(p.x);
        // ★ 电缆定义线恒为水平线 → 预览也锁 Y（所见即所得，免得斜着拖出一条水平线）
        sess.y2 = isCable ? sess.y1 : window.snapToGridStep(p.y);

        if (!sess.cell || graph.getCellById(sess.cell.id) !== sess.cell) {
            sess.cell = graph.addEdge({
                source: { x: sess.x1, y: sess.y1 },
                target: { x: sess.x2, y: sess.y2 },
                router: { name: "normal" },
                connector: { name: "normal" },
                attrs: { line: {
                    stroke: isCable ? "#2563EB" : "#FACC15",
                    strokeWidth: 0.5,
                    strokeDasharray: isCable ? null : "6,4",
                    targetMarker: null,
                } },
                data: { isGeometricPrimitive: true, isTerminalCrossingPreview: true },
            });
        } else {
            sess.cell.setTarget({ x: sess.x2, y: sess.y2 });
        }
    });

    window.addEventListener("mouseup", function () {
        const sess = window._crossingLineSession;
        if (!sess) return;
        window._crossingLineSession = null;
        const mode = window.CROSSING_LINE_MODE;
        if (sess.cell && graph.getCellById(sess.cell.id) === sess.cell) graph.removeCell(sess.cell);

        const dx = Math.abs(sess.x2 - sess.x1);
        const dy = Math.abs(sess.y2 - sess.y1);
        // 长度不足一个网格步长 → 当误点处理，什么都不做
        if (dx < window.getGridStep() && dy < window.getGridStep()) return;

        if (mode === "cable") {
            // ★ 画出来的那条线**不消失**：它直接被换成真正的电缆定义线图元
            window.createCableDefinitionByLine(sess.x1, sess.y1, sess.x2, sess.y2);
            window.cancelCrossingLine("电缆定义线已生成；要继续画请再次点击「电缆定义线」");
            return;
        }
        window.createTerminalsByCrossingLine(
            sess.x1, sess.y1, sess.x2, sess.y2, window._crossingLineOpts.strip);
    });

    window.addEventListener("keydown", function (e) {
        if (e.key !== "Escape" || !window.CROSSING_LINE_MODE) return;
        window.cancelCrossingLine(window.CROSSING_LINE_MODE === "cable"
            ? "已退出【电缆定义线】模式" : "已退出【端子排穿越线】模式");
    });

    window.addEventListener("contextmenu", function (e) {
        if (!window.CROSSING_LINE_MODE) return;
        e.preventDefault();
        e.stopPropagation();
        window.cancelCrossingLine(window.CROSSING_LINE_MODE === "cable"
            ? "已退出【电缆定义线】模式" : "已退出【端子排穿越线】模式");
    }, true);
})();

// -------------------------------------------------------------------------
// 7. 双击就地编辑（由 5.interactions.js 的 node:dblclick 转发进来）
//    返回 true 表示"这个双击我处理了"，宿主必须直接 return。
// -------------------------------------------------------------------------
const CABLE_TAG_FIELDS = {
    tagBmk: "显示设备标识符",
    tagSpec: "规格型号",
    tagVoltage: "额定电压",
    tagDesc: "功能文本",
};

// 双击落在哪个文字槽位上：按 markup 文案反查 selector（限定白名单，避免误命中线色标）
function matchEplanTextSelector(node, target, allow) {
    if (!target || (target.tagName !== "text" && target.tagName !== "tspan")) return null;
    const el = target.tagName === "tspan" ? target.parentElement : target;
    if (!el) return null;
    const txt = el.textContent;
    const attrs = (node.getAttrs && node.getAttrs()) || {};
    for (let i = 0; i < allow.length; i += 1) {
        const a = attrs[allow[i]];
        if (a && typeof a === "object" && a.text === txt) return allow[i];
    }
    return null;
}

function eplanPrompt(label, initial) {
    try {
        const v = window.prompt(label, String(initial === undefined || initial === null ? "" : initial));
        return v === null ? null : String(v).trim();
    } catch (err) {
        // 探针 / 无头环境下 prompt 可能被禁用 → 不要因此炸掉双击链路
        return null;
    }
}

window.handleEplanSymbolDblClick = function (node, e) {
    if (!node) return false;
    const data = (node.getData && node.getData()) || node.data || {};
    const type = data.symbolType;

    // —— 电缆定义线：双击 → 弹出「属性(元件): 电缆」对话框（与 EPLAN 一致）——
    //    由 WPF 侧打开 ComponentPropertiesDialog，改完经 updateCellAttributes 回写到这里同步铭牌。
    if (type === "Cable_Definition_Line") {
        const d = node.getData() || {};
        if (typeof postToHost === "function") {
            postToHost({
                type: "openCableDefProperties",
                id: node.id,
                symbolType: type,
                label: d.label || "",
                width: node.getSize().width,
                height: node.getSize().height,
                attributes: d.attributes || {},
            });
        }
        return true;
    }

    // —— 电位定义点：双击改电位名（图面颜色随电位自动切换） ——
    if (/^Potential_(Definition|Connection)_Point$/.test(type)) {
        const d0 = node.getData() || {};
        const cur = d0.potentialName || node.getAttrByPath("potName/text") || "+24V";
        const val = eplanPrompt("修改电位名称（如 +24V / 0V / PE / L1）：", cur);
        if (val) {
            const res = window.updatePotentialPoint(node.id, val, d0.voltage, d0.crossSection, d0.wireColor);
            if (res && typeof postToHost === "function") {
                postToHost({ type: "statusNotice", message: "电位已更新为：" + res.name + "（" + res.spec + "）" });
            }
        }
        return true;
    }

    // —— 设备连接点：双击改 "-U1:1"（自动拆成设备标识符 + 连接点代号） ——
    if (type === "Device_Connection_Point") {
        const cur = node.getAttrByPath("connTag/text") || "-U1:1";
        const val = eplanPrompt("修改设备连接点代号（格式如 -U1:1 或 -A2:X1）：", cur);
        if (val) {
            try { node.setAttrByPath("connTag/text", val); } catch (err) { }
            const parts = val.split(":");
            const bmk = parts[0] || "-U1";
            const pin = parts[1] || "1";
            const d = node.getData() || {};
            d.label = val;
            d.bmk = bmk;
            d.pin = pin;
            d.attributes = Object.assign({}, d.attributes || {}, {
                "设备标识符": bmk,
                "连接点代号": pin,
            });
            node.setData(d);
            if (typeof postToHost === "function") {
                postToHost({ type: "statusNotice", message: "设备连接点已更新为：" + val });
            }
        }
        return true;
    }

    return false;
};

// -------------------------------------------------------------------------
// 8. 事件钩子：导线网络一变就重算电缆定义线
// -------------------------------------------------------------------------

// -------------------------------------------------------------------------
// 8.0 注释图元（电缆定义线 / 电位定义点 / 设备连接点）不参与导线 manhattan 避障
//
//   这三类图元的意义就是"压住导线找交点"；一旦被 x6.min.js 的障碍图
//   （Ig.build → t.getNodes()）收进去，它盖住的每根导线都会被整条推开绕行
//   （实测绕行 220px），交点凭空消失、打标全空。
//   注入方式与原理见 1.graph.js 顶部注释（所有导线共享同一个 excludeNodes 数组）。
//   ★ 只能原地重建数组，`arr = [...]` 会把共享引用断掉。
// -------------------------------------------------------------------------
if (typeof window.refreshEplanObstacleExclusions === "function") {
    window.refreshEplanObstacleExclusions();
}
["node:added", "node:removed"].forEach(function (evt) {
    graph.on(evt, function () {
        if (typeof window.refreshEplanObstacleExclusions === "function") {
            window.refreshEplanObstacleExclusions();
        }
    });
});

graph.on("node:added", (args) => {
    const node = args && (args.node || args.cell);
    if (!window.isCableDefinitionLine(node)) {
        window.scheduleCableDefinitionRefresh();
        return;
    }
    // ★ node:added 早于 metadata / 视图落定 → 必须延后一帧再求交，
    //   否则 graph.getEdges() 拿到的还是旧图（同 edge:added 的处理）。
    setTimeout(() => {
        if (graph.getCellById(node.id) === node) window.updateCableIntersections(node);
    }, 0);
});

graph.on("node:moved", (args) => {
    const node = args && (args.node || args.cell);
    if (window.isCableDefinitionLine(node)) {
        window.updateCableIntersections(node);
        return;
    }
    window.scheduleCableDefinitionRefresh();
});

// ★ 拖动电缆定义线要"实时重算打标"：node:moved 只在鼠标拖拽结束时发，
//   拖拽过程中的每一帧发的是 node:change:position。少了这条就只有松手才更新
//   （而且 SetPosition / 对齐命令 / 撤销重做这些**程序化**改坐标的路径根本收不到
//   node:moved，会留下过期的线色标）。
graph.on("node:change:position", (args) => {
    const node = args && (args.node || args.cell);
    if (window.isCableDefinitionLine(node)) {
        window.updateCableIntersections(node);
        return;
    }
    window.scheduleCableDefinitionRefresh();
});

graph.on("node:change:size", (args) => {
    const node = args && (args.node || args.cell);
    if (window.isCableDefinitionLine(node)) window.updateCableIntersections(node);
});

["edge:added", "edge:removed", "edge:connected", "edge:change:vertices", "edge:change:source", "edge:change:target"]
    .forEach((evt) => graph.on(evt, () => window.scheduleCableDefinitionRefresh()));