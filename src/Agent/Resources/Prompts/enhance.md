## 测试目标
{{TEST_GOAL}}

## 完整录制代码
{{RAW_CODE}}

## 录制步骤摘要
{{STEP_SUMMARY}}

## 页面关键元素
{{HTML_DIGEST}}

## 系统架构
{{SYSTEM_ARCH}}

## 可用工具
switch_to_iframe(index),
switch_to_main_frame,
click_by_text(text,tag), 
click(selector), 
force_click(selector),
js_click(selector,text), 
type(selector,text),
wait_for_selector(selector,state), 
wait_for_modal(title),
wait_for_load_state(state), 
get_text(selector),
evaluate(expression), 
screenshot(path),
assert(selector,
type,expected), 
navigate(url),
hover(selector), 
select_option(selector,value,label)

## 优化要求
1. 严格根据录制步骤生成，不要删除步骤
2. 严格根据录制步骤生成，不要凭空添加步骤
3. 根据【系统架构】在合适位置插入 switch_to_iframe / switch_to_main_frame
4. 弹窗操作前插入 wait_for_modal
5. 关键操作后插入 wait_for_load_state state=networkidle
6. 末尾添加 assert 验证结果
7. 截图保存关键状态
8. comment 字段用中文描述目的
9. 多个 .el-input__inner，必须用 placeholder 区分
10. type正确写法：
  type selector="placeholder:请输入登录名" text="admin"
  type selector="placeholder:请输入密码"  text="password123"
  type selector="input[type=password]"    text="password123"

## 返回格式
严格返回 JSON 数组，不要有任何其他文字：
[{"tool":"工具名","args":{"参数名":"参数值"},"comment":"中文说明"}]