using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 安全名单 ↔ 真实工具名的**一致性门禁**（2026-12-07）。
///
/// <para><b>要防的失效方式</b>：工具合并/改名后，名单里的名字悄悄失效——
/// 名单还在、代码还编译、测试还绿，只是**永远不命中**。已经发生过两次：</para>
/// <list type="bullet">
///   <item>G1：`RunInTerminal` 注册时没包审批 ⇒ 红线/只读/分类器三档全部绕过；</item>
///   <item>G3：SOS 22→8 合并后 `SosDelete`/`SosRename` 不再是工具名 ⇒
///     「不可逆不吃 Auto」整体失效，主 Agent 与子 Agent 同时中招。</item>
/// </list>
///
/// <para>两头都堵：<b>①表里的名字必须真实存在</b>（防过期）；<b>②名字看着危险的工具必须进表</b>
/// （防新加的危险工具被漏掉）。</para>
///
/// <para>扫描口径：`AIFunctionFactory.Create(...)` 的**实际注册名**（显式字符串 &gt;
/// `nameof(...)` &gt; 方法名），见 <see cref="RegisteredToolNames"/>。这是静态近似——
/// 动态注册（MCP / 技能工具）不在此列，它们本来也不该进这几张表。</para>
/// </summary>
public class ToolRegistryConsistencyTests
{
    /// <summary>名字里带这些词的工具，必须显式声明"不可逆"或给出"安全"理由。</summary>
    private static readonly Regex DangerousName = new(
        @"(Delete|Remove|Drop|Truncate|Purge|Destroy|Checkin|CheckIn|Undo|Revert)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 名字看着危险、但**确认安全**的工具（不进不可逆表）。
    /// 每加一条都要写理由——这张白名单本身就是"我们想过一遍"的证据。
    /// </summary>
    private static readonly Dictionary<string, string> KnownSafeDangerousName = new(StringComparer.OrdinalIgnoreCase)
    {
        // 目前为空：注册表里带危险词的工具只有 SosCheckin / SosUndoCheckout，都已进表。
        // 例：["DeleteDraftFile"] = "只删本任务的临时产物，可重生成",
    };

    [Fact]
    public void Registry_scan_finds_tools()
    {
        var names = RegisteredToolNames();

        names.Count.Should().BeGreaterThan(80,
            "扫不到工具名说明扫描规则与注册写法脱节了——门禁会静默失效，比没有更糟");
        names.Should().Contain("RunShellCommand");
        names.Should().Contain("RunInTerminal", "它用 nameof(...) 注册，是扫描规则最容易漏的形态");
        names.Should().Contain("SosModify", "它是动作级不可逆的载体");
    }

    [Fact]
    public void Every_irreversible_name_is_a_real_tool()
    {
        var names = RegisteredToolNames();

        var stale = ToolAccessPolicy.IrreversibleToolNames
            .Where(n => !names.Contains(n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        stale.Should().BeEmpty(
            "不可逆表里的名字必须真实存在。过期项不会报错，只会让「Auto 也不放行」静默失效"
            + "（G3 就是这样漏的：SOS 22→8 合并后 SosDelete 已不是工具名）");
    }

    [Fact]
    public void Every_action_level_entry_is_a_real_tool()
    {
        var names = RegisteredToolNames();

        ToolAccessPolicy.IrreversibleActionMap.Keys.Should().OnlyContain(k => names.Contains(k),
            "动作级不可逆挂在工具名上，工具改名后这条规则会静默失效");
    }

    [Fact]
    public void Every_command_tool_is_a_real_tool()
    {
        var names = RegisteredToolNames();

        ToolAccessPolicy.CommandToolNames.Should().OnlyContain(n => names.Contains(n),
            "内容级判定（红线/危险命令）只对这几个工具生效，名字错了等于没判");
    }

    [Fact]
    public void Dangerous_looking_tools_are_declared()
    {
        var names = RegisteredToolNames();

        var undeclared = names
            .Where(n => DangerousName.IsMatch(n))
            .Where(n => !ToolAccessPolicy.IrreversibleToolNames.Contains(n))
            .Where(n => !ToolAccessPolicy.IrreversibleActionMap.ContainsKey(n))
            .Where(n => !KnownSafeDangerousName.ContainsKey(n))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        undeclared.Should().BeEmpty(
            "名字里带 Delete/Remove/Checkin/Undo 的工具，要么进不可逆表（Auto 也要问），"
            + "要么进 KnownSafeDangerousName 并写清理由。新加一个删除类工具却忘了声明，"
            + "就是下一个 G3");
    }

    // ── 扫描实现 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 扫 `src/Agent/**/*.cs`，取每个 <c>AIFunctionFactory.Create(...)</c> 的**模型可见名**。
    ///
    /// <para>取名优先级与 MEAI 一致：显式字符串参数 &gt; <c>nameof(X.Y)</c> &gt; 方法名
    /// （<c>AIFunctionFactory.Create(Type.Method)</c> 默认用方法名）。</para>
    /// </summary>
    private static HashSet<string> RegisteredToolNames()
    {
        var root = Path.Combine(TestRepo.Root(), "src", "Agent");
        var result = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;

            var source = File.ReadAllText(file);
            foreach (var args in CreateCallArguments(source))
            {
                var name = ResolveName(args);
                if (!string.IsNullOrWhiteSpace(name)) result.Add(name!);
            }
        }

        return result;
    }

    /// <summary>取出每个 <c>Create(</c> 的顶层参数列表（按括号配平、按顶层逗号切分）。</summary>
    private static IEnumerable<List<string>> CreateCallArguments(string source)
    {
        const string marker = "AIFunctionFactory.Create(";

        var index = 0;
        while ((index = source.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            var start = index + marker.Length;
            var depth = 1;
            var i = start;

            while (i < source.Length && depth > 0)
            {
                if (source[i] == '(') depth++;
                else if (source[i] == ')') depth--;
                i++;
            }

            if (depth != 0) yield break;   // 括号不配平：文件被截断，停止扫描

            var body = source[start..(i - 1)];
            yield return SplitTopLevel(body);
            index = i;
        }
    }

    private static List<string> SplitTopLevel(string body)
    {
        var parts = new List<string>();
        var depth = 0;
        var current = new System.Text.StringBuilder();

        foreach (var ch in body)
        {
            if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}') depth--;

            if (ch == ',' && depth == 0)
            {
                parts.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        parts.Add(current.ToString().Trim());
        return parts;
    }

    private static string? ResolveName(List<string> args)
    {
        if (args.Count == 0) return null;

        // ① 第二个参数是字符串字面量 ⇒ 就是显式名字
        if (args.Count >= 2 && Regex.IsMatch(args[1], "^\"[^\"]+\"$"))
            return args[1].Trim('"');

        // ② nameof(X.Y) / nameof(Y)
        if (args.Count >= 2)
        {
            var nameof = Regex.Match(args[1], @"nameof\(\s*(?:[A-Za-z_]\w*\s*\.\s*)?([A-Za-z_]\w*)\s*\)");
            if (nameof.Success) return nameof.Groups[1].Value;
        }

        // ③ Create(Type.Method) ⇒ 方法名
        var first = args[0];
        var method = Regex.Match(first, @"^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*\.([A-Za-z_]\w*)$");
        if (method.Success) return method.Groups[1].Value;

        // ④ 其余（lambda 且没给显式名）——MEAI 会用委托的方法名，这里扫不出来，
        //    返回 null 而不是猜：猜错会制造"名字存在"的假象。
        return null;
    }
}
