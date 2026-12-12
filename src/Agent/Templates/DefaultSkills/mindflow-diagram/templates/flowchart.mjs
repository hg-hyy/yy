// 流程图模板：起止 / 处理 / 判断 / 单侧回流
export default function ({ Diagram, C }) {
  const d = new Diagram({ title: "需求交付流程", width: 1240, height: 780 });

  d.frame(6, 6, 1228, 764);
  d.title("需求交付流程");

  const start = d.shape("terminator", "开始", 540, 96, { w: 160, h: 46 });
  const p1 = d.shape("process", "收集需求", 535, 200, { w: 170, h: 56 });
  const d1 = d.shape("decision", "需求是否明确？", 525, 306, { w: 190, h: 100 });
  const p2 = d.shape("process", "方案设计", 535, 456, { w: 170, h: 56 });
  const p3 = d.shape("process", "开发实现", 535, 560, { w: 170, h: 56 });
  const end = d.shape("terminator", "发布上线", 540, 676, { w: 160, h: 46 });
  const p4 = d.shape("process", "补充需求", 180, 328, { w: 170, h: 56 });

  d.link(start, p1);
  d.link(p1, d1);
  d.link(d1, p2, { fromSide: "b", toSide: "t" });
  d.link(p2, p3);
  d.link(p3, end);
  d.link(d1, p4, { fromSide: "l", toSide: "r", color: C.amber });
  d.link(p4, p1, { fromSide: "l", toSide: "l", via: [[120, 356], [120, 228]], color: C.amber });

  d.label(630, 428, 36, 18, "是", { fs: 11, align: "left", color: C.green });
  d.label(430, 338, 36, 18, "否", { fs: 11, align: "left", color: C.amber });
  d.label(430, 380, 130, 18, "补充后回到需求收集", { fs: 9.5, align: "left", color: C.faint });

  d.note("判断分支：主线向下，异常分支向左走外侧回环，避免与主线交叉。", 24, 726, 1100);

  return d;
}
