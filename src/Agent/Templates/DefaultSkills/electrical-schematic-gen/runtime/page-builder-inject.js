// ============================================================
// 共享模块：页面构建器（注入前端）+ 通用页面模型
//
//   由 build-demo-project.mjs 抽出，供以下脚本共用：
//     · build-demo-project.mjs  —— 内置演示工程（固定蓝图）
//     · gen-electrical-dwg.mjs  —— 通用流程（任意 spec → DWG）
//
//   spec 页面格式（gen-electrical-dwg.mjs 的输入）：
//     {
//       id, title, pageDesc, pageIndex, sheetKind, frame, tableForm, formAttrs,
//       nodes: [ { id, type, x, y, label, attributes, attrs, width, height } ],
//       edges: [ { from, fromPort, to, toPort, wireNumber,
//                  vertices: [[x,y],...] | "auto" | null, potential,
//                  spec, usage } ],
//     }
//   ★ 符号 type 必须是 SYMBOL_DEFS 已定义的键；尺寸/端口由前端真源补齐。
//   ★ spec/usage（2026-10-18 新增）：**系统电缆连接图（sheetKind=system）每根电缆
//     必须声明** —— 蓝图只给 wireNumber 时图面只有线号码（"W26"），没有电缆标识；
//     给了 spec/usage 后 5b 会走 setEdgeCableSpec 挂完整标识
//     「W26: 2*2*1.5mm² (电磁阀/报警信号)」。spec 取产品预设清单写法
//     （`5*10mm² (AC380V主电源)`…，可把用途并进括号里），usage 可再单填。
//     与双击电缆 → 电缆定义编辑器 走同一条管道（setEdgeCableSpec → paintCableDefinition）。
// ============================================================

export const INJECT_BUILDER = `
window.__demoBuildPage = function (spec) {
  var out = { ok: false, errors: [] };
  try {
    // 1. 复位画布
    window.loadDiagram(JSON.stringify({ cells: [] }));

    // 2. 组装最小 cell 集（尺寸从 SYMBOL_DEFS 取真源；markup/attrs/ports 交给 loadDiagram 水合）
    var cells = [];
    (spec.nodes || []).forEach(function (d, i) {
      var def = window.SYMBOL_DEFS[d.type];
      if (!def) { out.errors.push("未知符号: " + d.type); return; }
      var cell = {
        shape: "electrical-symbol",
        id: d.id || ("n" + (i + 1)),
        position: { x: d.x, y: d.y },
        size: { width: d.width || def.width, height: d.height || def.height },
        zIndex: 100,
        data: (function () {
          var dd = { symbolType: d.type, label: d.label || d.type };
          if (d.attributes) dd.attributes = d.attributes;
          // ★ 蓝图声明的方向（dir）必须落进 data.direction（2026-10-18 修）：
          //   loadDiagram 水合会按 data.direction 直接把几何/端口摆成该方向
          //   （浏览器实测：bottom 的 portBase/arrow/stem 与方向表逐点一致）。
          //   早年这里丢掉了 dir，2a 只能靠"从 def 默认方向旋转过去"实现声明方向，
          //   而 rotateInterruptionPoint 旋转时会跑 dropOffAxisInterruptionWires
          //   清越轴导线 —— 恒压供水 PLC 总览页两条 L 形进线（L1/N，IP 在左上、
          //   CPU 在右下）就是这样被误杀的（提交产物 5 条边 → 重建只剩 3 条）。
          //   落进 data 后 2a 看到"方向已匹配"直接跳过旋转，清线副作用不复发生。
          //   ★ 仅 InterruptionPoint：TNode/Corner/Terminal 的旋转路径在各演示里
          //     验证充分（无丢线），且水合方向几何未经全量回归，不盲目扩大范围。
          //   ★ 2026-10-26 修：所有带 dir 的方向类节点（TNode/Corner/InterruptionPoint）
          //     都必须落 data.direction —— 只落 InterruptionPoint 会让 TNode/Corner 被 2a
          //     误转一次（undefined ≠ 目标 dir）+ rebase 漂移节点位置（实测 w 边三点全重合）。
          if (d.dir) dd.direction = d.dir;
          // ★ 蓝图可直接声明引擎级 data 字段（如 Cable_Definition_Line 的
          //   cableCoreCount / cableSpecLocked），供 report-engine 与前端水合读取
          if (d.data) Object.assign(dd, d.data);
          return dd;
        })()
      };
      // ★ 部分属性覆盖：loadDiagram 会按 selector 与 SYMBOL_DEFS 的默认 attrs 深合并
      if (d.attrs) cell.attrs = d.attrs;
      cells.push(cell);
    });
    // ★ 2026-10-24 方案B：蓝图电缆不再拼成 cell 交给 loadDiagram 建，
    //   改为「格兰头生成后逐条走 window.connectCableBetween」——端口/标识与交互式自动连接同一套规则。
    //   （原因：loadDiagram 一次建完节点+边，建边时格兰头还不存在 ⇒ 只能连固定口）
    var edgeSpecs = [];
    (spec.edges || []).forEach(function (e, i) {
      if (!e.from || !e.to) return;
      edgeSpecs.push({
        idx: i,
        from: e.from, to: e.to,
        fromPort: e.fromPort, toPort: e.toPort,
        noCableLabel: !!e.noCableLabel,
        wireNumber: e.wireNumber || "",
        spec: e.spec || "", usage: e.usage || "",
        vertices: (e.vertices === "auto") ? "auto" : (Array.isArray(e.vertices) ? e.vertices : null),
        potential: e.potential || ""
      });
    });

    window.loadDiagram(JSON.stringify({ cells: cells }));

    // 2a. ★ 方向施加：把 spec 里声明的 dir 通过产品自己的 rotate 函数转到位
    var ROT = {
      TNode: window.rotateTNode,
      Corner: window.rotateCorner,
      InterruptionPoint: window.rotateInterruptionPoint,
      Terminal: window.rotateTerminal
    };
    var DEF_DIR = { TNode: "bottom", Corner: "topLeft", InterruptionPoint: "right", Terminal: "vertical" };
    (spec.nodes || []).forEach(function (d) {
      if (!d.dir) return;
      var cell = graph.getCellById(d.id);
      if (!cell) return;
      var fn = ROT[d.type];
      if (typeof fn !== "function") { out.errors.push("无方向控制器: " + d.type); return; }
      for (var k = 0; k < 4; k++) {
        var cur = (cell.getData() || {}).direction || DEF_DIR[d.type];
        if (cur === d.dir) break;
        fn(cell);
      }
      var fin = (cell.getData() || {}).direction || DEF_DIR[d.type];
      if (fin !== d.dir) out.errors.push("方向设置失败: " + d.id + " 期望 " + d.dir + " 实得 " + fin);
    });

    // 2b. 中断点：清掉 SYMBOL_DEFS 里默认的跨页参考文字（def 默认是 "/05.1"），
    //     真实参考稍后由「关联参考引擎」统一计算写回。
    graph.getNodes().forEach(function (node) {
      var d = node.getData ? (node.getData() || {}) : (node.data || {});
      if (d.symbolType !== "InterruptionPoint") return;
      try { node.setAttrByPath("ref/text", ""); } catch (err) { }
    });


    // 2d. ★ 格兰头（电缆进线口）：按蓝图声明生成 ——
    //     cabinetType（箱型键，自动改名+套用预设）优先，其次 glands:{top,bottom,left,right}。
    //     必须放在 loadDiagram 之后（端口是动态添加的），与产品内 AddGlandPortCommand 同一套前端算法。
    (spec.nodes || []).forEach(function (d) {
      if (!d.id) return;
      var cell = graph.getCellById(d.id);
      if (!cell) return;
      try {
        if (d.cabinetType && typeof window.applyCabinetTypeToCell === "function") {
          var r = window.applyCabinetTypeToCell(d.id, d.cabinetType);
          if (!r || !r.ok) out.errors.push("箱型预设失败: " + d.id);
        } else if (d.glands && typeof window.applyGlandPreset === "function") {
          window.applyGlandPreset(d.id, d.glands);
        }
      } catch (err) {
        out.errors.push("格兰头生成失败: " + d.id + ": " + (err && err.message ? err.message : err));
      }
    });

    // 2e. ★ 电缆建边（2026-10-24 修订版：按蓝图端口直接建边）
    //   不用 connectCableBetween（它自带 nearestFreePortPair 挑口 + manhattan router，
    //   实测会把箱侧端点换到远处导致长线 zigzag：473 vs 174）。这里：
    //     · 端口严格用蓝图声明的 fromPort/toPort（同轴 ⇒ 直线，len = manh，不触发绕路铁律）；
    //     · router/connector 用 normal，拐点由蓝图 vertices 或 2c 的 auto 锁定；
    //     · 电缆标识/规格仍由后续 5b/5c 与 connectCableBetween 之外的原链路补齐。
    (edgeSpecs || []).forEach(function (es) {
      try {
        var verts = (es.vertices && es.vertices !== "auto")
          ? es.vertices.map(function (pt) { return { x: pt[0], y: pt[1] }; })
          : [];
        var edge = graph.addEdge({
          id: "w" + (es.idx + 1),
          source: { cell: es.from, port: String(es.fromPort) },
          target: { cell: es.to, port: String(es.toPort) },
          vertices: verts,
          router: { name: "normal" },
          connector: { name: "normal" },
          zIndex: 10,
          attrs: { line: { stroke: "#38BDF8", strokeWidth: 0.5, targetMarker: null, sourceMarker: null } },
          data: { wireNumber: es.wireNumber, isCable: true },
        });
        // 电缆标识：蓝图没给规格时按两端元件推断（与交互式 connectCableBetween 同一套 inferCableForNodes）
        try {
          var na = graph.getCellById(es.from), nb = graph.getCellById(es.to);
          var inf = (typeof window.inferCableForNodes === "function") ? window.inferCableForNodes(na, nb) : null;
          // ★ noCableLabel：显式不挂电缆标识（主回路三相并行 9 段若都挂标识会堆成一团）
          var noLabel = !!es.noCableLabel;
          var spec = noLabel ? "" : (es.spec || (inf && inf.spec) || "");
          var usage = noLabel ? "" : (es.usage || (inf && inf.usage) || "");
          edge.setData(Object.assign({}, edge.getData() || {}, {
            cableSpec: spec, cableUsage: usage, isIndustrialCable: true
          }));
          if (!noLabel && typeof window.setEdgeCableSpec === "function") window.setEdgeCableSpec(edge.id, es.wireNumber, spec, usage);
        } catch (e2) { }
      } catch (err) {
        out.errors.push("电缆 w" + (es.idx + 1) + " 异常: " + (err && err.message));
      }
    });

    // 2c. ★★ 显式拐点导线的「走线锁定」。
    //   loadDiagram 内部会把全图导线归一成全局 manhattan 模式（7.bridge.js 的
    //   applyWireRoutingToAll），蓝图声明的拐点会在那一步被降级成"参考点"。
    //   这里在载入之后把蓝图声明的拐点重新钉回去（router=normal + manualRouting），
    //   保证「不共线 / 不穿元件」的走线在任何时候渲染都一致。
    (spec.edges || []).forEach(function (e, i) {
        if (!e.vertices) return;
        var edge = graph.getCellById("w" + (i + 1));
        if (!edge || !edge.isEdge || !edge.isEdge()) return;
        var verts = e.vertices;
        // "auto" → 按两端端口真实坐标算一个正交折点：
        //   同轴（同 x 或同 y）→ 取中点（视觉仍是直线，只是让这根线进入"锁定走线"）；
        //   异轴 → 取 L 折点（先水平后垂直）。默认 L 方向对演示工程里的阶梯走线都成立。
        if (verts === "auto") {
            try {
                var sp = edge.getSourcePoint(), tp = edge.getTargetPoint();
                if (!sp || !tp) { out.errors.push("自动走线取端点失败 w" + (i + 1)); return; }
                if (Math.abs(sp.x - tp.x) < 0.5 || Math.abs(sp.y - tp.y) < 0.5) {
                    verts = [[(sp.x + tp.x) / 2, (sp.y + tp.y) / 2]];
                } else {
                    verts = [[tp.x, sp.y]];
                }
            } catch (err) { out.errors.push("自动走线失败 w" + (i + 1) + ": " + err.message); return; }
        }
        if (!Array.isArray(verts) || !verts.length) return;
        try {
            edge.setVertices(verts.map(function (p) { return { x: p[0], y: p[1] }; }));
            edge.setRouter({ name: "normal" });
            if (typeof edge.setConnector === "function") edge.setConnector({ name: "normal" });
            edge.setData(Object.assign({}, edge.getData() || {}, { manualRouting: true }));
        } catch (err) { out.errors.push("走线锁定失败 w" + (i + 1) + ": " + err.message); }
    });

    // 3. 图框（标题栏自动填项目名 / 图名 / 设计者 / 日期）
    if (spec.frame) {
      window.insertStandardA3Border({
        title: spec.frame.title || spec.title,
        description: spec.frame.description || spec.pageDesc || "",
        author: spec.author,
        company: spec.company,
        createTime: spec.created,
      });
      // 3a. ★ 标题栏其余栏目（图号 / 项目号 / 页码）—— 否则留模板默认值（FD-YQXT-08 / PRJ-2026）
      try {
        window.updateSheetTitleBlock({
          valDocNo: spec.frame.docNo || "",
          valProjNo: spec.projectNo || "",
          valPageCur: "第 " + (spec.pageIndex || 1) + " 页",
          valPageTotal: "共 " + (spec.pageCount || 1) + " 页",
        });
      } catch (err) { out.errors.push("标题栏字段写入失败: " + err.message); }
    }

    // 3b. ★ 端子：把 data.attributes 的「端子排 / 功能」同步到图面文字槽位。
    //     画布上单独放置的端子不会走「端子排生成器」那条刷新链路，
    //     不同步的话 funcTag 会一直是 SYMBOL_DEFS 的模板默认值（"dddddd"）。
    graph.getNodes().forEach(function (node) {
      var dd = node.getData ? (node.getData() || {}) : (node.data || {});
      if (dd.symbolType !== "Terminal") return;
      var at = dd.attributes || {};
      var strip = at["端子排"] || dd.strip;
      var func = at["功能"] || dd.functionText;
      try {
        if (strip) node.setAttrByPath("stripTag/text", String(strip));
        if (func) node.setAttrByPath("funcTag/text", String(func));
      } catch (err) { /* 无对应槽位则跳过 */ }
    });

    // 4. 工程表单（一页一表单）
    if (spec.tableForm) {
      var id = window.insertTableForm(spec.tableForm);
      if (!id) out.errors.push("表单落图失败: " + spec.tableForm);
      else {
        try {
          if (spec.macros && window.setTableMacroContext) window.setTableMacroContext(spec.macros);
          // ★ R1：报表引擎（tools/report-engine.mjs）逐页下发的行数据，与占位符宏在
          //   同一次「更新报表」里落定 —— 传 null 时回落到全局缓存 window.TABLE_FORM_DATA。
          if (window.updateTableForms) {
            var up = window.updateTableForms({ tables: spec.reportTables || null });
            out.formMacroChanged = (up || {}).changed || 0;
          }
        } catch (err) { out.errors.push("表单宏替换失败: " + err.message); }
        if (spec.formAttrs) {
          var fn = window.graph.getCellById(id);
          if (!fn) out.errors.push("表单节点取不回: " + id);
          else Object.keys(spec.formAttrs).forEach(function (sel) {
            try { fn.setAttrByPath(sel + "/text", spec.formAttrs[sel]); }
            catch (err) { out.errors.push("表单字段 " + sel + " 写入失败: " + err.message); }
          });
        }
      }
    }

    // 5a. 规格行
    if (typeof formatSpecSummary === "function") {
      graph.getNodes().forEach(function (node) {
        var d = node.getData ? (node.getData() || {}) : (node.data || {});
        if (!d.attributes) return;
        var txt = formatSpecSummary(d.attributes);
        if (!txt) return;
        try { if (node.getAttrByPath("spec/text") !== undefined) node.setAttrByPath("spec/text", txt); } catch (err) { }
      });
    }

    // 5b. 补线号标签 / 系统页挂完整电缆标识
    //   · 原理图：applyWireLabel（线号码）
    //   · 系统电缆连接图：蓝图给了 spec/usage → setEdgeCableSpec 挂完整电缆标识
    //     「W26: 2*2*1.5mm² (电磁阀/报警信号)」（与双击电缆→电缆定义编辑器同管道）；
    //     没给则退回线号码（审图/校验会报"系统页电缆缺标识"）。
    if (spec.edges && spec.edges.length) {
      var edges = graph.getEdges();
      var systemSheet = (spec.sheetKind || window.CURRENT_SHEET_KIND || "schematic") === "system";
      edges.forEach(function (edge, i) {
        var num = (spec.edges[i] && spec.edges[i].wireNumber) || ("A" + (100 + i + 1));
        var ed = edge.getData ? (edge.getData() || {}) : {};
        if (systemSheet && (ed.cableSpec || ed.cableUsage)
            && typeof window.setEdgeCableSpec === "function") {
          try {
            window.setEdgeCableSpec(edge.id, num, ed.cableSpec || "", ed.cableUsage || "");
            return;
          } catch (err) { out.errors.push("电缆标识挂载失败 w" + (i + 1) + ": " + err.message); }
        }
        if (typeof window.applyWireLabel === "function") window.applyWireLabel(edge, num);
        else if (typeof wireLabel === "function") edge.setLabels(wireLabel(num));
      });

      // ★ 铁律⑪执行器（2026-10-26）：原理图导线只保留线号 ——
      //   任何环节写进 data 的 cableSpec/cableUsage 都在这里清掉，
      //   否则导线被当"电缆标记"渲染（用户报障"原理图使用的是电缆标记"）。
      if (!systemSheet) {
        edges.forEach(function (edge) {
          var d = edge.getData ? (edge.getData() || {}) : {};
          if (d.cableSpec || d.cableUsage || d.isIndustrialCable || d.noCableLabel) {
            delete d.cableSpec; delete d.cableUsage; delete d.isIndustrialCable; delete d.noCableLabel;
            try { edge.setData(d); } catch (err) { }
          }
        });
      }
    }

    // 5c. ★ 电缆定义线：① 先把 data.attributes 的（标识符 / 规格 / 电压 / 功能文本）同步到铭牌；
    //     ② 再按真实几何重算穿越交点（线色标 + 规格回写）。
    //     ★ R1：不做 ① 的话铭牌会一直停在 SYMBOL_DEFS 的默认 "-W1"，而报表引擎读的是
    //       模型里的 -W2 / -W3 —— 图面与报表对不上（同一根电缆两个名字）。
    try {
      graph.getNodes().forEach(function (node) {
        var dd = node.getData ? (node.getData() || {}) : (node.data || {});
        if (dd.symbolType !== "Cable_Definition_Line") return;
        if (typeof window.syncCableDefNameplate === "function") window.syncCableDefNameplate(node, dd.attributes || {});
      });
      if (typeof window.refreshAllCableDefinitionLines === "function") window.refreshAllCableDefinitionLines();
    } catch (err) { out.errors.push("电缆定义求交失败: " + err.message); }

    // 5d. ★ 电位定义点：把蓝图声明的（电位名 / 电压等级 / 导线截面 / 导线颜色）
    //     真正写回图元 —— updatePotentialPoint 会同步 ring/stem 描边色 +
    //     potName/voltageSpec 文本，并落 data.potentialName（供 5e 的电位播种使用）。
    //     不调用的话 PDP 永远停在 SYMBOL_DEFS 的默认态：描边 #38BDF8、
    //     文本 "+24V / DC24V 1.5mm²"（整页 5 个电位定义点全长得一模一样）。
    graph.getNodes().forEach(function (node) {
      var dd = node.getData ? (node.getData() || {}) : (node.data || {});
      if (dd.symbolType !== "Potential_Definition_Point") return;
      var at = dd.attributes || {};
      try {
        window.updatePotentialPoint(node.id,
          at["电位名称"] || dd.potentialName,
          at["电压等级"] || dd.voltage,
          at["导线截面"] || dd.crossSection,
          at["导线颜色"] || dd.wireColor);
      } catch (err) { out.errors.push("电位定义点写入失败 " + node.id + ": " + err.message); }
    });

    // 5e. 电位配色（L1 黄 / L2 绿 / L3 红 / N 黑 / PE 黄绿虚线 / +24V 红 / 0V 青）
    try { if (typeof window.applyPotentialColors === "function") window.applyPotentialColors(true); } catch (err) { }

    // 6. 自适应居中 + 导出
    window.zoomToFitAndSync({ padding: 40, maxScale: 1.2 });
    out.json = window.exportDiagramSync();
    out.nodes = graph.getNodes().length;
    out.edges = graph.getEdges().length;
    out.ok = true;
  } catch (err) {
    out.errors.push(String(err && err.message || err));
  }
  return out;
};
`;

export const INJECT_AUDIT = `
window.__demoAuditPage = function (json) {
  var out = { nodes: 0, edges: 0, outside: 0, dangling: 0, titleBlockHit: 0, errors: [] };
  try {
    window.loadDiagram(json);
    var nodes = graph.getNodes();
    var edges = graph.getEdges();
    out.nodes = nodes.length;
    out.edges = edges.length;
    if (!nodes.length) out.errors.push("画布为空");

    var portIndex = {};
    nodes.forEach(function (nd) {
      var ids = {};
      (nd.getPorts ? nd.getPorts() : []).forEach(function (p) { ids[String(p.id)] = true; });
      portIndex[nd.id] = ids;
      var st = (nd.getData ? nd.getData() : nd.data || {}).symbolType;
      if (st && !window.SYMBOL_DEFS[st]) out.errors.push("未知符号 " + st);
    });

    edges.forEach(function (e) {
      [["getSource", "source"], ["getTarget", "target"]].forEach(function (pair) {
        var term = e[pair[0]] ? e[pair[0]]() : null;
        if (!term || !term.cell) return;
        if (!graph.getCellById(term.cell)) { out.dangling++; out.errors.push("连线指向已删除节点: " + e.id + " → " + term.cell); return; }
        if (term.port && portIndex[term.cell] && !portIndex[term.cell][String(term.port)]) {
          out.dangling++;
          out.errors.push("端口不存在: " + ((graph.getCellById(term.cell).getData() || {}).symbolType) + "." + term.port);
        }
      });
    });

    var frame = nodes.filter(function (nd) { return (nd.getData ? nd.getData() : nd.data || {}).isFrame; })[0];
    if (frame) {
      var fb = frame.getBBox();
      var titleBandTop = fb.y + fb.height - 100;
      nodes.forEach(function (nd) {
        if (nd.id === frame.id) return;
        var dd = (nd.getData ? nd.getData() : nd.data) || {};
        if (dd.isFrame) return;
        // 背景板件（底板/导轨/线槽）与图框同尺寸，天然覆盖整页，不参与越界判定
        if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(nd)) return;
        var b = nd.getBBox();
        if (b.x < fb.x - 1 || b.y < fb.y - 1 || (b.x + b.width) > (fb.x + fb.width) + 1 || (b.y + b.height) > (fb.y + fb.height) + 1) {
          out.outside++;
          out.errors.push("越界: " + (dd.symbolType || nd.id));
        }
        if (b.y + b.height > titleBandTop) {
          out.titleBlockHit++;
          out.errors.push("压标题栏: " + (dd.symbolType || nd.id));
        }
      });
      edges.forEach(function (e) {
        var sp = e.getSourcePoint ? e.getSourcePoint() : null;
        var tp = e.getTargetPoint ? e.getTargetPoint() : null;
        var pts = [sp, tp].concat((e.getVertices && e.getVertices()) || []);
        pts.forEach(function (p) { if (p && p.y > titleBandTop) { out.titleBlockHit++; } });
        if (pts.some(function (p) { return p && p.y > titleBandTop; })) out.errors.push("导线压标题栏");
      });
    }
  } catch (err) {
    out.errors.push(String(err && err.message || err));
  }
  return out;
};
`;

// 通用别名：不依赖 __demo* 旧名的调用方（gen-electrical-dwg.mjs）用这两个
export const INJECT_ALIASES = `
window.buildPageFromSpec = window.__demoBuildPage;
window.auditPageJson = window.__demoAuditPage;
`;

// ── 页面上下文默认值 ────────────────────────────────────────────
export const DEFAULT_PAGE_CTX = {
    author: "AI 生成", company: "", created: "",
    projectNo: "", pageCount: 1, macros: {},
};

/** 页面 DSL → 前端 __demoBuildPage 接受的 spec（nodes/edges 混合数组自动分流） */
export function toPageSpec(p, ctxOverride) {
    const ctx = Object.assign({}, DEFAULT_PAGE_CTX, ctxOverride || {});
    const raw = [...(p.nodes || []), ...(p.edges || [])];
    const nodes = raw.filter((x) => x && !x.from);
    const edges = raw.filter((x) => x && x.from);
    const macros = Object.assign({}, ctx.macros, {
        PAGE_INDEX: String(p.pageIndex || 1),
        PAGE_NAME: p.title,
        PAGE_TYPE: p.pageType || "",
        HIGH_LEVEL: "=" + (p.higher || "GP"),
        LOCATION: "+" + (p.location || "GPDB"),
        DOC_TYPE: "&" + (p.docType || "EFS1"),
        FORM_NAME: p.tableForm || "",
    }, p.__reportMacros || {});
    return {
        id: p.id, title: p.title, pageDesc: p.pageDesc,
        // ★ sheetKind 必须进 spec：__demoBuildPage 的 5b 据此分派"系统页挂电缆标识 /
        // 原理图补线号码"，loadDiagram 水合也按它判系统图口径（2026-10-18）。
        sheetKind: p.sheetKind || "schematic",
        author: ctx.author, company: ctx.company, created: ctx.created,
        projectNo: ctx.projectNo,
        pageIndex: p.pageIndex || 1,
        pageCount: ctx.pageCount,
        frame: p.frame || null, tableForm: p.tableForm || null,
        formAttrs: p.formAttrs || null,
        reportTables: p.__reportTables || null,
        macros,
        nodes, edges,
    };
}

const REF_MAX_EDGE = 1024;
export function writeRefAlignedNode(cell, selector, ref, posX) {
    if (!cell) return;
    if (!cell.attrs || typeof cell.attrs !== "object") cell.attrs = {};
    const text = String(ref || "").replace(/\s+/g, " ").trim();
    let at = cell.attrs[selector];
    at = (at != null && typeof at === "object") ? Object.assign({}, at, { text }) : { text };
    const est = text.length * 2.1;
    const rightRoom = REF_MAX_EDGE - ((posX || 0) + 12);
    if (est > rightRoom) { at.textAnchor = "end"; at.x = -12; }
    cell.attrs[selector] = at;
}

export function applyCrossRefsToPageJson(json, refs) {
    let doc;
    try { doc = JSON.parse(json); } catch { return json; }
    if (!doc || !Array.isArray(doc.cells)) return json;
    let changed = false;
    for (const cell of doc.cells) {
        if (!cell || !cell.id) continue;
        const info = refs[cell.id];
        if (!info || !info.ref) continue;
        const sel = info.kind === "interruption" ? "ref" : "xref";
        const posX = (cell.position && cell.position.x) || 0;
        const before = JSON.stringify(cell.attrs && cell.attrs[sel]);
        writeRefAlignedNode(cell, sel, info.ref, posX);
        if (before !== JSON.stringify(cell.attrs[sel])) changed = true;
    }
    return changed ? JSON.stringify(doc) : json;
}

// 与前端 ELECTRICAL_TABLE_FORMS 对齐（仅用于回填文件名展示）
export const TABLE_FORM_FILES = {
    Table_Cover: "F26_001.f26",
    Table_MaterialSpec: "F26_006.f26",
    Table_DrawingDirectory: "F06_001.f26",
    Table_StructureOverview: "F24_001.f26",
    Table_PartSummary: "F02_001.f26",
    Table_CableOverview: "F10_003.f26",
    Table_CableDiagram: "F09_002.f26",
    Table_TerminalStripOverview: "F14_001.f26",
    Table_TerminalDiagram: "F13_001.f26",
};

// 与 C# ProjectStructureManager 默认值一致（= / + / & 三套结构标识符）
export function defaultStructureManager() {
    const mk = (arr) => arr.map(([Code, Description]) => ({ Code, Description, IsValid: true }));
    return {
        HigherLevelFunctions: mk([
            ["GP", "公用电源380V"], ["UP", "仪表电源220V"], ["SYS", "主控系统"],
        ]),
        MountingLocations: mk([
            ["GPDB", "公用电源配电箱"], ["UPDB", "仪表电源配电箱"], ["ACB", "恒压供水控制柜"],
            ["PUMP", "泵房现场"], ["FIELD", "现场仪表区"], ["AP1", "现场操作柱"],
        ]),
        DocumentTypes: mk([
            ["Cover", "封面"], ["Contents", "目录"], ["Topology", "拓扑"], ["Plate", "布局"],
            ["Structure", "结构"], ["BOM", "物料清单"], ["Terminals", "端子"], ["Cables", "电缆"],
            ["EFA1", "PLC总览"], ["EFS1", "原理图"], ["ETH", "网络"],
        ]),
    };
}
