namespace ElectricalModule.ViewModels;

/// <summary>
/// 电气审查规则目录（C# 侧单一真源：对话框勾选区）。
/// ⚠ id 必须与前端 wwwroot/Electrical/js/17.rulecheck.js 的 ELECTRICAL_RULE_CATALOG
///   一字不差 —— verify-electrical-ui-contract 有源码级断言比对两边 id 集合（防漂移）。
/// 判据实现：17.rulecheck.js（纯数据、portBase 真源），与构建期铁律终检 /
/// probe-wire-clearance.mjs 审图探针同一套口径。
/// </summary>
public static class ElectricalAuditRules
{
    public sealed record AuditRule(string Id, string Group, string Name, string Desc, string Fix);

    public static readonly IReadOnlyList<AuditRule> Catalog = new[]
    {
        new AuditRule("iron1", "导线铁律", "铁律① 端口对齐",
            "每条导线两端端口必须同 x 或同 y（容差 0.75），不同轴的导线会被自动删除。",
            "把器件挪到同一端口列（节点 x = 目标端口 x − 端口局部坐标），或改经拐角/T 节点换向。"),
        new AuditRule("iron2", "导线铁律", "铁律② 同轴直线",
            "同轴端口之间必须是直线：顶点偏离主轴、斜线段、绕路（len > 曼哈顿距离）都不合规。",
            "删除多余顶点/顶点回主轴；换向只能经 Corner/TNode；绕路改布局缩短走线。"),
        new AuditRule("iron3", "导线铁律", "铁律③ 悬空端",
            "导线两端必须都落在元件端口上（悬空端会被自动删除）。",
            "把悬空端吸附到元件端口；确认不了就删掉这段导线重连。"),
        new AuditRule("busend", "导线铁律", "母排末端收口（2026-10-31 新规）",
            "母排末端必须拐角收口（末分支挂 Corner 的 2 号口）；禁止 T 节点贯通口直连出线 IP 的尾巴，禁止只接一端的 T 节点。",
            "把末端 TNode 换成 Corner（leftBottom/bottomRight），末分支挂 2 号口；删除出线 IP（跨页衔接由进线侧 IP 承担）。"),
        new AuditRule("nowj", "导线铁律", "禁用导线跨接（2026-10-31 新规）",
            "原理图禁止 Wire_Jumper 跨接：同电位分接一律 T 节点（四向），异电位需要穿越时改布局避开。",
            "删除 Wire_Jumper：同电位改放 T 节点；异电位把其中一根线改车道（错开 y/x）或挪器件消除交叉。"),
        new AuditRule("fanout", "连接规则", "端口扇出 ≤ 2",
            "一个端口最多挂 2 根导线；再多必须经端子或 T 节点分接。",
            "在超载端口串一个端子（Terminal）或 T 节点，把分支下移。"),
        new AuditRule("dangling", "连接规则", "端子两端接线",
            "端子（Terminal）的 1/2 两个口都必须接导线（探针硬规则）。",
            "补齐端子另一端接线；确认不用的空端子直接删除。"),
        new AuditRule("cablemutex", "电缆规则", "图纸类型↔电缆符号互斥（铁律⑦/⑫）",
            "原理图禁 Cable_Marker、导线禁带电缆规格数据（cableSpec/cableUsage）；系统图禁 Cable_Definition_Line。",
            "原理图表达电缆用 Cable_Definition_Line（电缆定义线）；系统图电缆标识写在电缆边上（规格+用途）。"),
        new AuditRule("cableterm", "电缆规则", "电缆定义须经端子（铁律⑧）",
            "原理图含电缆定义线或现场设备（电机等）时，本页必须有端子（Terminal）——电缆拓扑：柜内 → 端子 → 电缆定义 → 现场设备。",
            "在柜内与现场设备之间加端子排（XT），并把电缆定义线放在端子与现场设备之间。"),
        new AuditRule("cablecore", "电缆规则", "电缆芯数与规格一致",
            "电缆定义线标注的芯数（Nx截面）不得少于其实际穿过的导线数。",
            "调整电缆定义线蓝线长度只罩本电缆的导线，或把规格型号改成 Nx截面（N=实际芯数）。"),
        new AuditRule("pdp", "电位规则", "电位定义点唯一（跨页）",
            "每个电位全工程只允许一个电位定义点（PDP），其余页靠中断点继承。",
            "删除多余的电位定义点，只保留电位产生页（如电源进线页）的那一个。"),
        new AuditRule("ippair", "电位规则", "中断点成对（跨页）",
            "同一电位的跨页中断点全工程 ≥2：只有 1 只 = 指向不存在的页。",
            "在对侧页补同电位中断点，或删除孤立中断点。"),
        new AuditRule("short", "电位规则", "短路 / 同网异电位",
            "经导线直连的同一网络中不允许出现两种电位定义（如 L1 与 N 直连）。",
            "检查是否误连不同母排；需要隔离的位置改经开关/触点/端子。"),
        new AuditRule("direction", "符号规则", "方向敏感符号图形/端口同源",
            "TNode/Terminal/Corner 的图形与端口必须与 data.direction 一致（dir=top 的 T 分支必须朝上）。",
            "重开图纸（载图水合自动修正）；仍不符则选中该符号按 Tab 重新转到目标方向。"),
        new AuditRule("frame", "图面规则", "原理图页须有图框",
            "schematic 绘图页必须插入 A3 图框（纯报表页除外）。",
            "在绘图菜单插入 A3_Landscape 图框（插在 0,0）。"),
        new AuditRule("overrun", "图面规则", "越界 / 压标题栏",
            "图元不得越出图框（0..1050 × 0..740），底边不得压标题栏（y ≤ 640）。",
            "把越界图元移回绘图区（实践值 x 35..1030 / y 36..640）。"),
        new AuditRule("overlap", "图面规则", "导线穿元件",
            "导线路径不得穿过非透明元件盒（连接类/标注类透明符号除外；端头 20px 内豁免）。",
            "导线改车道绕开元件，或把障碍元件挪位；确需交叉处改经 T 节点/端子（同电位）。"),
    };
}
