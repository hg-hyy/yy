    // ═══════════ 页1：总电源分配（三相五线底部进线 · PDP → 总断路器 → 顶部中断点传递） ═══════════
    {
        id: "shs3-power", title: "总电源分配", docType: "EFS1",
        higher: "PWR", location: "PDB", pageIndex: 7,
        pageType: "多线原理图 (交互式)", pageDesc: "三相五线 AC380V 总进线与分配（电位定义点底部进线）",
        sheetKind: "schematic",
        frame: { title: "总电源分配", description: "L1/L2/L3/N/PE · 电位定义点进线", docNo: "SHS3-PWR-01" },
        nodes: [
            // ── 底部电位定义点（从底部进线，全工程唯一定义源）──
            PDP("pdpL1", 290, 520, "L1", "AC380V", "16mm²", "YE"),
            PDP("pdpL2", 330, 520, "L2", "AC380V", "16mm²", "GN"),
            PDP("pdpL3", 370, 520, "L3", "AC380V", "16mm²", "RD"),
            PDP("pdpN", 410, 520, "N", "AC380V", "16mm²", "BU"),
            PDP("pdpPE", 450, 520, "PE", "AC380V", "16mm²", "GNYE"),
            // ── 总断路器（只断 L1/L2/L3，N/PE 直通）──
            n("qf0", "Breaker_3P", 280, 300, "QF0", { 型号: "iC65N-C32", 额定电流: "32A" }),
            // ── 顶部中断点（跨页传递 L1/L2/L3/N/PE）──
            n("ipL1", "InterruptionPoint", 295, 60, "L1", null, { dir: "bottom" }),
            n("ipL2", "InterruptionPoint", 335, 60, "L2", null, { dir: "bottom" }),
            n("ipL3", "InterruptionPoint", 375, 60, "L3", null, { dir: "bottom" }),
            n("ipN", "InterruptionPoint", 415, 60, "N", null, { dir: "bottom" }),
            n("ipPE", "InterruptionPoint", 455, 60, "PE", null, { dir: "bottom" }),
        ],
        edges: [
            // L1/L2/L3：PDP → QF0 → 顶部 IP（同轴竖线）
            w("pdpL1", "1", "qf0", "1", "1", "auto"),
            w("qf0", "2", "ipL1", "out", "1", "auto"),
            w("pdpL2", "1", "qf0", "3", "2", "auto"),
            w("qf0", "4", "ipL2", "out", "2", "auto"),
            w("pdpL3", "1", "qf0", "5", "3", "auto"),
            w("qf0", "6", "ipL3", "out", "3", "auto"),
            // N / PE 直通
            w("pdpN", "1", "ipN", "out", "4", "auto"),
            w("pdpPE", "1", "ipPE", "out", "5", "auto", "PE"),
        ],
    },

    // ═══════════ 页2：24V 电源分配（开关电源 AC220V→DC24V · 中断点取电/传递） ═══════════
    {
        id: "shs3-24v", title: "24V电源分配", docType: "EFS1",
        higher: "PWR", location: "PDB", pageIndex: 8,
        pageType: "多线原理图 (交互式)", pageDesc: "开关电源 S8VK-C12024：AC220V → DC24V 5A 分配",
        sheetKind: "schematic",
        frame: { title: "24V 电源分配", description: "开关电源 AC220V→DC24V", docNo: "SHS3-PWR-02" },
        nodes: [
            // ── 顶部中断点取电（L1/N/PE，与页1 同名传递）──
            n("ipL1", "InterruptionPoint", 295, 60, "L1", null, { dir: "bottom" }),
            n("ipN", "InterruptionPoint", 325, 60, "N", null, { dir: "bottom" }),
            n("ipPE", "InterruptionPoint", 355, 60, "PE", null, { dir: "bottom" }),
            // ── 开关电源（AC220V 进 / DC24V 出）──
            n("psu", "PowerSupply_24V", 270, 220, "PSU1", {
                型号: "S8VK-C12024", 输入: "AC220V", 输出: "DC24V 5A",
            }),
            // ── 顶部中断点传 24V（给页3）──
            n("ip24", "InterruptionPoint", 285, 60, "+24V", null, { dir: "bottom" }),
            n("ip0", "InterruptionPoint", 345, 60, "0V", null, { dir: "bottom" }),
            // ── 底部电位定义点（DC24V 电位定义）──
            PDP("pdp24", 280, 520, "+24V", "DC24V", "1.5mm²", "RD"),
            PDP("pdp0", 340, 520, "0V", "DC24V", "1.5mm²", "BU"),
        ],
        edges: [
            // AC 侧：L1/N/PE → PSU
            w("ipL1", "out", "psu", "L", "1", "auto"),
            w("ipN", "out", "psu", "N", "4", "auto"),
            w("ipPE", "out", "psu", "PE", "5", "auto", "PE"),
            // DC 侧：+24V / 0V 上行传页3、下行到定义点（同口扇出 2）
            w("psu", "+24V_1", "ip24", "out", "101", "auto"),
            w("psu", "+24V_1", "pdp24", "1", "101", "auto"),
            w("psu", "0V_1", "ip0", "out", "102", "auto"),
            w("psu", "0V_1", "pdp0", "1", "102", "auto"),
        ],
    },

    // ═══════════ 页3：电机控制（主电路 + 控制电路 · PLC 分布式 I/O 验证通讯） ═══════════
    {
        id: "shs3-motor", title: "电机控制", docType: "EFS1",
        higher: "MC", location: "MCB", pageIndex: 9,
        pageType: "多线原理图 (交互式)", pageDesc: "启保停主回路 + PLC 控制回路（DI 启动/停止、DQ 接触器）",
        sheetKind: "schematic",
        frame: { title: "PLC 控制电机启保停", description: "主回路 3P+FR+KM · 控制回路 PLC DI/DQ", docNo: "SHS3-MC-01" },
        nodes: [
            // ── 主回路：顶部取 L1/L2/L3/PE ──
            n("ipL1", "InterruptionPoint", 175, 60, "L1", null, { dir: "bottom" }),
            n("ipL2", "InterruptionPoint", 215, 60, "L2", null, { dir: "bottom" }),
            n("ipL3", "InterruptionPoint", 255, 60, "L3", null, { dir: "bottom" }),
            n("ipPE", "InterruptionPoint", 315, 60, "PE", null, { dir: "bottom" }),
            n("qf1", "Breaker_3P", 160, 150, "QF1", { 型号: "iC65N-C16", 额定电流: "16A" }),
            n("fr", "FR_ThermalRelay", 160, 270, "FR1", { 型号: "JR28-25", 额定电流: "16A" }),
            n("km1m", "KM_Contactor_Main", 160, 370, "KM1", { 型号: "LC1D25", 线圈电压: "DC24V" }),
            // 柜内出口端子（铁律：电缆必须经端子出柜）
            XT("xt1", 170, 480, "1", "XT3", "电机电缆 U"),
            XT("xt2", 210, 480, "2", "XT3", "电机电缆 V"),
            XT("xt3", 250, 480, "3", "XT3", "电机电缆 W"),
            n("m1", "Motor_3P", 180, 540, "M1", { 型号: "Y100L-4", 额定功率: "3.0kW" }),
            // 电缆定义线（端子与现场设备之间，铁律⑫）
            n("cbl1", "Cable_Definition_Line", 120, 505, "-W1", {
                显示设备标识符: "-W1", 规格型号: "4*4mm²", 额定电压: "0.6/1kV", 功能文本: "电机动力",
            }),
            n("c_pe", "Corner", 310, 590, "拐角", null, { dir: "topRight" }),

            // ── 控制回路：顶部取 +24V / 0V ──
            n("ip24", "InterruptionPoint", 495, 60, "+24V", null, { dir: "bottom" }),
            n("ip0", "InterruptionPoint", 795, 60, "0V", null, { dir: "bottom" }),
            // 启动支路母线：+24V → Corner → 母线 y=140 → T(自锁列) + T(启动列) → 汇合 → DI1
            n("c1", "Corner", 490, 130, "拐角", null, { dir: "topLeft" }),
            n("t_a", "TNode", 530, 130, "T", null, { dir: "bottom" }),
            n("t_b", "TNode", 570, 130, "T", null, { dir: "bottom" }),
            n("c_end", "Corner", 600, 130, "拐角", null, { dir: "leftBottom" }),
            n("km1a", "KM_Aux_LADN02", 525, 180, "KM1", { 型号: "LADN02", 功能: "自锁" }),
            n("sb1", "Button_NO", 550, 180, "SB1", { 型号: "LA38-11N" }),
            n("c_a", "Corner", 530, 250, "拐角", null, { dir: "topLeft" }),
            n("c_b", "Corner", 570, 250, "拐角", null, { dir: "topRight" }),
            n("t_j", "TNode", 560, 250, "T"),
            n("di1", "PLC_Distributed_DI", 540, 320, "PLC-DI1", { 地址: "I0.0", 功能: "启动按钮" }),
            // 停止支路：+24V → T → Corner → SB2(常闭) → DI2
            n("t_s", "TNode", 500, 300, "T"),
            n("c_s", "Corner", 650, 300, "拐角", null, { dir: "bottomRight" }),
            n("sb2", "Button_NC", 640, 180, "SB2", { 型号: "LA38-11Z" }),
            n("di2", "PLC_Distributed_DI", 630, 320, "PLC-DI2", { 地址: "I0.1", 功能: "停止按钮" }),
            // 输出支路：DQ → FR 常闭触点 → KM1 线圈 → 0V（全列 x=800）
            n("dq1", "PLC_Distributed_DQ", 770, 150, "PLC-DQ1", { 地址: "Q0.0", 功能: "KM1 线圈" }),
            n("frnc", "FR_Contact_NC", 770, 230, "FR1", { 型号: "JR28-25", 触点: "95-96 NC" }),
            n("km1c", "KM_Contactor_Coil", 780, 340, "KM1", { 型号: "LC1D25", 线圈电压: "DC24V" }),
        ],
        edges: [
            // ① 主回路：L1/L2/L3 → QF1 → FR1 → KM1 → XT → M1
            w("ipL1", "out", "qf1", "1", "21", "auto"),
            w("qf1", "2", "fr", "L1", "21", "auto"),
            w("fr", "T1", "km1m", "L1", "21", "auto"),
            w("km1m", "T1", "xt1", "1", "21", "auto"),
            w("xt1", "2", "m1", "U", "21", "auto"),
            w("ipL2", "out", "qf1", "3", "22", "auto"),
            w("qf1", "4", "fr", "L2", "22", "auto"),
            w("fr", "T2", "km1m", "L2", "22", "auto"),
            w("km1m", "T2", "xt2", "1", "22", "auto"),
            w("xt2", "2", "m1", "V", "22", "auto"),
            w("ipL3", "out", "qf1", "5", "23", "auto"),
            w("qf1", "6", "fr", "L3", "23", "auto"),
            w("fr", "T3", "km1m", "L3", "23", "auto"),
            w("km1m", "T3", "xt3", "1", "23", "auto"),
            w("xt3", "2", "m1", "W", "23", "auto"),
            // PE：顶部 → Corner → M1
            w("ipPE", "out", "c_pe", "1", "0", "auto", "PE"),
            w("c_pe", "2", "m1", "PE", "0", "auto", "PE"),
            // ② 启动支路母线（+24V → Corner → y=140 母线 → 末端 Corner 收口）
            w("ip24", "out", "c1", "1", "40", "auto"),
            w("c1", "2", "t_a", "1", "40", [[520, 140]]),
            w("t_a", "2", "t_b", "1", "40", [[550, 140]]),
            w("t_b", "2", "c_end", "1", "40", [[590, 140]]),
            // 自锁列（KM1 常开）+ 启动列（SB1）并联 → 汇合 T → DI1
            w("t_a", "3", "km1a", "51", "41", "auto", "+24V"),
            w("km1a", "52", "c_a", "1", "41", "auto", "+24V"),
            w("c_a", "2", "t_j", "1", "41", "auto", "+24V"),
            w("t_b", "3", "sb1", "13", "42", "auto"),
            w("sb1", "14", "c_b", "1", "42", "auto"),
            w("c_b", "2", "t_j", "2", "42", "auto"),
            w("t_j", "3", "di1", "IN", "43", "auto"),
            // ③ 停止支路：+24V → T → Corner → SB2(常闭) → DI2
            w("ip24", "out", "t_s", "1", "50", "auto"),
            w("t_s", "2", "c_s", "1", "50", "auto"),
            w("c_s", "2", "sb2", "11", "50", "auto"),
            w("sb2", "12", "di2", "IN", "51", "auto"),
            // ④ 输出支路：DQ → FR 常闭 → KM1 线圈 → 0V（形成回路）
            w("dq1", "OUT", "frnc", "95", "31", "auto"),
            w("frnc", "96", "km1c", "A1", "32", "auto"),
            w("km1c", "A2", "ip0", "out", "33", "auto"),
        ],
    },

// 用法：scaffold 生成 build 骨架后，把本文件内容插入 const PAGES = [ ... ] 末尾；
// 报表页 id 需改唯一前缀（如 shs3-）；然后 check-coords → build。
// 2026-10-26 生成：3 页（总电源分配 / 24V电源分配 / 电机控制），50 边 0 不同轴，
// probe-circuit-sync 40/0（PLC 通讯验证：DI 启动/停止 + DQ 线圈 + FR 常闭 + 自锁）。
