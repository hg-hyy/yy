// 泳道图模板：多角色 · 多阶段 · 编号活动盒
export default function ({ Diagram, C }) {
  const d = new Diagram({ title: "订单交付流程", width: 1600, height: 700 });

  d.frame(6, 6, 1588, 684);
  d.title("订单交付流程");
  d.label(1200, 18, 360, 22, "内部资料 · 示例", { fs: 11, align: "right", color: C.faint });

  const sw = d.swimlane({
    x: 140, y: 96, w: 1430, headerW: 120,
    lanes: [
      { name: "客户", h: 120 },
      { name: "销售", h: 140 },
      { name: "交付", h: 170 },
    ],
    phases: [
      { title: "需求分析", w: 470 },
      { title: "签约准备", w: 460 },
      { title: "交付验收", w: 500 },
    ],
  });

  const a1 = sw.act("001", "提交需求", "客户", 170, 160);
  const a2 = sw.act("002", "需求评审", "销售", 370, 160);
  const a3 = sw.act("003", "确认报价", "客户", 650, 160);
  const a4 = sw.act("004", "合同签订", "销售", 860, 170);
  const a5 = sw.act("005", "项目启动", "交付", 1110, 170);
  const a6 = sw.act("006", "验收交付", "交付", 1320, 180);

  d.reviewTag(a2);
  d.gateTag(a4, "签约", 283);

  d.link(a1, a2);
  d.link(a2, a3);
  d.link(a3, a4, { toFrac: 0.78 });
  d.link(a4, a5);
  d.link(a5, a6);

  d.note("说明：泳道图按角色分行、按阶段分列；活动盒采用“编号 + 标题”两段式，可整组拖动。", 24, 610, 1200);

  return d;
}
