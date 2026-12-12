// 思维导图模板：中心主题 → 一级分支 → 二级主题（自动布局）
export default function ({ Diagram }) {
  const d = new Diagram({
    title: "交付能力地图",
    mode: "mind",
    mindLayout: "mindmap",
    mindEdgeType: "curve",
    autoSize: true,
  });

  d.mindmap({
    root: "交付能力",
    branches: [
      { text: "需求与规划", children: [{ text: "市场洞察" }, { text: "需求池" }, { text: "版本路线图" }] },
      { text: "研发与测试", children: [{ text: "架构设计" }, { text: "持续集成" }, { text: "自动化测试" }] },
      { text: "交付与运维", children: [{ text: "发布流水线" }, { text: "监控告警" }, { text: "故障复盘" }] },
      { text: "组织与流程", children: [{ text: "角色职责" }, { text: "评审机制" }, { text: "度量体系" }] },
      { text: "生态与集成", children: [{ text: "开放 API" }, { text: "插件市场" }, { text: "合作方接入" }] },
    ],
  });

  return d;
}
