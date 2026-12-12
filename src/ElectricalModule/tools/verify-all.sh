#!/usr/bin/env bash
# ElectricalModule 前端回归验证总入口
#
# 默认跑"抽取源码原文 + 仿真环境离线执行"的套件，不依赖浏览器 / WebView2。
# 加 --with-browser 再跑一次真实 Chrome 端到端套件（每套换一个探针页）。
#
# 用法：
#   ./verify-all.sh                     # 用 PATH 里的 node
#   NODE=/path/to/node ./verify-all.sh
#   ./verify-all.sh --with-browser      # 额外跑真实浏览器验证
#
# 浏览器套件清单（真实 Chrome + CDP，探针页经 PROBE_SRC 切换）：
#   portlabel-probe.html  端子号避让导线 / 模块内侧标签 / 端口显隐
#   portstyle-probe.html  端口与矩形元件样式规范
#   wiredrag-probe.html   导线自由拖动 / 连线无选区框 / 电缆定义无边框 / 框选精确命中
#   gridzoom-probe.html   网格步长一致性 / 启动缩放回执 / 系统图双击插 T 节点
#   symbollib-probe.html  符号库 JSON 驱动全链路
#   eplan-probe.html      EPLAN 级「穿越相交自动捕获」（电缆定义线 / 电位定义点 /
#                         设备连接点 / 端子排穿越线）
#
# 出图脚本（不在本入口，按需手动跑，产物落 tools/shots/）：
#   node shot-eplan.mjs      EPLAN 穿越相交自动捕获（四类图元一图同框）
#   node shot-wiredrag.mjs   导线自由拖动 / 电缆定义无边框
#   node shot-gridzoom.mjs   网格步长 / 启动缩放
#   node shot-tableform.mjs  9 张工程表格表单同框出图 + 布局体检（越界/压字）
#
# 演示项目（内置）相关：
#   node build-demo-project.mjs --diag     逐页真渲染体检 25 页蓝图（含 AI 输入分页 + R1 报表回填，不出产物）
#   node build-demo-project.mjs --preview  逐页真渲染 + 越界/压标题栏/孤儿边断言 + 出图
#   node build-demo-project.mjs            重新生成 Resources/DemoProject.elecproj
#   node build-demo-project-reversing.mjs [--diag|--preview]
#                                          第二个内置演示工程「电机正反转演示（内置）」15 页；
#                                          **严格遵守导线铁律**（每边两端端口同轴、渲染为直线），
#                                          生成后由浏览器端 __demoCheckIronRules 逐条断言，不达标不出产物
#   node verify-demo-project-reversing.js  正反转工程契约（换相/自锁/互锁/母排层次/铁律/双模板播种）
#   node probe-wire-clearance.mjs          演示工程「审图探针」（真浏览器 + 真路由）。
#                                            Round 6 起覆盖 10 类硬规则：
#                                            ① 穿元件 ② 自穿透 ③ 共线重叠 ④ 中断点/端子方向不符
#                                            ⑤ 端口扇出 ≤2（超出必须用端子分接）
#                                            ⑥ 电位定义点（PDP）只在**产生页**定义一次：
#                                              工程级判定 —— 每个出现中断点的电位全工程 ≥1 个 PDP，
#                                              且同一电位不得跨 2 页及以上重复定义
#                                            ⑦ 导线/PDP 相位配色（L1 黄 / L2 绿 / L3 红 / N 蓝 /
#                                              PE 黄绿虚线 / +24V 红 / 0V 青）
#                                            ⑧ 网表：短路 / 同网异电位 / 悬空端子
#                                            ⑨ 中断点成对：同一电位页内 ≥2 只（进/出）或带跨页参考
#                                            ⑩ 母线末端收口：T 节点贯通端口 1/2 必须两端都接线，
#                                              母线末端必须用**拐角**或中断点收口
#                                            另报「交叉」—— 异电位交叉=不连接，EPLAN 规范允许，仅提示
#   ★ 改演示内容请重跑该脚本，不要手改 .elecproj —— 产物由 verify-demo-project.js 守着
#   ★ 重跑生成器后必须提交产物（git add src/ElectricalModule/Resources && git commit），
#     并跑 node verify-demo-in-sync.mjs [--workspace] 守着「已提交 = 最新」+
#     工作区副本不被旧模板遮蔽（无指纹的旧副本用 tools/reset-demo-workspace.sh 兜底）
#     （Round 6 更新 4c 段断言：扇出 / PDP 工程级唯一 / 中断点方向 right|bottom /
#       成对 / 末端收口 / 前面板 / 泵房纯物理件 / 格兰头 / 本机 PLC / 端子+电缆定义；
#       新增 4d 段按 Round 6 需求清单逐条对账：
#         R2 380V 页无进线电缆定义 + 中断点全 dir=right
#         R3 PE 母排 Ground_Busbar 全工程唯一（其余页用接地端子 Ground_PE）
#         R5 220V 页含 L1/N 跨页电位载体（母线按 L1 黄 / N 蓝着色）
#         R1 报表引擎（tools/report-engine.mjs）扫描全工程节点/导线 → 7 张数据表单逐行可溯源
#            （图纸目录 24 行 / 结构标识符 11 行 / 部件汇总表 40 类 2 页 / 电缆总览 2 根 /
#             电缆图表 6 行 / 端子排总览 11 排 / 端子图表 26 行；且不残留任何模板样例行）
#       R6/R7/R8/R9 由 4c 段的「需求 6/7/8/9」覆盖；R10~R12 见 UI 契约 ⑤ 段）
#     （Round 7 更新 4e 段 —— 5 项缺陷修复逐条对账：
#        R7-1 电位穿透：8.Terminal.js 的 POTENTIAL_PASSTHROUGH_TYPES 补 Corner
#              + Wire_Jumper 声明双通道（V1↔V2 / H1↔H2），电位不跨通道窜
#              → 220V 页 41 根导线无一根停留默认天蓝（L1 黄 20 / N 蓝 20 / PE 黄绿 1）
#        R7-2 中断点关联参考只在跨页时出现（同页不写；50/50 全部跨页）
#        R7-3 页号 = 全工程唯一流水号 1..N（旧版 5 张原理图页号全是 1，页标识不唯一）
#        R7-4 220V 页 L1/N 进线中断点改 dir=right 与水平母线共线（不再垂直）
#        R7-5 控制柜安装板线槽-导轨间距 5px→30px；导轨器件顶边对齐导轨顶边（9/9）
#        R7-6 PLC 模拟量输入页整体平移（上边距 9px→125px，不再挤在左上角））
#     （Round 8 更新 4f 段 —— 3 项用户报障 + 1 项连带根因：
#        R8-1 PLC 数字量输出页改为**源型输出**：顶部母线 = 0V（公共回线），
#             每条输出支线挂 +24V 中断点（模块输出端 = +24V）；
#             25 根导线全部落色（0V 青 9 / +24V 红 16），无一根停留默认天蓝
#        R8-2 系统电缆连接图补齐全部三面箱柜（+GPDB 公共电源配电箱 / +ACB 恒压供水控制柜 /
#             +UPDB 仪表电源配电箱）+ 箱间电源电缆 2 根（-W1 380V / -W4 220V），
#             9 根电缆各占一个独立格兰头（Sys_Cabinet 追加第 9 口 C9）
#        R8-3 控制柜安装底板：920×540 居中（y 70..610，上下留边各 50px）、
#             线槽-导轨间隙 35px、9/9 器件顶边落在导轨顶边上
#        R8-3b 连带根因修复（非用户可见报障，但让 R8-3 的版面诉求全部失效）：
#             X6 的 Node.preprocess 里**顶层 width/height 优先级高于 size**，
#             而 7.bridge.js 的 loadDiagram 曾在 fromJSON 前无条件补顶层 width/height
#             → 蓝图声明的 920×540 被 SYMBOL_DEFS 默认的 800×600 吃掉。
#             同时把底板 4 角孔 / 门板门锁 / 标题改成相对定位（refDx/refDy + "-50%"），
#             并新增 migratePanelPlateAttrs 原地迁移旧图纸的绝对坐标。）
#
# 契约测试（纯静态，读源码原文断言）：
#   node verify-potential-colors.js   电位配色真源（POTENTIAL_COLORS / POTENTIAL_DC_COLORS）
#                                     ★ Round 6 需求 4/5：N=#2563EB 蓝 / L1=#EAB308 黄
#   node verify-eplan-cross.js        EPLAN 穿越相交自动捕获 + 求交数学真值
#   node verify-demo-project.js       演示工程产物契约（Round 5 需求 1~11 + Round 6 R1~R13）
#   node report-engine.mjs            无 CLI —— 被 build-demo-project.mjs 调用（R1 报表引擎）
#   node verify-electrical-ui-contract.js  UI/交互静态契约（含 Round 6 R9 物理件 / R10~R12 页树）
#   node verify-safe-router.js           __eplanSafeRouter 运行时桥接（真实 x6 bundle 构图 +
#                                       抽取 1.graph.js 真实函数端到端跑；edge-to-edge 防御）
#   node verify-safe-connector.js        rounded 连接器防融合守卫（真实 bundle + 真实注册表；
#                                        复现"接入处 S 弯不是直角"，修后两拐点全直角）
#   node verify-wire-handles.js          走线手柄配置（vertices/segments 参数集中 + 默认调小）
#                                       + hardReloadFrontend 热更新运行时（真实源码 + location 桩）
#   node verify-wire-label-highlight.js  导线标签选中高亮（运行时：真实 createWireLabelConfig +
#                                        真实 applyWireLabelHighlight + 桩 edge）+ 选区大盒
#                                        click-through 静态契约 + safe router 性能护栏契约
#
# CAD 引擎相关（需要本机装有 OpenCADStudio.exe）：
#   bash  verify-cad-export.sh   # DXF → DWG + 回环保真度
#   node  verify-cad-http.mjs    # REST(--http) 图元通道 → DWG
set -u

NODE_BIN="${NODE:-node}"
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$DIR" || exit 1

WITH_BROWSER=0
[ "${1:-}" = "--with-browser" ] && WITH_BROWSER=1

total_pass=0
total_fail=0
failed_suites=()

run_suite() {
    local name="$1"; shift
    echo "──────────────────────────────────────────────────────"
    echo "▶ ${name}"
    if "$NODE_BIN" "$@" 2>&1; then
        total_pass=$((total_pass + 1))
    else
        total_fail=$((total_fail + 1))
        failed_suites+=("${name}")
    fi
    echo
}

run_suite "数据写回 mergeCellData（整体替换缺陷回归）" verify-data-merge.js
# ★ 2026-11-13 补进总入口：部件分配表（BOM）桥接原先游离在外，命令面收敛（10 条命令 → applyCellPatch）
#   后它静默变红没人看见 —— 判据源随载荷形状搬家，规则（camelCase / 以文本交给 updateCellParts）不变。
run_suite "部件分配表 BOM 桥接（宿主 patch 字段 camelCase / 文本交付 / 真实 updateCellParts 九场景）" verify-parts-bridge.js
run_suite "端子电位配色 L1/L2/L3/L/N/PE"              verify-potential-colors.js
run_suite "电位名/中断点配对（铁律 59·60：IP↔IP、禁止器件位号）" verify-potential-pairing.mjs
run_suite "导线手动走线 / 拐点 / 红叉移除"             verify-wire-routing.js
run_suite "中断点↔导线轴约束 / 自动连线轴向闸门 / 正交路由归一 / 空白单击兜底（全面审计回归）" verify-interruption-wire-axis.js
run_suite "CAD DWG 导出器几何与过滤规则"              verify-exporter-dom.js
run_suite "统一缩放模型静态契约 (scaleX/scaleY)"       verify-scale-model.js
run_suite "CAD REST 图元字段换算静态契约"              verify-rest-mapping.js
run_suite "网格步长真源 / 缩放回执 / 电缆预置静态契约" verify-gridzoom-contract.js
run_suite "分布式 PLC IO 版面契约（连接点代号贴端口内侧 / 只画一次 / 旧快照归一）" verify-plc-io-layout.js
run_suite "画布接缝契约（ICanvasHost：VM/View 不许再认识 WebView2）" verify-seam-contract.js
run_suite "符号库 JSON 驱动全链路静态契约"                verify-symbollib-contract.js
run_suite "UI/交互静态契约（导线框选命中/弹窗紫标题/线号即改即生效/拐角5向/R9物理件/R10-R12页树）" verify-electrical-ui-contract.js
run_suite "EPLAN 穿越相交自动捕获静态契约 + 求交数学真值" verify-eplan-cross.js
run_suite "工程表格表单 *.f26（注册表/符号定义/C# 目录/落图）静态契约 + 沙箱求值" verify-tableforms-contract.js
run_suite "关联参考引擎（中断点跨页 / 继电器线圈↔触点）静态契约 + 纯算法真值" verify-crossref-contract.js
run_suite "内置演示项目（25 页 PLC 恒压供水 / PLC AI 分页 / 符号无幽灵 / 表单对齐 / 关联参考 / R1 报表数据 / 关闭=归档不可删）" verify-demo-project.js
run_suite "第二个内置演示项目（15 页电机正反转 / 换相拓扑 / 自锁互锁 / ★导线铁律逐边同轴共线 / 双模板播种契约）" verify-demo-project-reversing.js
run_suite "工作区完整性（工程交叉污染防护：磁盘页 Id 唯一/跨工程不共享/内置无外来页 + 归属守卫/去重 choke point/导入加固 + 图纸跨工程剪贴板契约）" verify-workspace-integrity.js
run_suite "画布多选复制/跨图纸粘贴契约（快照剪贴板 / 位号线号按目标页分配 / 右键入口）" verify-clipboard-contract.js
run_suite "工程树左移截断防护（XAML 双保险接线 + 处理器契约 + 复现台在位；根因与复现方法见套件头注释）" verify-tree-scroll-guard.js
run_suite "避障路由器 edge-to-edge 防御（真实 x6 bundle + 抽取真实 router 源码，复现 node.getPosition is not a function）" verify-safe-router.js
run_suite "rounded 连接器防融合守卫（真实 bundle 原版对比，复现接入处 S 弯，修后两拐点全直角）" verify-safe-connector.js
run_suite "走线手柄配置集中化 + 默认调小 + hardReloadFrontend 热更新（真实源码抽取 + location 桩）" verify-wire-handles.js
run_suite "导线标签选中高亮 + 选区大盒 click-through + safe router 性能护栏" verify-wire-label-highlight.js

if [ "$WITH_BROWSER" -eq 1 ]; then
    run_suite "真实浏览器：演示工程导线硬缺陷体检（穿元件/自穿透/共线/方向不符，含PLC AI分页）" probe-wire-clearance.mjs
    run_suite "真实浏览器：端口单击/抖动/拖拽连线与悬空策略" probe-port-click.mjs
    run_suite "真实浏览器：中断点端口磁吸高亮/存盘重开方向几何/导线回勾审计" probe-interruption-magnet.mjs
    run_suite "真实浏览器：拖线满屏红圈/残留高亮清扫/吸附红圈（性能与交互态）" probe-wire-drag-perf.mjs
    run_suite "真实浏览器：导线绕路归因（残留拐点 / 幽灵障碍 / 路由接管）" probe-wire-detour.mjs
    run_suite "真实浏览器：多选元件跨图纸复制/粘贴（快照剪贴板 / 位号线号不撞车 / 同轴铁律）" probe-cross-page-clipboard.mjs
    run_suite "真实浏览器：双击导线插 T 节点（工具待放置态下仍只出 1 个 TNode / 双击连发不多插）" probe-tnode-insert.mjs
    run_suite "真实浏览器：启保停电路通断+双向同步（QF合闸即带电/SB1自锁/SB2停机/UI→PLC写回）" probe-circuit-sync.mjs
    run_suite "真实浏览器：元件可选中率+高亮规则（电流流过才亮/命中矩形/未激活不高亮）" probe-hit-select.mjs
    run_suite "真实浏览器：按钮视觉/边框/文字发光/断开清高亮/统一按钮逻辑" probe-button-ui.mjs
    run_suite "真实浏览器：电源链失电传播+信号着色遵守通断+输出模块按负载点亮" probe-power-chain.mjs
    run_suite "真实浏览器：跨页失电（QF0 在别页分闸）+ 断路器分闸复位运行态" probe-cross-page-gate.mjs
    run_suite "真实浏览器：双击统一弹属性弹窗 + 三核心参数（标识符/连接点代号/功能文本）回写落盘" probe-dblclick-props.mjs
    run_suite "真实浏览器：说明文本居中（像素级量中心/改尺寸仍居中/新建即居中/数值 x/y）" probe-textnote-center.mjs
    run_suite "真实浏览器：电位定义点 EPLAN 6×6 微型斜划（历史图纸原地迁移/吸附点不动/贴线也赋值）" probe-pdp-symbol.mjs
    run_suite "真实浏览器：连接件放在导线上 → 打断并自动连接（T节点/端子/分线器/跳线/拐角/PDP）" probe-inline-attach.mjs
    run_suite "真实浏览器：总入口改用电位连接点后的电位语义/着色/门控全链路" probe-pot-source-swap.mjs
    run_suite "真实浏览器：电源页运行模式通电（总闸默认合闸 / N-PE 回流干线流动 / 端口圆点透明）" probe-live-power-page.mjs
    run_suite "真实浏览器：电源链闭合（QF0 分闸 ⇒ +24V/0V 一并失电，24V 页整页无电）" probe-supply-group-24v.mjs
    run_suite "真实浏览器：PLC 输出=1 时整条通路亮（线圈/FR 反馈触点/中间导线）" probe-plc-output-path.mjs
    run_suite "真实浏览器：PLC 页 IO 语义全链路（DI/DQ 通道位·反馈输入·热继断开·门控恢复）" probe-plc-io-page.mjs
    run_suite "真实浏览器：分布式 PLC IO 版面（连接点代号贴端口内侧 / 文字两两不重叠）" probe-plc-connpoint.mjs
    run_suite "真实浏览器：nodeSelected 载荷必带 posX/posY（防属性弹窗把元件搬回 0,0）" probe-nodeselected-pos.mjs
    run_suite "真实浏览器：元件背景必须透明（灯/电机/端子/触点/导线标签/图框底，白底与暗底各一遍）" probe-bg-transparent.mjs
    run_suite "真实浏览器：文字必须看得见（设备标识符/图框文本 黑白底都可读 + 脏数据自愈）" probe-text-visibility.mjs
    run_suite "真实浏览器：导出 DWG 字色可读（ACI 黑底对比度 / 不落纯蓝 5）+ 元件成块（BLOCK≡INSERT）" probe-cad-export-color.mjs
    run_suite "真实浏览器：节点缩放一致性端到端"        verify-scale-dom.mjs
    run_suite "真实浏览器：中断点4向旋转+端子旋转端到端"  verify-rotate-dom.mjs
    run_suite "真实浏览器：换方向重基准化+连接点无缝端到端" verify-connect-dom.mjs
    run_suite "真实浏览器：端子号避让导线+模块内侧标签+端口显隐" verify-portlabel-dom.mjs
    # 同一套 CDP 运行器，换一个探针页：端口/矩形元件样式规范（网格对齐、透明、线宽、字号、颜色）
    PROBE_SRC=portstyle-probe.html \
        run_suite "真实浏览器：端口样式规范（网格/透明/线宽1/字号3.5/颜色）" verify-portlabel-dom.mjs
    run_suite "真实浏览器：图纸类型强限定+符号库对话框（三类型/拖动/缩放）" verify-sheetkind-dom.mjs
    run_suite "真实浏览器：AI 生成图纸落图与无端子连线" verify-aigen-dom.mjs
    run_suite "真实浏览器：系统图电缆口/格兰头/电缆标记/放置弹窗" verify-syscable-dom.mjs
    # 同一套 CDP 运行器，换一个探针页：导线自由拖动 / 连线选区框 / 电缆定义无边框 /
    # 导线框选精确命中（包围盒空角落不再误选）/ 插入对话框紫标题
    PROBE_SRC=wiredrag-probe.html \
        run_suite "真实浏览器：导线自由拖动+连线无选区框+电缆定义无边框+框选精确命中+插入对话框紫标题" verify-portlabel-dom.mjs
    # 同一套 CDP 运行器，换一个探针页：网格步长一致性 / 启动缩放回执 / 电缆定义命中与拖动 /
    # 系统图双击插 T 节点 / 自动连接按元件推断电缆芯数
    PROBE_SRC=gridzoom-probe.html \
        run_suite "真实浏览器：网格步长+启动缩放+电缆定义命中拖动+系统图T节点+芯数推断" verify-portlabel-dom.mjs
    # 同一套 CDP 运行器，换一个探针页：符号库 JSON 驱动全链路
    # （导入元件 → 清单改写种类/名称/分类/页签 → 图纸强限定 → 2D 机柜布局映射）
    PROBE_SRC=symbollib-probe.html \
        run_suite "真实浏览器：符号库 JSON 驱动（种类/页签/2D映射/热重绘）" verify-portlabel-dom.mjs
    # 同一套 CDP 运行器，换一个探针页：EPLAN 级「穿越相交自动捕获」
    # （电缆定义线自动求交+线色标+自动改规格 / 电位定义点自动配色+锁网格 /
    #   设备连接点双击标号 / 端子排穿越线划线成排生成端子 / 命中区真实可点）
    PROBE_SRC=eplan-probe.html \
        run_suite "真实浏览器：EPLAN 穿越相交自动捕获（电缆定义线/电位点/设备连接点/划线端子）" verify-portlabel-dom.mjs
fi

echo "══════════════════════════════════════════════════════"
if [ "$total_fail" -eq 0 ]; then
    echo "全部 ${total_pass} 个验证套件通过 ✔"
    exit 0
fi
echo "通过 ${total_pass} 个套件，失败 ${total_fail} 个："
for s in "${failed_suites[@]}"; do echo "  ✗ ${s}"; done
exit 1
