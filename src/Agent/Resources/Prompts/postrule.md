{
  "rules": [
    {
      "name": "auto_switch_iframe_before_content",
      "desc": "帧上下文校正：按录制证据补 switch_to_iframe（归一化稳定选择器），AI 冗余切换去重；无证据不插（回放侧自动兜底）",
      "enabled": true,
      "triggerTools": ["click_by_text","type","wait_for_modal","assert","get_text"],
      "insertBefore": {"tool":"switch_to_iframe","args":{"index":"0"},"comment":"进入内容区 iframe（仅录制证据缺失选择器时的兜底形态）"}
    },
    {
      "name": "auto_switch_main_before_menu",
      "desc": "点击菜单前自动补 switch_to_main_frame",
      "enabled": true,
      "menuTexts": ["系统概览","数据查询","采集配置","发布配置","报警管理","日志管理","设备管理","运行配置","系统管理","个人中心","配置中心","超级管理员"],
      "insertBefore": {"tool":"switch_to_main_frame","args":{},"comment":"退出 iframe（自动补全）"}
    },
    {
      "name": "auto_wait_modal_after_new",
      "desc": "点击新建/编辑后自动补 wait_for_modal",
      "enabled": true,
      "triggerTexts": ["新建","编辑","添加","创建","查看","详情"],
      "insertAfter": {"tool":"wait_for_modal","args":{},"comment":"等待弹窗加载（自动补全）"}
    },
    {
      "name": "auto_screenshot_at_end",
      "desc": "末尾自动追加截图",
      "enabled": true
    }
  ]
}