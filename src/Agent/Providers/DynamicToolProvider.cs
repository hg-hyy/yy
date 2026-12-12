using Agent.Interfaces;
using Core.Interfaces;
using Core.Models;
using Microsoft.Extensions.AI;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Text;

namespace Agent.Providers;

public static class DynamicToolProvider
{

    public static IEnumerable<AIFunction> GetPlaywrightFunctions(IPlaywrightTools playwrightTools)
    {
        var methods = playwrightTools.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            // 只有标记了 [Description] 的方法才会被导出为 AI 工具
            .Where(m => m.GetCustomAttribute<DescriptionAttribute>() != null);

        foreach (var method in methods)
        {
            // AIFunctionFactory 会自动解析方法名、描述、参数描述并生成 AI 工具定义
            yield return AIFunctionFactory.Create(method, playwrightTools);
        }
    }


    // --- 1. 将 Playwright 实例映射为 AIFunction ---
    /*    public static IEnumerable<AIFunction>GetPlaywrightFunctions(PlaywrightTools playwright)
        {

            //快速导航：替代传统的逐级点击
           yield return AIFunctionFactory.Create(
               playwright.QuickNavigate,
               "quick_navigate",
               "【快速导航】跳转到指定菜单，自动完成 Iframe 切换焦点。");

            // 页面导航
            yield return AIFunctionFactory.Create(
                playwright.NavigateAsync,
                "navigate",
                "导航到指定URL");

            // 点击
            yield return AIFunctionFactory.Create(
                playwright.SmartClick,
                "click",
                "点击页面元素");

            // 强制点击
            yield return AIFunctionFactory.Create(
                playwright.ForceClick,
                "force_click",
                "强制点击元素，忽略可见性和遮挡");

            // JS点击
            yield return AIFunctionFactory.Create(
                playwright.JsClick,
                "js_click",
                "通过 JavaScript 触发点击事件,禁止点击导出按钮");

            // 文本点击
            yield return AIFunctionFactory.Create(
                playwright.ClickByText,
                "click_by_text",
                "通过文本点击按钮或链接,禁止点击导出按钮");

            yield return AIFunctionFactory.Create(
                playwright.ExportFile,
                "export_file",
                "专门用于处理页面上的下载或导出按钮");

            // 输入
            yield return AIFunctionFactory.Create(
                playwright.SmartType,
                "type",
                "向输入框输入文本");

            // 等待元素
            yield return AIFunctionFactory.Create(
                playwright.SmartWaitForSelector,
                "wait_for_selector",
                "等待元素出现");

            // 等待页面加载
            yield return AIFunctionFactory.Create(
                playwright.SmartWaitForLoadState,
                "wait_for_load_state",
                "等待页面加载状态");

            // 获取文本
            yield return AIFunctionFactory.Create(
                playwright.SmartGetText,
                "get_text",
                "获取元素文本");

            // 下拉选择
            yield return AIFunctionFactory.Create(
                playwright.SmartSelectOption,
                "select_option",
                "选择下拉框选项");

            // 滚动到元素
            yield return AIFunctionFactory.Create(
                playwright.SmartScrollIntoView,
                "scroll_into_view",
                "滚动元素到可视区域");

            // 执行JS
            yield return AIFunctionFactory.Create(
                playwright.SmartEvaluate,
                "evaluate",
                "执行 JavaScript 表达式");

            // 截图
            yield return AIFunctionFactory.Create(
                playwright.SmartScreenshot,
                "screenshot",
                "页面截图");

            // 上传文件
            yield return AIFunctionFactory.Create(
                playwright.SmartSetInputFiles,
                "set_input_files",
                "上传文件");

            // 悬停
            yield return AIFunctionFactory.Create(
                playwright.SmartHover,
                "hover",
                "鼠标悬停元素");

            // 等待固定时间
            yield return AIFunctionFactory.Create(
                playwright.SmartWaitForTimeout,
                "wait_for_timeout",
                "等待指定毫秒数");

            // 文本断言
            yield return AIFunctionFactory.Create(
                playwright.AssertTextAsync,
                "assert_text",
                "断言文本内容");

            // 通用断言
            yield return AIFunctionFactory.Create(
                playwright.SmartAssert,
                "assert",
                "断言元素状态或文本");

            // iframe检测
            yield return AIFunctionFactory.Create(
                playwright.DetectPageStructure,
                "detect_page_structure",
                "检测页面结构");

            // 切换iframe
            yield return AIFunctionFactory.Create(
                playwright.SwitchToIframe,
                "switch_to_iframe",
                "切换到 iframe");

            // 切回主页面
            yield return AIFunctionFactory.Create(
                playwright.SwitchToMainFrame,
                "switch_to_main_frame",
                "切换回主页面");

            // 等待弹窗
            yield return AIFunctionFactory.Create(
                playwright.WaitForModal,
                "wait_for_modal",
                "等待弹窗显示");
        }
    */

    // --- 2. 将 SkillService 的脚本技能映射为 AIFunction ---


    public static AIFunction CreateFunctionFromSkill(
        SkillModel skill, ISkillService skillService, IStudioInterface appContext, IStorageService storage)
    {
        return AIFunctionFactory.Create(
            async (IDictionary<string, object?> args, CancellationToken ct) =>
            {
                string argsJson = System.Text.Json.JsonSerializer.Serialize(args);
                return await skillService.ExecuteDynamicSkillAsync(skill, argsJson, appContext, storage);
            },
            skill.ToolName ?? skill.Name,
            skill.ToolDescription ?? skill.Description ?? "");
    }

    // --- 3. 将 McpService 的运行中工具映射为 AIFunction ---
    public static AIFunction CreateFunctionFromMcp(
        JObject toolDef, IMcpService mcpService)
    {
        // 这里的 toolDef 是 OpenAI 格式的 Function Definition
        var fn = toolDef["function"];
        string name = fn?["name"]?.ToString() ?? "unknown";
        string desc = fn?["description"]?.ToString() ?? "";

        return AIFunctionFactory.Create(
            async (IDictionary<string, object?> args, CancellationToken ct) =>
            {
                string argsJson = System.Text.Json.JsonSerializer.Serialize(args);
                return await mcpService.ExecuteToolAsync(name, argsJson, ct);
            },
            name,
            desc);
    }
}

