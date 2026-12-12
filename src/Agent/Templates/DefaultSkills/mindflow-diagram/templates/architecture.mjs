// 系统构成图模板：分层分区 + 正交调用关系 + 外部集成
export default function ({ Diagram, C }) {
  const d = new Diagram({ title: "系统构成图", width: 1600, height: 960 });

  d.frame(6, 6, 1588, 948);
  d.title("系统构成图");
  d.label(1200, 18, 360, 22, "逻辑架构 · 示例", { fs: 11, align: "right", color: C.faint });

  const rows = [
    { y: 96, h: 120, name: "用户层" },
    { y: 276, h: 120, name: "接入层" },
    { y: 456, h: 130, name: "服务层" },
    { y: 646, h: 120, name: "数据层" },
  ];
  rows.forEach((r) => {
    d.node({ x: 170, y: r.y, w: 1060, h: r.h, fill: "#F7FAFE", stroke: "#E1E8F2", sw: 1, dash: true, z: 0 });
    d.label(24, r.y + (r.h - 30) / 2, 130, 30, r.name, { fs: 16, bold: true, color: "#20344C" });
  });

  d.node({ x: 1240, y: 276, w: 330, h: 300, fill: "#FBFCFE", stroke: "#DCE4EF", sw: 1, dash: true, z: 0 });
  d.label(1240, 282, 330, 22, "外部系统", { fs: 12, bold: true, color: C.faint });

  const browser = d.node({ x: 200, y: 122, w: 280, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "浏览器 / 桌面端", fs: 13 });
  const mobile = d.node({ x: 540, y: 122, w: 280, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "移动 App", fs: 13 });
  const openapi = d.node({ x: 880, y: 122, w: 280, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "开放 API", fs: 13 });

  const gateway = d.node({ x: 250, y: 300, w: 380, h: 70, fill: C.blueFill, stroke: C.blue, sw: 1.4, text: "Web / API 网关", fs: 13, bold: true });
  const auth = d.node({ x: 690, y: 300, w: 380, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "统一鉴权中心", fs: 13 });

  const flowSvc = d.node({ x: 200, y: 486, w: 280, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "流程编排服务", fs: 13 });
  const docSvc = d.node({ x: 540, y: 486, w: 280, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "文档服务", fs: 13 });
  const jobSvc = d.node({ x: 880, y: 486, w: 280, h: 70, fill: C.boxFill, stroke: C.boxStroke, sw: 1, text: "任务调度服务", fs: 13 });

  const pg = d.node({ x: 200, y: 676, w: 280, h: 70, fill: "#F3F7FC", stroke: C.boxStroke, sw: 1, text: "PostgreSQL", fs: 13 });
  const redis = d.node({ x: 540, y: 676, w: 280, h: 70, fill: "#F3F7FC", stroke: C.boxStroke, sw: 1, text: "Redis 缓存", fs: 13 });
  const oss = d.node({ x: 880, y: 676, w: 280, h: 70, fill: "#F3F7FC", stroke: C.boxStroke, sw: 1, text: "对象存储", fs: 13 });

  const idp = d.node({ x: 1260, y: 316, w: 300, h: 70, fill: "#FFFFFF", stroke: "#B7C4D6", sw: 1, text: "统一身份认证", fs: 13 });
  const bus = d.node({ x: 1260, y: 486, w: 300, h: 70, fill: "#FFFFFF", stroke: "#B7C4D6", sw: 1, text: "消息总线", fs: 13 });

  d.link(browser, gateway, { toSide: "t", toFrac: 0.3 });
  d.link(mobile, gateway, { toSide: "t", toFrac: 0.7 });
  d.link(openapi, auth, { toSide: "t", toFrac: 0.5 });

  d.link(gateway, flowSvc, { fromSide: "b", fromFrac: 0.3 });
  d.link(gateway, docSvc, { fromSide: "b", fromFrac: 0.8 });
  d.link(auth, jobSvc);

  d.link(flowSvc, pg);
  d.link(docSvc, redis);
  d.link(jobSvc, oss);

  d.link(auth, idp, { dash: true, color: C.loop });
  d.link(jobSvc, bus, { dash: true, color: C.loop });

  d.legend(200, 792, [
    { kind: "line", label: "业务调用" },
    { kind: "line", label: "外部集成（异步）", color: C.loop, dash: true },
    { kind: "box", label: "逻辑组件", fill: C.boxFill, stroke: C.boxStroke },
  ], { labelW: 220 });

  d.note("分层视图：数据层 → 服务层 → 接入层 → 用户层；虚线为跨系统集成。", 200, 884, 1100);

  return d;
}
