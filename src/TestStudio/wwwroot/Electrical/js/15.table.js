// Electrical Definitions & Symbol Library
// 1. 图框、表格、封面

// A3 标准横版工程图框 尺寸：1050 × 740 px 
SYMBOL_DEFS.A3_Landscape = {
    width: 1050,
    height: 740,
    color: "#475569",
    markup: [
        // 1. 外图框：4 条纯细线 (上、下、左、右)
        { tagName: "line", selector: "outTop" },
        { tagName: "line", selector: "outBottom" },
        { tagName: "line", selector: "outLeft" },
        { tagName: "line", selector: "outRight" },

        // 2. 内图框：4 条加粗绘图安全线 (装订边留宽，上、下、左、右)
        { tagName: "line", selector: "inTop" },
        { tagName: "line", selector: "inBottom" },
        { tagName: "line", selector: "inLeft" },
        { tagName: "line", selector: "inRight" },

        // 标题栏专用感应底板 (仅宽995, 高60，只铺在底部！)
        { tagName: "rect", selector: "tbHitBox" },

        // 3. 通栏底部标题栏：水平分割线 (共 3 根横线封闭成 2 层 + 顶边)
        { tagName: "line", selector: "tbH_Top" }, // 标题栏顶横线 (y=660)
        { tagName: "line", selector: "tbH_Mid1" },// 标题栏中横线 1 (y=680)
        { tagName: "line", selector: "tbH_Mid2" },// 标题栏中横线 2 (y=700)
        { tagName: "line", selector: "tbH_Mid3" },// 标题栏中横线 2 (y=700)

        // 4. 标题栏垂直分割线 (纯竖线)
        { tagName: "line", selector: "tbV_Logo" },
        { tagName: "line", selector: "tbV_SignTag" },
        { tagName: "line", selector: "tbV_SignVal" },
        { tagName: "line", selector: "tbV_Title" },
        { tagName: "line", selector: "tbV_DocTag" },
        { tagName: "line", selector: "tbV_DocVal" },


        //  EPLAN 顶部列路径标尺系统 (Path 0 ~ 9) 
        { tagName: "rect", selector: "pathHeaderBox" }, // 顶部路径标尺栏外框 (高 16px)
        // 9 根竖向列分割线
        { tagName: "line", selector: "pathDiv0" }, { tagName: "line", selector: "pathDiv1" },
        { tagName: "line", selector: "pathDiv2" }, { tagName: "line", selector: "pathDiv3" },
        { tagName: "line", selector: "pathDiv4" }, { tagName: "line", selector: "pathDiv5" },
        { tagName: "line", selector: "pathDiv6" }, { tagName: "line", selector: "pathDiv7" },
        { tagName: "line", selector: "pathDiv8" },
        // 0 到 9 共 10 个路径列号文字
        { tagName: "text", selector: "pathTxt0" }, { tagName: "text", selector: "pathTxt1" },
        { tagName: "text", selector: "pathTxt2" }, { tagName: "text", selector: "pathTxt3" },
        { tagName: "text", selector: "pathTxt4" }, { tagName: "text", selector: "pathTxt5" },
        { tagName: "text", selector: "pathTxt6" }, { tagName: "text", selector: "pathTxt7" },
        { tagName: "text", selector: "pathTxt8" }, { tagName: "text", selector: "pathTxt9" },

        // 5. 标题栏所有文字 (保持原样)
        { tagName: "text", selector: "tCompany" },
        { tagName: "text", selector: "tCompanySub" },
        { tagName: "text", selector: "tDesign" },
        { tagName: "text", selector: "tCheck" },
        { tagName: "text", selector: "tAudit" },
        { tagName: "text", selector: "valDesign" },
        { tagName: "text", selector: "valCheck" },
        { tagName: "text", selector: "valAudit" },
        { tagName: "text", selector: "valMainTitle" },
        { tagName: "text", selector: "valSubTitle" },
        { tagName: "text", selector: "tDocNo" },
        { tagName: "text", selector: "tProjNo" },
        { tagName: "text", selector: "tDate" },
        { tagName: "text", selector: "valDocNo" },
        { tagName: "text", selector: "valProjNo" },
        { tagName: "text", selector: "valDate" },
        { tagName: "text", selector: "valPageCur" },
        { tagName: "text", selector: "valPageTotal" }
    ],

    attrs: c => {
        // ★ absTxt 在本函数内局部定义 —— 3905 行的同名函数是 Directory_Page
        //   attrs 的【函数内】局部常量，这里不可见（此前引用它导致 ReferenceError，
        //   insertStandardA3Border 调用 def.attrs() 直接抛异常，图框无法放置）。
        const absTxt = (t, x, y, sz = 10, fill = "#E2E8F0", anchor = "middle") => ({
            refX: 0, refY: 0, x, y, text: t, fill, fontSize: sz, textAnchor: anchor, fontFamily: "Arial, sans-serif"
        });

        // 路径几何计算：
        // 起点 X=35, 终点 X=1030, 宽 995px
        // 10 等分，每列宽度 colW = 99.5px
        const startX = 35;
        const colW = 99.5;
        const pathY = 20;   // 标尺顶
        const pathH = 16;   // 标尺高 16px
        const textY = 25;   // 文字高度

        const pathAttrs = {
            // 顶部标尺长条外框
            // ★ 2026-11-14：原来是 rgba(30,41,59,0.4) 的"浅色底衬"——
            //   那层 40% 深色在暗底上是深带、在白底上是灰蓝带，与"图框应当透明"冲突
            //   （用户报障：元件/图框背景必须透明）。标尺只需要边框与刻线，不要底色。
            pathHeaderBox: {
                x: startX, y: pathY, width: 995, height: pathH,
                fill: "none", stroke: "#64748B", strokeWidth: 0.5
            }
        };

        // 动态生成 9 根分割线与 10 个数字属性
        for (let i = 0; i < 9; i++) {
            const lineX = Math.round(startX + (i + 1) * colW);
            pathAttrs[`pathDiv${i}`] = {
                x1: lineX, y1: pathY, x2: lineX, y2: pathY + pathH,
                stroke: "#64748B", strokeWidth: 0.5
            };
        }

        for (let i = 0; i < 10; i++) {
            const centerX = Math.round(startX + (i + 0.5) * colW);
            pathAttrs[`pathTxt${i}`] = absTxt(String(i), centerX, textY, 8.5, "#94A3B8");
        }
        return {

            //  1. 外边框 (细线 1px, 铺满 1050×740) 
            outTop: { x1: 0, y1: 0, x2: 1050, y2: 0, stroke: "#334155", strokeWidth: 0.5 },
            outBottom: { x1: 0, y1: 740, x2: 1050, y2: 740, stroke: "#334155", strokeWidth: 0.5 },
            outLeft: { x1: 0, y1: 0, x2: 0, y2: 740, stroke: "#334155", strokeWidth: 0.5 },
            outRight: { x1: 1050, y1: 0, x2: 1050, y2: 740, stroke: "#334155", strokeWidth: 0.5 },

            //  2. 内工作图框 (加粗 2px, 左装订边留 35px, 上下留 20px) 
            inTop: { x1: 35, y1: 20, x2: 1030, y2: 20, stroke: "#94A3B8", strokeWidth: 0.5 },
            inBottom: { x1: 35, y1: 720, x2: 1030, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },
            inLeft: { x1: 35, y1: 20, x2: 35, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },
            inRight: { x1: 1030, y1: 20, x2: 1030, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },

            // 仅在标题栏位置垫上底板，填充工程暗色，专门响应点击
            tbHitBox: {
                x: 35, y: 660, width: 995, height: 60,
                fill: "#0A0E1A",
                stroke: "none",
                cursor: "pointer"
            },

            //  3. 通栏标题栏水平横线 (y: 660, 680, 700) 
            tbH_Top: { x1: 35, y1: 660, x2: 1030, y2: 660, stroke: "#94A3B8", strokeWidth: 0.5 },
            tbH_Mid1: { x1: 175, y1: 680, x2: 355, y2: 680, stroke: "#64748B", strokeWidth: 0.5 },
            tbH_Mid2: { x1: 755, y1: 680, x2: 1030, y2: 680, stroke: "#64748B", strokeWidth: 0.5 },
            tbH_Mid3: { x1: 175, y1: 700, x2: 1030, y2: 700, stroke: "#64748B", strokeWidth: 0.5 },

            //  4. 标题栏垂直竖线 (从 y=660 到 y=720) 
            tbV_Logo: { x1: 175, y1: 660, x2: 175, y2: 720, stroke: "#64748B", strokeWidth: 0.5 },
            tbV_SignTag: { x1: 235, y1: 660, x2: 235, y2: 720, stroke: "#64748B", strokeWidth: 0.5 },
            tbV_SignVal: { x1: 355, y1: 660, x2: 355, y2: 720, stroke: "#64748B", strokeWidth: 0.5 },
            tbV_Title: { x1: 755, y1: 660, x2: 755, y2: 720, stroke: "#64748B", strokeWidth: 0.5 },
            tbV_DocTag: { x1: 815, y1: 660, x2: 815, y2: 720, stroke: "#64748B", strokeWidth: 0.5 },
            tbV_DocVal: { x1: 955, y1: 660, x2: 955, y2: 720, stroke: "#64748B", strokeWidth: 0.5 },

            //  5. 企业与标题栏文字 (文字坐标保持绝对定位) 
            tCompany: { text: "自动化工程设计", x: 65, y: 685, fill: "#E2E8F0", fontSize: 13, fontWeight: "bold" },
            tCompanySub: { text: "Studio Design", x: 85, y: 705, fill: "#64748B", fontSize: 8 },

            tDesign: { text: "设  计", x: 195, y: 666, fill: "#64748B", fontSize: 10 },
            tCheck: { text: "校  对", x: 195, y: 686, fill: "#64748B", fontSize: 10 },
            tAudit: { text: "审  核", x: 195, y: 706, fill: "#64748B", fontSize: 10 },

            valDesign: { text: "工程师", x: 270, y: 666, fill: "#E2E8F0", fontSize: 10 },
            valCheck: { text: "技术员", x: 270, y: 686, fill: "#E2E8F0", fontSize: 10 },
            valAudit: { text: "主管", x: 270, y: 706, fill: "#E2E8F0", fontSize: 10 },

            valMainTitle: { text: "三相异步电动机控制原理图", x: 540, y: 675, fill: "#38BDF8", fontSize: 15, fontWeight: "bold" },
            valSubTitle: { text: "动力回路与电气接线图", x: 460, y: 705, fill: "#94A3B8", fontSize: 11 },

            tDocNo: { text: "图  号", x: 775, y: 666, fill: "#64748B", fontSize: 10 },
            tProjNo: { text: "项目号", x: 775, y: 686, fill: "#64748B", fontSize: 10 },
            tDate: { text: "日  期", x: 775, y: 706, fill: "#64748B", fontSize: 10 },

            valDocNo: { text: "FD-YQXT-08", x: 860, y: 666, fill: "#E2E8F0", fontSize: 10 },
            valProjNo: { text: "PRJ-2026", x: 860, y: 686, fill: "#E2E8F0", fontSize: 10 },
            valDate: { text: "2026-09-29", x: 860, y: 706, fill: "#E2E8F0", fontSize: 9 },

            valPageCur: { text: "第  1  页", x: 980, y: 666, fill: "#E2E8F0", fontSize: 10 },
            valPageTotal: { text: "共  1  页", x: 980, y: 686, fill: "#64748B", fontSize: 10 },

            ...pathAttrs, // 注入路径标尺属性
        };
    },

    // ★ defaultAttributes / ports 是符号定义的顶层字段，不能塞进 attrs 返回对象里
    defaultAttributes: { "图框标准": "GB/T 14689-A3纯线通栏", "幅面": "A3横向" },
    ports: [],
};

// 1. 项目封面页 (Project Cover Sheet: A3 横版 1050 × 740)
SYMBOL_DEFS.Project_Cover = {
    width: 1050,
    height: 740,
    color: "#38BDF8",
    markup: [
        // 1. 外图框与内加粗边框
        { tagName: "line", selector: "outTop" }, { tagName: "line", selector: "outBottom" },
        { tagName: "line", selector: "outLeft" }, { tagName: "line", selector: "outRight" },
        { tagName: "line", selector: "inTop" }, { tagName: "line", selector: "inBottom" },
        { tagName: "line", selector: "inLeft" }, { tagName: "line", selector: "inRight" },

        // 2. 封面核心视觉大标题区
        { tagName: "text", selector: "mainCompany" }, // 设计单位
        { tagName: "text", selector: "projectTitle" },// 项目名称 (大字 24px)
        { tagName: "text", selector: "docTitle" },    // 图样名称 (大字 18px)
        { tagName: "line", selector: "titleDecoLine" },// 标题下装饰横线

        // 3. 封面工程信息卡片边框与表头
        { tagName: "rect", selector: "metaBox" },
        { tagName: "text", selector: "lblProjNo" }, { tagName: "text", selector: "valProjNo" },
        { tagName: "text", selector: "lblDocNo" }, { tagName: "text", selector: "valDocNo" },
        { tagName: "text", selector: "lblDesigner" }, { tagName: "text", selector: "valDesigner" },
        { tagName: "text", selector: "lblAuditor" }, { tagName: "text", selector: "valAuditor" },
        { tagName: "text", selector: "lblDate" }, { tagName: "text", selector: "valDate" }
    ],
    attrs: c => ({
        // 外边框 (1050 × 740)
        outTop: { x1: 0, y1: 0, x2: 1050, y2: 0, stroke: "#334155", strokeWidth: 0.5 },
        outBottom: { x1: 0, y1: 740, x2: 1050, y2: 740, stroke: "#334155", strokeWidth: 0.5 },
        outLeft: { x1: 0, y1: 0, x2: 0, y2: 740, stroke: "#334155", strokeWidth: 0.5 },
        outRight: { x1: 1050, y1: 0, x2: 1050, y2: 740, stroke: "#334155", strokeWidth: 0.5 },

        // 内图框 (左装订边 35, 上下 20)
        inTop: { x1: 35, y1: 20, x2: 1030, y2: 20, stroke: "#94A3B8", strokeWidth: 0.5 },
        inBottom: { x1: 35, y1: 720, x2: 1030, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },
        inLeft: { x1: 35, y1: 20, x2: 35, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },
        inRight: { x1: 1030, y1: 20, x2: 1030, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },

        // 设计单位
        mainCompany: { text: "自动化工程技术有限公司", x: 532, y: 140, fill: "#94A3B8", fontSize: 16, textAnchor: "middle", fontWeight: "bold" },

        // 核心大标题
        projectTitle: { text: "智能制造生产线控制系统", x: 532, y: 230, fill: "#38BDF8", fontSize: 26, textAnchor: "middle", fontWeight: "bold" },
        docTitle: { text: "电 气 原 理 图 集", x: 532, y: 280, fill: "#FFFFFF", fontSize: 20, textAnchor: "middle", fontWeight: "bold", letterSpacing: "4px" },
        titleDecoLine: { x1: 280, y1: 310, x2: 785, y2: 310, stroke: "#38BDF8", strokeWidth: 0.5 },

        // 下部项目元数据卡片 (居中宽 460px, 高 220px)
        metaBox: { x: 302, y: 400, width: 460, height: 220, fill: "#0A0E1A", stroke: "#334155", strokeWidth: 0.5, rx: 4 },

        lblProjNo: { text: "项目编号：", x: 340, y: 440, fill: "#64748B", fontSize: 13, textAnchor: "start" },
        valProjNo: { text: "PRJ-2026-AUT01", x: 440, y: 440, fill: "#E2E8F0", fontSize: 13, textAnchor: "start", fontWeight: "bold" },

        lblDocNo: { text: "图纸编号：", x: 340, y: 480, fill: "#64748B", fontSize: 13, textAnchor: "start" },
        valDocNo: { text: "DWG-ELEC-001", x: 440, y: 480, fill: "#E2E8F0", fontSize: 13, textAnchor: "start", fontWeight: "bold" },

        lblDesigner: { text: "设 计 人：", x: 340, y: 520, fill: "#64748B", fontSize: 13, textAnchor: "start" },
        valDesigner: { text: "工程师", x: 440, y: 520, fill: "#E2E8F0", fontSize: 13, textAnchor: "start", fontWeight: "bold" },

        lblAuditor: { text: "审 核 人：", x: 340, y: 560, fill: "#64748B", fontSize: 13, textAnchor: "start" },
        valAuditor: { text: "总工", x: 440, y: 560, fill: "#E2E8F0", fontSize: 13, textAnchor: "start", fontWeight: "bold" },

        lblDate: { text: "出图日期：", x: 340, y: 600, fill: "#64748B", fontSize: 13, textAnchor: "start" },
        valDate: { text: "2026 年 09 月", x: 440, y: 600, fill: "#E2E8F0", fontSize: 13, textAnchor: "start", fontWeight: "bold" }
    }),
    ports: []
};

// 2. 图纸目录详细页 (Drawing Directory / Table of Contents: 1050 × 740)
SYMBOL_DEFS.Directory_Page = {
    width: 1050,
    height: 740,
    color: "#94A3B8",
    markup: [
        // 1. 图框双边框
        { tagName: "line", selector: "outTop" }, { tagName: "line", selector: "outBottom" },
        { tagName: "line", selector: "outLeft" }, { tagName: "line", selector: "outRight" },
        { tagName: "line", selector: "inTop" }, { tagName: "line", selector: "inBottom" },
        { tagName: "line", selector: "inLeft" }, { tagName: "line", selector: "inRight" },

        // 2. 目录大标题
        { tagName: "text", selector: "tocHeader" },

        // 3. 目录表格外边框 (宽 950px, 高 520px, 从 y: 80 到 y: 600)
        { tagName: "rect", selector: "gridOuter" },

        // 表头深色背景与表头横线
        { tagName: "rect", selector: "thBg" },
        { tagName: "line", selector: "thLine" },

        // 目录列竖线 (列宽: 序号50, 图纸名称340, 图样代号200, 版次60, 页数60, 变更说明240)
        { tagName: "line", selector: "col1" }, // x = 110
        { tagName: "line", selector: "col2" }, // x = 450
        { tagName: "line", selector: "col3" }, // x = 650
        { tagName: "line", selector: "col4" }, // x = 710
        { tagName: "line", selector: "col5" }, // x = 770

        // 目录表头文字
        { tagName: "text", selector: "thNo" },
        { tagName: "text", selector: "thName" },
        { tagName: "text", selector: "thCode" },
        { tagName: "text", selector: "thVer" },
        { tagName: "text", selector: "thPage" },
        { tagName: "text", selector: "thRemark" },

        // 目录行数据 (预留 6 行示例数据，支持双击就地修改)
        // 行 1
        { tagName: "line", selector: "rowL1" },
        { tagName: "text", selector: "r1_No" }, { tagName: "text", selector: "r1_Name" }, { tagName: "text", selector: "r1_Code" }, { tagName: "text", selector: "r1_Ver" }, { tagName: "text", selector: "r1_Page" }, { tagName: "text", selector: "r1_Remark" },
        // 行 2
        { tagName: "line", selector: "rowL2" },
        { tagName: "text", selector: "r2_No" }, { tagName: "text", selector: "r2_Name" }, { tagName: "text", selector: "r2_Code" }, { tagName: "text", selector: "r2_Ver" }, { tagName: "text", selector: "r2_Page" }, { tagName: "text", selector: "r2_Remark" },
        // 行 3
        { tagName: "line", selector: "rowL3" },
        { tagName: "text", selector: "r3_No" }, { tagName: "text", selector: "r3_Name" }, { tagName: "text", selector: "r3_Code" }, { tagName: "text", selector: "r3_Ver" }, { tagName: "text", selector: "r3_Page" }, { tagName: "text", selector: "r3_Remark" },
        // 行 4
        { tagName: "line", selector: "rowL4" },
        { tagName: "text", selector: "r4_No" }, { tagName: "text", selector: "r4_Name" }, { tagName: "text", selector: "r4_Code" }, { tagName: "text", selector: "r4_Ver" }, { tagName: "text", selector: "r4_Page" }, { tagName: "text", selector: "r4_Remark" },
        // 行 5
        { tagName: "line", selector: "rowL5" },
        { tagName: "text", selector: "r5_No" }, { tagName: "text", selector: "r5_Name" }, { tagName: "text", selector: "r5_Code" }, { tagName: "text", selector: "r5_Ver" }, { tagName: "text", selector: "r5_Page" }, { tagName: "text", selector: "r5_Remark" }
    ],
    attrs: c => {
        const absTxt = (t, x, y, sz = 10, fill = "#E2E8F0", anchor = "middle") => ({
            refX: 0, refY: 0, x, y, text: t, fill, fontSize: sz, textAnchor: anchor, fontFamily: "Arial, sans-serif"
        });

        return {
            outTop: { x1: 0, y1: 0, x2: 1050, y2: 0, stroke: "#334155", strokeWidth: 0.5 },
            outBottom: { x1: 0, y1: 740, x2: 1050, y2: 740, stroke: "#334155", strokeWidth: 0.5 },
            outLeft: { x1: 0, y1: 0, x2: 0, y2: 740, stroke: "#334155", strokeWidth: 0.5 },
            outRight: { x1: 1050, y1: 0, x2: 1050, y2: 740, stroke: "#334155", strokeWidth: 0.5 },

            inTop: { x1: 35, y1: 20, x2: 1030, y2: 20, stroke: "#94A3B8", strokeWidth: 0.5 },
            inBottom: { x1: 35, y1: 720, x2: 1030, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },
            inLeft: { x1: 35, y1: 20, x2: 35, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },
            inRight: { x1: 1030, y1: 20, x2: 1030, y2: 720, stroke: "#94A3B8", strokeWidth: 0.5 },

            // 目录顶部大标题 (居中)
            tocHeader: absTxt("图  纸  目  录  (TABLE OF CONTENTS)", 532, 50, 16, "#38BDF8"),

            // 目录大表格 (x: 60~1010, y: 80~650)
            gridOuter: { x: 60, y: 80, width: 950, height: 570, fill: "#0A0E1A", stroke: "#475569", strokeWidth: 0.5 },
            thBg: { x: 60, y: 80, width: 950, height: 35, fill: "#1E293B", stroke: "none" },
            thLine: { x1: 60, y1: 115, x2: 1010, y2: 115, stroke: "#64748B", strokeWidth: 0.5 },

            // 竖向分割列 (x=120, 480, 680, 750, 820)
            col1: { x1: 120, y1: 80, x2: 120, y2: 650, stroke: "#334155", strokeWidth: 0.5 },
            col2: { x1: 480, y1: 80, x2: 480, y2: 650, stroke: "#334155", strokeWidth: 0.5 },
            col3: { x1: 680, y1: 80, x2: 680, y2: 650, stroke: "#334155", strokeWidth: 0.5 },
            col4: { x1: 750, y1: 80, x2: 750, y2: 650, stroke: "#334155", strokeWidth: 0.5 },
            col5: { x1: 820, y1: 80, x2: 820, y2: 650, stroke: "#334155", strokeWidth: 0.5 },

            // 表头文字 (y=102)
            thNo: absTxt("序号", 90, 102, 11, "#94A3B8"),
            thName: absTxt("图 纸 名 称", 300, 102, 11, "#94A3B8"),
            thCode: absTxt("图 纸 图 号", 580, 102, 11, "#94A3B8"),
            thVer: absTxt("版 次", 715, 102, 11, "#94A3B8"),
            thPage: absTxt("页 码", 785, 102, 11, "#94A3B8"),
            thRemark: absTxt("修 改 / 备 注", 915, 102, 11, "#94A3B8"),

            // -------------------------------------------------------------
            // 行 1 (y: 115~150, 中心 y=136)
            rowL1: { x1: 60, y1: 150, x2: 1010, y2: 150, stroke: "#1E293B", strokeWidth: 0.5 },
            r1_No: absTxt("01", 90, 136),
            r1_Name: absTxt("项目封面与工程扉页", 300, 136, 11, "#38BDF8"),
            r1_Code: absTxt("DWG-ELEC-000", 580, 136),
            r1_Ver: absTxt("A.0", 715, 136),
            r1_Page: absTxt("第 1 页", 785, 136),
            r1_Remark: absTxt("初版发行", 915, 136, 10, "#94A3B8"),

            // 行 2 (y: 150~185, 中心 y=171)
            rowL2: { x1: 60, y1: 185, x2: 1010, y2: 185, stroke: "#1E293B", strokeWidth: 0.5 },
            r2_No: absTxt("02", 90, 171),
            r2_Name: absTxt("图纸目录与图档清单", 300, 171, 11, "#38BDF8"),
            r2_Code: absTxt("DWG-ELEC-001", 580, 171),
            r2_Ver: absTxt("A.0", 715, 171),
            r2_Page: absTxt("第 2 页", 785, 171),
            r2_Remark: absTxt("首版建立", 915, 171, 10, "#94A3B8"),

            // 行 3 (y: 185~220, 中心 y=206)
            rowL3: { x1: 60, y1: 220, x2: 1010, y2: 220, stroke: "#1E293B", strokeWidth: 0.5 },
            r3_No: absTxt("03", 90, 206),
            r3_Name: absTxt("动力主回路原理图", 300, 206, 11, "#38BDF8"),
            r3_Code: absTxt("DWG-ELEC-002", 580, 206),
            r3_Ver: absTxt("A.0", 715, 171),
            r3_Page: absTxt("第 3 页", 785, 206),
            r3_Remark: absTxt("新增电机动力回路", 915, 206, 10, "#94A3B8"),

            // 行 4 (y: 220~255, 中心 y=241)
            rowL4: { x1: 60, y1: 255, x2: 1010, y2: 255, stroke: "#1E293B", strokeWidth: 0.5 },
            r4_No: absTxt("04", 90, 241),
            r4_Name: absTxt("PLC 控制系统原理图", 300, 241, 11, "#38BDF8"),
            r4_Code: absTxt("DWG-ELEC-003", 580, 241),
            r4_Ver: absTxt("A.0", 715, 171),
            r4_Page: absTxt("第 4 页", 785, 241),
            r4_Remark: absTxt("S7-200 SMART 接线", 915, 241, 10, "#94A3B8"),

            // 行 5 (y: 255~290, 中心 y=276)
            rowL5: { x1: 60, y1: 290, x2: 1010, y2: 290, stroke: "#1E293B", strokeWidth: 0.5 },
            r5_No: absTxt("05", 90, 276),
            r5_Name: absTxt("2D 机柜安装板布局图", 300, 276, 11, "#38BDF8"),
            r5_Code: absTxt("DWG-ELEC-004", 580, 276),
            r5_Ver: absTxt("A.0", 715, 171),
            r5_Page: absTxt("第 5 页", 785, 276),
            r5_Remark: absTxt("导轨与元件物理装配", 915, 276, 10, "#94A3B8")
        };
    },
    ports: []
};


// ============================================================================
//  工程项目「表格符号」/ EPLAN 表单 (*.f26) 
//
//   用途：左侧项目树右键 → 「📄 新建 (N)」→ 页属性对话框的「表格名称」下拉里
//   可以直接选用下列 9 张工程表单；选中后面板会自动把该表单落到新页画布上。
//
//   ★ 全局唯一真源（三处必须一一对应，静态契约 tools/verify-tableforms-contract.js 守着）：
//       · 前端注册表 : js/1.graph.js  的 window.ELECTRICAL_TABLE_FORMS
//       · 符号定义   : 本文件 SYMBOL_DEFS.Table_*        （SymbolType 必须同名）
//       · C# 目录表  : ElectricalModule/Services/ElectricalCatalog.TableForms
//
//   9 张表单一律 A3 横向 1050 × 740，统一"外框 + 内框 + 表单标题 + 表单编号 +
//   通栏标题分隔线"的版式；本体内所有尺寸都是绝对坐标，禁止缩放
//   （data.isFrame = true ⇒ isContentScalable() 恒 false，见 1.graph.js）。
// ============================================================================
(function () {
    if (typeof SYMBOL_DEFS === "undefined") return;

    // ---- 工程暗色板（与 A3_Landscape / Project_Cover / Directory_Page 同一套）----
    var CLR = {
        out: "#334155",     // 外图框
        inner: "#94A3B8",   // 内图框
        grid: "#475569",    // 表格外框线
        soft: "#334155",    // 表格内部分隔线
        headBg: "#1E293B",  // 表头底色
        headTx: "#94A3B8",  // 表头文字
        cellTx: "#E2E8F0",  // 单元格文字
        title: "#38BDF8",   // 表单标题
        dim: "#64748B",     // 弱化文字
        band: "#0F172A",    // 信息条底色
        bg: "#0A0E1A"       // 纸面
    };

    var W = 1050, H = 740;              // A3 横向纸面
    var L = 35, R = 1030;               // 内图框左右
    var T = 20, B = 720;                // 内图框上下
    var RULE_Y = 62;                    // 标题下的通栏分隔线
    var TOP = 68, BOT = 716;            // 内容可用区

    // ========================================================================
    //  占位符宏（参考 EPLAN 表单占位符）
    //
    //    · 模板里直接写 $(NAME) —— 表单落图后这些格子显示的就是占位符本身；
    //    · 宿主通过 window.setTableMacroContext({ NAME: "值" }) 注入上下文，
    //      再由 window.updateTableForms()（Ribbon「更新报表」按钮）一次性替换；
    //    · 用户双击手工改过的格子登记为 __macroOverride，更新时**不再**被宏覆盖；
    //    · 未提供值的宏原样保留（$(NAME)），一眼就能看出漏配，不会被悄悄清空。
    //
    //   与 EPLAN 的对应关系：$(PROJECT_NAME) ≈ 项目属性「项目名称」，
    //   $(HIGH_LEVEL)/$(LOCATION)/$(DOC_TYPE) ≈ 结构标识符 =/+&，
    //   $(PAGE_INDEX)/$(PAGE_COUNT) ≈ 「页号 / 页数」。
    // ========================================================================
    var MACRO_SRC = "\\$\\(([A-Za-z_][A-Za-z0-9_]*)\\)";
    var MACRO_RE = new RegExp(MACRO_SRC, "g");
    var MACRO_RE_TEST = new RegExp(MACRO_SRC);

    window.TABLE_MACRO_LABEL = {
        PROJECT_NAME: "项目名称", PROJECT_NO: "项目编号", PROJECT_DESC: "项目描述",
        PROJECT_TYPE: "项目类型", COMPANY: "公司 / 客户", MANUFACTURER: "制造商",
        AUTHOR: "制作 / 设计者", PROJECT_MANAGER: "项目负责人", INSTALL_SITE: "安装地点",
        SOURCE_ABBR: "源自（缩写）", DATE_CREATE: "创建日期", DATE_EDIT: "编辑日期",
        DATE_TODAY: "当前日期", PAGE_COUNT: "页数", PAGE_INDEX: "页号",
        PAGE_NAME: "页名", PAGE_TYPE: "页类型", FORM_NAME: "表单名称", FORM_CODE: "表单编号",
        HIGH_LEVEL: "高层代号 =", LOCATION: "位置代号 +", DOC_TYPE: "文档类型 &",
        // ★ R1：电缆图表页的信息条 —— 由报表引擎按该页电缆逐页注入
        CABLE_NAME: "电缆名称", CABLE_SPEC: "电缆型号", CABLE_FUNC: "功能文本",
        CABLE_CORES: "导线芯数", CABLE_SECTION: "截面积", CABLE_LENGTH: "电缆长度",
        CABLE_VOLTAGE: "额定电压"
    };

    var macroCtx = {};

    // 宿主注入宏上下文（可多次调用，增量合并）
    window.setTableMacroContext = function (ctx) {
        if (ctx && typeof ctx === "object") {
            Object.keys(ctx).forEach(function (k) {
                var v = ctx[k];
                if (v === undefined || v === null) return;
                macroCtx[String(k).toUpperCase()] = String(v);
            });
        }
        return macroCtx;
    };
    window.getTableMacroContext = function () { return macroCtx; };
    window.clearTableMacroContext = function () { macroCtx = {}; return macroCtx; };

    window.hasTableMacro = function (text) {
        if (text === undefined || text === null) return false;
        return MACRO_RE_TEST.test(String(text));
    };

    // 把 text 里的 $(NAME) 替换成上下文值；未提供的宏原样保留
    window.resolveTableMacros = function (text, ctx) {
        if (text === undefined || text === null) return text;
        var c = ctx || macroCtx;
        return String(text).replace(MACRO_RE, function (whole, name) {
            var v = c[String(name).toUpperCase()];
            return (v === undefined || v === null || v === "") ? whole : String(v);
        });
    };

    // ---- 表单几何登记（供「双击空白单元格 → 定位到具体格子」使用）------------
    var TABLE_GEOM = {};        // formName -> [ {pfx,x,y,colW,headH,rowH,headRows,rowCount,align,size} ]
    var CURRENT_FORM = null;    // mkForm 计算 markup 时置为 formName
    var COLLECT_GEOM = false;   // 只在 markup 那一遍收集，避免 attrs() 重算时重复登记

    window.getTableFormGeom = function (formName) { return TABLE_GEOM[formName] || null; };

    // ---- 原语 ----------------------------------------------------------------

    function txt(t, x, y, size, fill, anchor, extra) {
        var o = {
            refX: 0, refY: 0,
            x: x, y: y,
            text: (t === undefined || t === null) ? "" : String(t),
            fill: fill || CLR.cellTx,
            fontSize: size || 10,
            textAnchor: anchor || "start",
            fontFamily: "Arial, 'Microsoft YaHei', sans-serif"
        };
        if (extra) {
            Object.keys(extra).forEach(function (k) { o[k] = extra[k]; });
        }
        return o;
    }

    function ln(x1, y1, x2, y2, stroke, w) {
        return { x1: x1, y1: y1, x2: x2, y2: y2, stroke: stroke || CLR.soft, strokeWidth: (w === undefined ? 0.5 : w) };
    }

    function boxAttr(x, y, w, h, fill, stroke, sw) {
        return { x: x, y: y, width: w, height: h, fill: fill || CLR.bg, stroke: stroke || CLR.soft, strokeWidth: (sw === undefined ? 0.6 : sw) };
    }

    // 表单统一"图纸底"：外框 + 内框 + 表单标题 + 表单编号 + 通栏分隔线
    function formBase(title, code, content) {
        var markup = [
            { tagName: "line", selector: "outTop" },
            { tagName: "line", selector: "outBottom" },
            { tagName: "line", selector: "outLeft" },
            { tagName: "line", selector: "outRight" },
            { tagName: "line", selector: "inTop" },
            { tagName: "line", selector: "inBottom" },
            { tagName: "line", selector: "inLeft" },
            { tagName: "line", selector: "inRight" },
            { tagName: "line", selector: "ruleLine" },
            { tagName: "text", selector: "formTitle" },
            { tagName: "text", selector: "formCode" }
        ];
        var attrs = {
            outTop: ln(0, 0, W, 0, CLR.out, 0.5),
            outBottom: ln(0, H, W, H, CLR.out, 0.5),
            outLeft: ln(0, 0, 0, H, CLR.out, 0.5),
            outRight: ln(W, 0, W, H, CLR.out, 0.5),
            inTop: ln(L, T, R, T, CLR.inner, 0.5),
            inBottom: ln(L, B, R, B, CLR.inner, 0.5),
            inLeft: ln(L, T, L, B, CLR.inner, 0.5),
            inRight: ln(R, T, R, B, CLR.inner, 0.5),
            ruleLine: ln(L, RULE_Y, R, RULE_Y, CLR.grid, 0.5),
            formTitle: txt(title, L, 46, 19, CLR.title, "start", { fontWeight: "bold" }),
            formCode: txt(code, R, 46, 10, CLR.dim, "end")
        };
        var extra = content.attrs || {};
        Object.keys(extra).forEach(function (k) { attrs[k] = extra[k]; });
        return { markup: markup.concat(content.markup || []), attrs: attrs };
    }

    // 小节标题（带短下划线）
    function sectionTitle(sel, text, x, y, size) {
        return {
            markup: [
                { tagName: "text", selector: sel },
                { tagName: "line", selector: sel + "_u" }
            ],
            attrs: {
                [sel]: txt(text, x, y, size || 13, CLR.cellTx, "start", { fontWeight: "bold" }),
                [sel + "_u"]: ln(x, y + 6, x + Math.max(48, String(text).length * (size || 13) * 0.95), y + 6, CLR.title, 1.2)
            }
        };
    }

    // 通用工程表格
    //   spec = { x, y, colW:[], head:[[cell…]…], rows:[[str…]…], headH, rowH, align:[], size }
    //   head 单元格可为字符串，或 { t, c(跨列数), size, fill }
    function formTable(pfx, spec) {
        var x = spec.x, y = spec.y;
        var colW = spec.colW || [];
        var head = spec.head || [];
        var rows = spec.rows || [];
        var headH = spec.headH || 26;
        var rowH = spec.rowH || 26;
        var totalW = 0, i;
        for (i = 0; i < colW.length; i++) totalW += colW[i];
        var headTotal = headH * head.length;
        var totalH = headTotal + rowH * rows.length;
        var markup = [], attrs = {};

        markup.push({ tagName: "rect", selector: pfx + "_bg" });
        attrs[pfx + "_bg"] = boxAttr(x, y, totalW, totalH, CLR.bg, CLR.grid, 0.6);
        if (headTotal > 0) {
            markup.push({ tagName: "rect", selector: pfx + "_hb" });
            attrs[pfx + "_hb"] = { x: x, y: y, width: totalW, height: headTotal, fill: CLR.headBg, stroke: "none" };
        }

        // 1) 表头：逐行按"该行自身的单元格边界"画竖线 —— 正确处理跨列合并
        //    （跨列单元格内部不能有竖线，否则合并效果被切碎）
        var hy = y;
        for (var r = 0; r < head.length; r++) {
            var cells = head[r] || [];
            var cx = x, colIdx = 0, n = 0;
            for (var ci = 0; ci < cells.length; ci++) {
                var raw = cells[ci];
                var c = (typeof raw === "string") ? { t: raw } : (raw || {});
                var span = c.c || 1;
                var cw = 0;
                for (var k = 0; k < span && (colIdx + k) < colW.length; k++) cw += colW[colIdx + k];
                if (cw <= 0) cw = colW[Math.min(colIdx, colW.length - 1)] || 60;

                if (c.t) {
                    var ts = pfx + "_h" + r + "_" + n;
                    markup.push({ tagName: "text", selector: ts });
                    attrs[ts] = txt(c.t, cx + cw / 2, hy + headH / 2 + 3.5, c.size || 10, c.fill || CLR.headTx, "middle");
                }
                if (colIdx > 0) {
                    var vs = pfx + "_hv" + r + "_" + n;
                    markup.push({ tagName: "line", selector: vs });
                    attrs[vs] = ln(cx, hy, cx, hy + headH, CLR.soft, 0.5);
                }
                cx += cw; colIdx += span; n++;
            }
            var ls = pfx + "_hl" + r;
            markup.push({ tagName: "line", selector: ls });
            attrs[ls] = ln(x, hy + headH, x + totalW, hy + headH, CLR.grid, 0.5);
            hy += headH;
        }

        // 2) 表体：叶子列竖线只在表体带内贯通
        var acc = x;
        for (var b = 0; b < colW.length - 1; b++) {
            acc += colW[b];
            var bx = Math.round(acc * 100) / 100;
            var bs = pfx + "_v" + b;
            markup.push({ tagName: "line", selector: bs });
            attrs[bs] = ln(bx, y + headTotal, bx, y + totalH, CLR.soft, 0.5);
        }

        // 3) 数据行
        //   ★ 每一格都生成 <text>（哪怕内容为空）——否则"空单元格"在 DOM 里根本不存在，
        //     双击既命不中、也没有 selector 可写，用户永远填不进去（用户报障：
        //     "所有图表的内容都是无法编辑的"）。空 <text> 本身不可点，
        //     但表格底板 rect 覆盖整张表 → 双击时按几何定位到格子再写值。
        for (var ri = 0; ri < rows.length; ri++) {
            var row = rows[ri] || [];
            var cy = y + headTotal + ri * rowH;
            var px = x;
            for (var cj = 0; cj < colW.length; cj++) {
                var v = row[cj];
                var al = (spec.align && spec.align[cj]) || "left";
                // ★ al 是"列对齐语义"，textAnchor 是 SVG 取值 —— 两者必须显式映射，
                //   直接把 "right" 当 textAnchor 会被 SVG 判非法并静默回落成 start，
                //   右对齐单元格会溢出到右侧列上（文字压字）。
                var anchor = al === "right" ? "end" : (al === "center" ? "middle" : "start");
                var tx = al === "left" ? px + 6 : (al === "right" ? px + colW[cj] - 6 : px + colW[cj] / 2);
                var rs = pfx + "_r" + ri + "_" + cj;
                markup.push({ tagName: "text", selector: rs });
                attrs[rs] = txt((v === undefined || v === null) ? "" : v,
                    tx, cy + rowH / 2 + 3.5, spec.size || 9.5, CLR.cellTx, anchor);
                px += colW[cj];
            }
            if (ri < rows.length - 1) {
                var rls = pfx + "_rl" + ri;
                markup.push({ tagName: "line", selector: rls });
                attrs[rls] = ln(x, cy + rowH, x + totalW, cy + rowH, CLR.soft, 0.5);
            }
        }

        // 4) 几何登记：双击空白格时用来反算 (row, col)
        if (COLLECT_GEOM && CURRENT_FORM) {
            (TABLE_GEOM[CURRENT_FORM] = TABLE_GEOM[CURRENT_FORM] || []).push({
                pfx: pfx, x: x, y: y, colW: colW.slice(),
                headH: headH, rowH: rowH, headRows: head.length, rowCount: rows.length,
                align: (spec.align || []).slice(), size: spec.size || 9.5
            });
        }
        return { markup: markup, attrs: attrs };
    }

    // 把若干 content 片段拼成一个 content
    function join() {
        var markup = [], attrs = {};
        for (var i = 0; i < arguments.length; i++) {
            var part = arguments[i];
            if (!part) continue;
            markup = markup.concat(part.markup || []);
            var a = part.attrs || {};
            Object.keys(a).forEach(function (k) { attrs[k] = a[k]; });
        }
        return { markup: markup, attrs: attrs };
    }

    // 表单定义工厂：markup 取一次，attrs 每次现算（避免同一份 attrs 被多次插入共享）
    function mkForm(title, code, formId, formName, contentFn) {
        // markup 那一遍顺便收集表格几何（只在这一次收集，attrs() 重算时不重复登记）
        var prevForm = CURRENT_FORM;
        CURRENT_FORM = formName;
        COLLECT_GEOM = true;
        TABLE_GEOM[formName] = [];
        var markupContent;
        try {
            markupContent = contentFn();
        } finally {
            COLLECT_GEOM = false;
            CURRENT_FORM = prevForm;
        }
        var geom = TABLE_GEOM[formName];

        return {
            width: W,
            height: H,
            color: CLR.title,
            label: formName,
            category: "表格",
            tableGeom: geom,
            markup: formBase(title, code, markupContent).markup,
            attrs: function () { return formBase(title, code, contentFn()).attrs; },
            defaultAttributes: {
                "表单名称": formName,
                "表单编号": formId,
                "表单文件": formId + ".f26",
                "幅面": "A3 横向"
            },
            ports: []
        };
    }

    // 生成 n 行全空行（尾部的空白行同样要有网格线）
    function emptyRows(n, cols) {
        var out = [];
        for (var i = 0; i < n; i++) {
            var r = [];
            for (var j = 0; j < cols; j++) r.push("");
            out.push(r);
        }
        return out;
    }

    // ========================================================================
    // 1) 封面 —— F26_001.f26
    //    富岛科技抬头 + 公司/客户/项目描述/项目编号 + 制造商 + 制作信息 + 创建/编辑日期
    // ========================================================================
    SYMBOL_DEFS.Table_Cover = mkForm("封面", "F26_001", "F26_001", "封面", function () {
        var left = L, right = R, wid = right - left;
        var labelX = left + 25, valueX = left + 325;

        var markup = [
            { tagName: "rect", selector: "logoBand" },
            { tagName: "rect", selector: "logoMark" },
            { tagName: "text", selector: "logoText" },
            { tagName: "line", selector: "logoDiv" },
            { tagName: "text", selector: "logoCompany" },
            { tagName: "text", selector: "logoAddress" },
            { tagName: "text", selector: "logoBrand" },

            { tagName: "rect", selector: "metaA" },
            { tagName: "line", selector: "sep1" },
            { tagName: "rect", selector: "metaB" },
            { tagName: "line", selector: "sepB" },
            { tagName: "line", selector: "sep2" },
            { tagName: "rect", selector: "metaC" }
        ];
        var attrs = {
            logoBand: boxAttr(left, T, wid, 72, CLR.band, CLR.soft, 0.5),
            logoMark: { x: left + 28, y: T + 16, width: 60, height: 40, fill: "#DC2626", stroke: "none", rx: 4 },
            logoText: txt("富", left + 58, T + 42, 22, "#FFFFFF", "middle", { fontWeight: "bold" }),
            logoBrand: txt("富岛科技", left + 100, T + 38, 20, "#E2E8F0", "start", { fontWeight: "bold" }),
            logoDiv: ln(left + 300, T + 12, left + 300, T + 60, CLR.soft, 0.5),
            logoCompany: txt("南京富岛信息工程有限公司", left + 320, T + 34, 14, CLR.cellTx, "start"),
            logoAddress: txt("南京市江北新区桐雨路6号", left + 320, T + 54, 10, CLR.dim, "start"),

            // A 区：公司 / 项目描述 / 项目编号
            metaA: boxAttr(left, 120, wid, 132, CLR.bg, CLR.soft, 0.5),
            sep1: ln(left, 262, right, 262, CLR.grid, 0.5),
            // B 区：制造商 + 制作信息
            metaB: boxAttr(left, 262, wid, 296, CLR.bg, CLR.soft, 0.5),
            sepB: ln(left, 316, right, 316, CLR.grid, 0.5),
            sep2: ln(left, 570, right, 570, CLR.grid, 0.5),
            // C 区：创建 / 编辑 / 页数
            metaC: boxAttr(left, 570, wid, 132, CLR.bg, CLR.soft, 0.5)
        };
        var kvA = [
            ["公司/客户:", "$(COMPANY)", 156],
            ["项目描述:", "$(PROJECT_DESC)", 190],
            ["项目编号:", "$(PROJECT_NO)", 224]
        ];
        kvA.forEach(function (row, i) {
            markup.push({ tagName: "text", selector: "aK" + i });
            markup.push({ tagName: "text", selector: "aV" + i });
            attrs["aK" + i] = txt(row[0], labelX, row[2], 12, CLR.dim, "start");
            attrs["aV" + i] = txt(row[1], valueX, row[2], 12, CLR.cellTx, "start");
        });

        markup.push({ tagName: "text", selector: "bMakerK" });
        markup.push({ tagName: "text", selector: "bMakerV" });
        attrs.bMakerK = txt("制造商(公司):", labelX, 294, 12, CLR.dim, "start");
        attrs.bMakerV = txt("$(MANUFACTURER)", valueX, 294, 12, CLR.cellTx, "start");

        var kvB = [
            ["项目名称:", "$(PROJECT_NAME)", 344],
            ["制作:", "$(AUTHOR)", 376],
            ["类型:", "$(PROJECT_TYPE)", 408],
            ["安装地点:", "$(INSTALL_SITE)", 440],
            ["项目负责人:", "$(PROJECT_MANAGER)", 472]
        ];
        kvB.forEach(function (row, i) {
            markup.push({ tagName: "text", selector: "bK" + i });
            markup.push({ tagName: "text", selector: "bV" + i });
            attrs["bK" + i] = txt(row[0], labelX, row[2], 12, CLR.dim, "start");
            attrs["bV" + i] = txt(row[1], valueX, row[2], 12, CLR.cellTx, "start");
        });

        var kvC = [
            ["创建日期", "$(DATE_CREATE)", 606],
            ["编辑日期", "$(DATE_EDIT)", 640]
        ];
        kvC.forEach(function (row, i) {
            markup.push({ tagName: "text", selector: "cK" + i });
            markup.push({ tagName: "text", selector: "cV" + i });
            attrs["cK" + i] = txt(row[0], labelX, row[2], 12, CLR.dim, "start");
            attrs["cV" + i] = txt(row[1], valueX, row[2], 12, CLR.cellTx, "start");
        });
        markup.push({ tagName: "text", selector: "cSrcK" });
        markup.push({ tagName: "text", selector: "cSrcV" });
        markup.push({ tagName: "text", selector: "cPageK" });
        markup.push({ tagName: "text", selector: "cPageV" });
        attrs.cSrcK = txt("源自(缩写):", left + 560, 668, 11, CLR.dim, "start");
        attrs.cSrcV = txt("$(SOURCE_ABBR)", left + 660, 668, 11, CLR.cellTx, "start");
        // ★ 标签左移到 right-165：$(PAGE_COUNT) 占位符（13 字符）比解析后的 "16" 宽得多，
        //   标签贴着 right-60 时，未更新的模板态会和占位符挤在一起（压字体检会报）。
        attrs.cPageK = txt("页数", right - 165, 668, 11, CLR.dim, "start");
        attrs.cPageV = txt("$(PAGE_COUNT)", right - 8, 668, 11, CLR.cellTx, "end");

        return { markup: markup, attrs: attrs };
    });

    // ========================================================================
    // 2) 材料规格 —— F26_006.f26（含上半页「连线规定」）
    // ========================================================================
    SYMBOL_DEFS.Table_MaterialSpec = mkForm("连线规定", "F26_006", "F26_006", "材料规格", function () {
        var markup = [], attrs = {};
        var colW = [340, 325, 330];
        var colX = [L, L + 340, L + 665];

        // ---- 标题右侧的规范说明 ----
        markup.push({ tagName: "text", selector: "titleNote" });
        attrs.titleNote = txt("（符合 IEC 60757 的缩写符号）", L + 210, 46, 11, CLR.dim, "start");

        // ---- 连线颜色 ----
        var s1 = sectionTitle("secColor", "连线颜色", L, 92, 13);
        markup = markup.concat(s1.markup);
        Object.keys(s1.attrs).forEach(function (k) { attrs[k] = s1.attrs[k]; });

        markup.push({ tagName: "rect", selector: "colorBox" });
        attrs.colorBox = boxAttr(L, 104, 995, 112, CLR.bg, CLR.soft, 0.5);
        for (var i = 1; i < colW.length; i++) {
            var vs = "colorV" + i;
            markup.push({ tagName: "line", selector: vs });
            attrs[vs] = ln(colX[i], 104, colX[i], 216, CLR.soft, 0.5);
        }
        var colorCols = [
            [["AC 主电流", "黑色 (BK)"], ["DC 主电流", "褐色 (BK)"], ["中性导线", "蓝色 (BU)"], ["安全线", "黄绿色 (GN/YE)"]],
            [["AC 控制电路 ≥ 50V", "红色 (RD)"], ["AC 控制电路 < 50V", "红色 (RD)"], ["DC 控制电路", "灰色 (GY)"]],
            [["外部电压", "橙色 (OG)"], ["联锁电路", "橙色 (OG)"], ["测量导线", "紫色 (VT)"], ["电流互感器", "棕色 (BN)"]]
        ];
        colorCols.forEach(function (col, ci) {
            col.forEach(function (row, ri) {
                var y = 126 + ri * 22;
                var ks = "cc" + ci + "_" + ri, vs2 = "cv" + ci + "_" + ri;
                markup.push({ tagName: "text", selector: ks });
                markup.push({ tagName: "text", selector: vs2 });
                attrs[ks] = txt(row[0], colX[ci] + 10, y, 9.5, CLR.cellTx, "start");
                attrs[vs2] = txt(row[1], colX[ci] + colW[ci] - 10, y, 9.5, CLR.headTx, "end");
            });
        });

        // ---- 最小截面积 | 连线 ----
        var s2 = sectionTitle("secArea", "最小截面积", L, 240, 13);
        var s3 = sectionTitle("secWire", "连线", L + 502, 240, 13);
        markup = markup.concat(s2.markup, s3.markup);
        Object.keys(s2.attrs).forEach(function (k) { attrs[k] = s2.attrs[k]; });
        Object.keys(s3.attrs).forEach(function (k) { attrs[k] = s3.attrs[k]; });

        markup.push({ tagName: "rect", selector: "areaBox" });
        markup.push({ tagName: "line", selector: "areaV" });
        attrs.areaBox = boxAttr(L, 252, 995, 104, CLR.bg, CLR.soft, 0.5);
        attrs.areaV = ln(L + 492, 252, L + 492, 356, CLR.grid, 0.5);

        var areaRows = [["主电流", ""], ["安全线", ""], ["控制导线", ""], ["PLC 连线", ""]];
        areaRows.forEach(function (row, i) {
            var y = 274 + i * 22;
            markup.push({ tagName: "text", selector: "arK" + i });
            attrs["arK" + i] = txt(row[0], L + 10, y, 9.5, CLR.cellTx, "start");
        });
        var wireRows = [
            ["0,5 – 1,0 mm²", "H05V-K PVC 芯电缆"],
            ["1,5 – 150 mm²", "H07V-K PVC 芯电缆"]
        ];
        wireRows.forEach(function (row, i) {
            var y = 278 + i * 36;
            markup.push({ tagName: "text", selector: "wrK" + i });
            markup.push({ tagName: "text", selector: "wrV" + i });
            attrs["wrK" + i] = txt(row[0], L + 502, y, 9.5, CLR.cellTx, "start");
            attrs["wrV" + i] = txt(row[1], L + 640, y, 9.5, CLR.headTx, "start");
        });

        // ---- 材料规格（第二大节）----
        markup.push({ tagName: "text", selector: "bigTitle" });
        markup.push({ tagName: "line", selector: "bigTitleU" });
        attrs.bigTitle = txt("材料规格", L, 400, 17, CLR.title, "start", { fontWeight: "bold" });
        attrs.bigTitleU = ln(L, 410, L + 150, 410, CLR.title, 1.4);

        markup.push({ tagName: "rect", selector: "specBox" });
        markup.push({ tagName: "line", selector: "specV" });
        attrs.specBox = boxAttr(L, 424, 995, 172, CLR.bg, CLR.soft, 0.5);
        attrs.specV = ln(L + 492, 424, L + 492, 596, CLR.grid, 0.5);

        markup.push({ tagName: "text", selector: "cabTitle" });
        markup.push({ tagName: "line", selector: "cabTitleU" });
        markup.push({ tagName: "text", selector: "terTitle" });
        markup.push({ tagName: "line", selector: "terTitleU" });
        attrs.cabTitle = txt("箱柜", L + 10, 448, 12, CLR.cellTx, "start", { fontWeight: "bold" });
        attrs.cabTitleU = ln(L + 10, 454, L + 46, 454, CLR.title, 1.1);
        attrs.terTitle = txt("端子", L + 502, 448, 12, CLR.cellTx, "start", { fontWeight: "bold" });
        attrs.terTitleU = ln(L + 502, 454, L + 538, 454, CLR.title, 1.1);

        var cabRows = ["箱柜", "箱柜底座", "箱柜颜色", "防护等级"];
        cabRows.forEach(function (t, i) {
            markup.push({ tagName: "text", selector: "cab" + i });
            attrs["cab" + i] = txt(t, L + 10, 482 + i * 24, 9.5, CLR.cellTx, "start");
        });
        var terRows = ["端子", "至 2,5 mm²", "4 至 150 mm²"];
        terRows.forEach(function (t, i) {
            markup.push({ tagName: "text", selector: "ter" + i });
            attrs["ter" + i] = txt(t, L + 502, 482 + i * 24, 9.5, CLR.cellTx, "start");
        });

        return { markup: markup, attrs: attrs };
    });

    // ========================================================================
    // 3) 图纸目录 —— F06_001.f26
    // ========================================================================
    //   ★ R1（Round 6）：图纸目录是**报表表单** —— 数据行不再内置样例，由报表引擎
    //     扫描全工程页表后经 window.updateTableForms({ tables }) 下发（见
    //     tools/report-engine.mjs）。模板留 26 行空网格 = A3 纸面容量上限
    //     （headH 30 + 26×rowH 23 = 628 ≤ 可用高 648），页数超出时报表引擎自行截断。
    SYMBOL_DEFS.Table_DrawingDirectory = mkForm("目录", "F06_001", "F06_001", "图纸目录", function () {
        // 末两列（日期 / 编辑者）走占位符宏 —— 「更新报表」时按工程最新状态重刷；
        // 前 3 列（页 / 页描述 / 增补页字段）由宿主按工程页表整体下发。
        return formTable("dir", {
            x: L, y: TOP,
            colW: [120, 380, 330, 100, 65],
            head: [["页", "页描述", "增补页字段", "日期", "编辑者"]],
            rows: emptyRows(26, 5),
            headH: 30, rowH: 23, size: 9
        });
    });

    // ========================================================================
    // 4) 结构标识符总览 —— F24_001.f26
    // ========================================================================
    //   ★ R1：结构标识符总览的数据行由报表引擎扫描「结构管理器 + 全工程页」生成，
    //     模板只留 23 行空网格（左右各一组「完整名称 / 标签 / 结构描述」三列）。
    SYMBOL_DEFS.Table_StructureOverview = mkForm("结构标识符总览", "F24_001", "F24_001", "结构标识符总览", function () {
        return formTable("str", {
            x: L, y: TOP,
            colW: [130, 90, 280, 130, 90, 275],
            head: [["完整的名称", "标签", "结构描述", "完整的名称", "标签", "结构描述"]],
            rows: emptyRows(23, 6),
            headH: 34, rowH: 26, size: 9
        });
    });

    // ========================================================================
    // 5) 部件汇总表 —— F02_001.f26
    // ========================================================================
    //   ★ R1：部件汇总表的数据行由报表引擎按「部件编号 / 型号」聚合全工程器件生成。
    //     模板保留 23 行空网格 = A3 单页容量上限（headH 40 + 23×rowH 26 = 638 ≤ 648）；
    //     器件类别超出 23 行时，报表引擎在**下一张同表单页**上续排（EPLAN 的「续页」做法）。
    SYMBOL_DEFS.Table_PartSummary = mkForm("部件汇总表", "F02_001", "F02_001", "部件汇总表", function () {
        return formTable("bom", {
            x: L, y: TOP,
            colW: [130, 50, 240, 210, 150, 72, 73, 70],
            head: [[
                { t: "订货编号" }, { t: "数量" },
                { t: "描述 / 名称" }, { t: "类型号 / 部件编号" },
                { t: "制造商 / 供应商" }, { t: "单价" }, { t: "总价" }, { t: "位置" }
            ]],
            rows: emptyRows(23, 8),
            headH: 40, rowH: 26, size: 9,
            align: ["left", "center", "left", "left", "left", "right", "right", "center"]
        });
    });

    // ========================================================================
    // 6) 电缆总览 —— F10_003.f26
    // ========================================================================
    //   ★ R1：电缆总览的数据行由报表引擎扫描全工程「电缆定义线」（Cable_Definition_Line）
    //     生成。模板只留 26 行空网格（headH 24 + 26×rowH 24 = 648，正好铺满可用高）。
    SYMBOL_DEFS.Table_CableOverview = mkForm("电缆总览", "F10_003", "F10_003", "电缆总览", function () {
        return formTable("cab", {
            x: L, y: TOP,
            colW: [200, 150, 150, 120, 55, 55, 70, 195],
            head: [["电缆代号", "从", "至", "电缆型号", "导线", "Ø", "长度", "功能文本"]],
            rows: emptyRows(26, 8),
            headH: 24, rowH: 24, size: 8.5,
            align: ["left", "left", "left", "left", "center", "center", "right", "left"]
        });
    });

    // ========================================================================
    // 7) 电缆图表 —— F09_002.f26
    // ========================================================================
    //   ★ R1：电缆图表 = 上半页「电缆铭牌信息条」+ 下半页「芯线接续表」。
    //     两者都由报表引擎填充：信息条走占位符宏 $(CABLE_*)（逐页注入，见
    //     tools/report-engine.mjs 的 macro 载荷），接续表走 updateTableForms 的行数据。
    SYMBOL_DEFS.Table_CableDiagram = mkForm("电缆图表", "F09_002", "F09_002", "电缆图表", function () {
        var markup = [], attrs = {};
        var topY = TOP, topH = 68;

        markup.push({ tagName: "rect", selector: "infoBox" });
        markup.push({ tagName: "line", selector: "infoH" });
        markup.push({ tagName: "line", selector: "infoV1" });
        markup.push({ tagName: "line", selector: "infoV2" });
        markup.push({ tagName: "line", selector: "infoV3" });
        attrs.infoBox = boxAttr(L, topY, 995, topH, CLR.bg, CLR.grid, 0.6);
        attrs.infoH = ln(L, topY + 34, R, topY + 34, CLR.soft, 0.5);
        attrs.infoV1 = ln(L + 130, topY, L + 130, topY + topH, CLR.soft, 0.5);
        attrs.infoV2 = ln(L + 560, topY, L + 560, topY + topH, CLR.soft, 0.5);
        attrs.infoV3 = ln(L + 690, topY, L + 690, topY + topH, CLR.soft, 0.5);

        var info = [
            ["iNameK", "电缆名称", L + 8, topY + 22, 10, CLR.headTx],
            ["iNameV", "$(CABLE_NAME)", L + 140, topY + 22, 10, CLR.cellTx],
            ["iModelK", "电缆型号", L + 570, topY + 22, 10, CLR.headTx],
            ["iModelV", "$(CABLE_SPEC)", L + 700, topY + 22, 10, CLR.cellTx],
            ["iFuncK", "功能文本", L + 8, topY + 56, 10, CLR.headTx],
            ["iFuncV", "$(CABLE_FUNC)", L + 140, topY + 56, 10, CLR.cellTx],
            ["iCoreK", "导线芯数", L + 370, topY + 56, 10, CLR.headTx],
            ["iCoreV", "$(CABLE_CORES)", L + 425, topY + 56, 10, CLR.cellTx],
            ["iSecK", "截面积", L + 560, topY + 56, 10, CLR.headTx],
            ["iSecV", "$(CABLE_SECTION)", L + 640, topY + 56, 10, CLR.cellTx],
            ["iLenK", "电缆长度", L + 750, topY + 56, 10, CLR.headTx],
            ["iLenV", "$(CABLE_LENGTH)", L + 830, topY + 56, 10, CLR.cellTx]
        ];
        info.forEach(function (it) {
            markup.push({ tagName: "text", selector: it[0] });
            attrs[it[0]] = txt(it[1], it[2], it[3], it[4], it[5], "start");
        });

        var table = formTable("cdg", {
            x: L, y: topY + topH + 8,
            colW: [105, 100, 105, 55, 45, 130, 55, 100, 300],
            head: [["功能文本", "页/列", "目标说明对象", "连接点", "芯线", "目标说明依据", "连接点", "页/列", "功能文本"]],
            rows: emptyRows(21, 9),
            headH: 28, rowH: 26, size: 9,
            align: ["left", "left", "left", "center", "center", "left", "center", "left", "left"]
        });

        return join({ markup: markup, attrs: attrs }, table);
    });

    // ========================================================================
    // 8) 端子排总览 —— F14_001.f26
    // ========================================================================
    //   ★ R1：端子排总览的数据行由报表引擎按端子的 data.attributes.端子排 分组生成
    //     （Terminal 无 terminalNumber 属性，只有 attributes.端子排 + label）。
    SYMBOL_DEFS.Table_TerminalStripOverview = mkForm("端子排总览", "F14_001", "F14_001", "端子排总览", function () {
        return formTable("tso", {
            x: L, y: TOP,
            colW: [180, 300, 75, 85, 80, 80, 75, 120],
            head: [
                [
                    { t: "端子排" }, { t: "端子排定义文本" },
                    { t: "端子", c: 5 }, { t: "端子图的图页" }
                ],
                ["", "", "第一", "上一个", "总和PE", "总和N", "总数", ""]
            ],
            rows: emptyRows(22, 8),
            headH: 27, rowH: 26, size: 9,
            align: ["left", "left", "center", "center", "center", "center", "center", "left"]
        });
    });

    // ========================================================================
    // 9) 端子图表 —— F13_001-nzz.f26
    // ========================================================================
    //   ★ R1：端子图表的数据行由报表引擎逐**端子**生成（每行 = 一只端子，
    //     左右两半分别是它的上/下两个连接端）—— 端子总数 26，模板留 28 行余量，
    //     行高收到 22（headH 30 + 28×22 = 646 ≤ 可用高 648）。
    SYMBOL_DEFS.Table_TerminalDiagram = mkForm("端子图表", "F13_001-nzz", "F13_001", "端子图表", function () {
        var head = [["端子 / 导线", "电缆编号", "电缆规格", "连接点", "芯线", "目标代号", "目标代号", "连接点", "电缆编号", "电缆规格", "导线", "页/列"]];
        return formTable("tdg", {
            x: L, y: TOP,
            colW: [65, 90, 90, 70, 50, 115, 115, 70, 90, 90, 65, 85],
            head: head,
            rows: emptyRows(28, 12),
            headH: 30, rowH: 22, size: 8.5,
            align: ["center", "left", "center", "center", "center", "left", "left", "center", "left", "center", "center", "left"]
        });
    });

    // ---- 便捷查询 / 落图入口 --------------------------------------------------

    // 按 SymbolType / 表单编号（F26_001）/ 文件名（F26_001.f26）/ 中文名 解析注册表条目
    window.getTableFormInfo = function (key) {
        var list = window.ELECTRICAL_TABLE_FORMS || [];
        var k = String(key || "").trim().toLowerCase();
        if (!k) return null;
        for (var i = 0; i < list.length; i++) {
            var f = list[i];
            if (f.symbolType.toLowerCase() === k ||
                f.id.toLowerCase() === k ||
                (f.file || "").toLowerCase() === k ||
                f.name === key) {
                return f;
            }
        }
        return null;
    };

    // 把指定表单落到当前画布（同一页只保留一张表单：先清掉同类节点）
    //   返回落图后的节点 id；参数非法 / 符号未定义时返回 null。
    window.insertTableForm = function (key) {
        var form = window.getTableFormInfo(key);
        if (!form) return null;
        var def = SYMBOL_DEFS[form.symbolType];
        if (!def) return null;
        if (typeof graph === "undefined" || !graph) return null;

        // 清掉画布上已有的同类表格 + 其它工程表单（一页一表单）
        var stale = graph.getNodes().filter(function (n) {
            var st = (n.getData && n.getData() || n.data || {}).symbolType || "";
            return st === form.symbolType || !!window.__isTableFormSymbolType(st);
        });
        if (stale.length) graph.removeCells(stale);

        var node = graph.addNode({
            shape: "electrical-symbol",
            x: 0,
            y: 0,
            width: def.width,
            height: def.height,
            zIndex: -999,
            data: { symbolType: form.symbolType, isFrame: true, tableFormId: form.id, tableFormFile: form.file },
            attrs: def.attrs(def.color),
            markup: def.markup,
            ports: []
        });
        node.toBack();
        node.prop("movable", false);
        window.zoomToFitAndSync({ padding: 30, maxScale: 1 });
        return node.id;
    };

    // ========================================================================
    //  单元格读写 / 几何定位 / 「更新报表」引擎
    // ========================================================================

    // 写一个单元格文字。opts.manual !== false 时登记为"手工值"，
    // 之后的「更新报表」不会再被宏 / 行数据覆盖（用户改的优先）。
    window.setTableCellText = function (node, selector, value, opts) {
        if (!node || !selector) return false;
        opts = opts || {};
        try {
            node.setAttrByPath(selector + "/text", (value === undefined || value === null) ? "" : String(value));
            if (opts.manual !== false) {
                var d = (node.getData && node.getData()) || {};
                var ov = d.__macroOverride || {};
                if (!ov[selector]) {
                    ov[selector] = 1;
                    if (typeof window.mergeCellData === "function") window.mergeCellData(node, { __macroOverride: ov });
                }
            }
            return true;
        } catch (e) {
            console.warn("写单元格失败:", selector, e);
            return false;
        }
    };

    // 由"节点局部坐标"反算落在哪张表、哪一格（表头返回 header:true）
    window.tableCellFromLocalPoint = function (node, lx, ly) {
        if (!node) return null;
        var d = (node.getData && node.getData()) || {};
        var def = SYMBOL_DEFS[d.symbolType];
        var geom = (def && def.tableGeom) || [];
        for (var i = 0; i < geom.length; i++) {
            var g = geom[i];
            var headTotal = g.headH * g.headRows;
            var totalW = 0, k;
            for (k = 0; k < g.colW.length; k++) totalW += g.colW[k];
            var totalH = headTotal + g.rowH * g.rowCount;
            if (lx < g.x || lx > g.x + totalW || ly < g.y || ly > g.y + totalH) continue;
            if (ly < g.y + headTotal) return { pfx: g.pfx, header: true, ri: -1, cj: -1 };
            var ri = Math.floor((ly - (g.y + headTotal)) / g.rowH);
            if (ri < 0) ri = 0;
            if (ri >= g.rowCount) ri = g.rowCount - 1;
            var acc = g.x, cj = g.colW.length - 1;
            for (k = 0; k < g.colW.length; k++) {
                if (lx < acc + g.colW[k]) { cj = k; break; }
                acc += g.colW[k];
            }
            return { pfx: g.pfx, ri: ri, cj: cj, selector: g.pfx + "_r" + ri + "_" + cj };
        }
        return null;
    };

    // 宿主下发 / 缓存的行数据（按 表单编号 | SymbolType | 文件名 索引）
    window.TABLE_FORM_DATA = window.TABLE_FORM_DATA || {};
    window.setTableFormData = function (tables) {
        if (tables && typeof tables === "object") {
            Object.keys(tables).forEach(function (k) { window.TABLE_FORM_DATA[k] = tables[k]; });
        }
        return window.TABLE_FORM_DATA;
    };

    // 按行数据写一张表（payload = { pfx?, rows: [[…]] }），手工值优先
    function applyTableRows(node, payload, overrides) {
        var d = (node.getData && node.getData()) || {};
        var def = SYMBOL_DEFS[d.symbolType];
        var geom = (def && def.tableGeom) || [];
        if (!geom.length || !payload || !Array.isArray(payload.rows)) return 0;
        var g = null;
        for (var i = 0; i < geom.length; i++) {
            if (!payload.pfx || geom[i].pfx === payload.pfx) { g = geom[i]; break; }
        }
        if (!g) return 0;
        var changed = 0;
        payload.rows.forEach(function (row, ri) {
            if (ri >= g.rowCount) return;
            (row || []).forEach(function (val, cj) {
                if (cj >= g.colW.length) return;
                var sel = g.pfx + "_r" + ri + "_" + cj;
                if (overrides && overrides[sel]) return;
                var v = (val === undefined || val === null) ? "" : String(val);
                var cur = node.getAttrByPath ? node.getAttrByPath(sel + "/text") : undefined;
                if (cur !== v) { node.setAttrByPath(sel + "/text", v); changed++; }
            });
        });
        return changed;
    }

    // 单张表单的宏 / 行数据刷新
    function updateOneTableForm(node, ctx, tables) {
        var d = (node.getData && node.getData()) || {};
        var overrides = d.__macroOverride || {};
        var templates = d.__macroTemplate || {};
        var attrs = (node.getAttrs && node.getAttrs()) || {};
        var changed = 0, tplDirty = false;

        // 1) 采集模板串：任何"当前文本里还带 $(…)"的格子登记为模板。
        //    模板串必须留档 —— 替换过一次后文本里就没有占位符了，
        //    不留档的话第二次更新（改了项目名）就无从重解析。
        Object.keys(attrs).forEach(function (sel) {
            if (overrides[sel]) return;
            var a = attrs[sel];
            if (!a || typeof a.text !== "string") return;
            if (!window.hasTableMacro(a.text)) return;
            if (templates[sel] !== a.text) { templates[sel] = a.text; tplDirty = true; }
        });
        if (tplDirty && typeof window.mergeCellData === "function") {
            window.mergeCellData(node, { __macroTemplate: templates });
        }

        // 2) 按模板重新解析宏
        Object.keys(templates).forEach(function (sel) {
            if (overrides[sel]) return;
            var nv = window.resolveTableMacros(templates[sel], ctx);
            var cur = node.getAttrByPath ? node.getAttrByPath(sel + "/text") : undefined;
            if (cur !== nv) { node.setAttrByPath(sel + "/text", nv); changed++; }
        });

        // 3) 宿主下发的行数据
        var payload = null;
        if (tables) {
            payload = tables[d.tableFormId] || tables[d.symbolType] || tables[d.tableFormFile] || null;
        }
        if (payload) changed += applyTableRows(node, payload, overrides);

        return changed;
    }

    // ★ Ribbon「更新报表」：把当前图纸上的工程表单按最新上下文 / 行数据重刷一遍。
    //   opts = { macros?: {…}, tables?: {…}, allPages?: bool }
    //   返回 { nodes, changed }
    window.updateTableForms = function (opts) {
        opts = opts || {};
        if (typeof graph === "undefined" || !graph) return { nodes: 0, changed: 0 };
        var ctx = opts.macros ? window.setTableMacroContext(opts.macros) : macroCtx;
        if (opts.tables) window.setTableFormData(opts.tables);
        var tables = opts.tables || window.TABLE_FORM_DATA;

        var nodes = (graph.getNodes ? graph.getNodes() : []).filter(function (n) {
            var st = ((n.getData && n.getData()) || {}).symbolType || "";
            return !!(window.__isTableFormSymbolType && window.__isTableFormSymbolType(st));
        });

        var changed = 0;
        nodes.forEach(function (node) { changed += updateOneTableForm(node, ctx, tables); });
        return { nodes: nodes.length, changed: changed };
    };
})();
