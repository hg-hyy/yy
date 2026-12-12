// ─────────────────────────────────────────────────────────────────────────────
// verify-local-exec —— 「chat 调用本地 python / node 执行任务」回归 harness
//
// 被测对象：Agent/Tools/BuiltinTools.cs 的
//   · RunScript(scriptPath, arguments, timeoutSeconds)      —— 按扩展名自动选解释器
//   · RunShellCommand(command, workingDirectory, timeout)   —— 本地命令行执行
//
// ★ 全程走产品真实路径（直接调这两个 public 工具入口），不镜像内部实现：
//   解释器探测 / 工作目录解析 / 参数切分 / 超时熔断 / 输出截断 都由真实执行结果反证。
//
// 反向验证（手工，见 .workbuddy/memory 记录）：
//   ① 把 RunShellCommand 的 workingDirectory 默认值打回相对路径 "TestScripts"
//      → T9/T11/T12 因 Process.Start 抛 Win32Exception 立即 FAIL；
//   ② 去掉 ExecuteProcessAsync 的 forceUtf8（不设 PYTHONIOENCODING、不按 UTF-8 解码）
//      → T1/T12 中文输出乱码 FAIL。
// ─────────────────────────────────────────────────────────────────────────────

using System.Diagnostics;
using System.Text;
using Agent.Tools;

Console.OutputEncoding = Encoding.UTF8;

string workspace = Path.Combine(AppContext.BaseDirectory, "TestStudio");
string sub = Path.Combine(workspace, "_verify_local_exec");
Directory.CreateDirectory(sub);

int pass = 0, fail = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
}

void WriteScript(string name, string content)
    => File.WriteAllText(Path.Combine(sub, name), content, new UTF8Encoding(false));

string Brief(string s) => s.Length <= 160 ? s.Replace('\n', '⏎') : s[..160].Replace('\n', '⏎') + "…";

Console.WriteLine("===== verify-local-exec：本地 python / node 执行 =====");

// ── 准备脚本 ───────────────────────────────────────────────────────────────
WriteScript("t1_hello.py", """
print("你好，世界")
""");

WriteScript("t2_argv.py", """
import sys
print("argv=" + "|".join(sys.argv[1:]))
""");

WriteScript("t3_hello.js", """
console.log("hello node");
console.log("节点中文");
console.log("argv=" + process.argv.slice(2).join("|"));
""");

WriteScript("t4_exit.py", """
import sys
print("before exit")
sys.exit(7)
""");

WriteScript("t7_sleep.py", """
import time
time.sleep(30)
print("should not reach here")
""");

WriteScript("t8_big.py", """
print("A" * 20000)
""");

WriteScript("t6_unsupported.txt", "not a script");

// ── T1 python 执行 + 中文输出（UTF-8 编码链）────────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/t1_hello.py");
    Check("T1a python 脚本执行成功（[exit 0]）", r.Contains("[exit 0]"), Brief(r));
    Check("T1b 中文输出不乱码（UTF-8 编码链）", r.Contains("你好，世界"), Brief(r));
}

// ── T2 参数传递 + 双引号分组（SplitArguments）──────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/t2_argv.py", "a \"b c\"");
    Check("T2a 参数按序传入脚本", r.Contains("argv=a|b c"), Brief(r));
    Check("T2b 带空格的参数被引号合并为一个 token", r.Contains("|b c"), Brief(r));
}

// ── T3 node 执行（.js → node）─────────────────────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/t3_hello.js", "x y");
    Check("T3a .js 自动选择 node 执行", r.Contains("hello node"), Brief(r));
    Check("T3b node 收到命令行参数", r.Contains("argv=x|y"), Brief(r));
    Check("T3c node 中文输出不乱码（node 原生输出 UTF-8，统一按 UTF-8 解码）",
        r.Contains("节点中文"), Brief(r));
}

// ── T4 退出码透传 ─────────────────────────────────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/t4_exit.py");
    Check("T4a 非零退出码原样回传（[exit 7]）", r.Contains("[exit 7]"), Brief(r));
    Check("T4b 退出前的 stdout 仍然保留", r.Contains("before exit"), Brief(r));
}

// ── T5 脚本不存在 → 友好报错（不抛异常）────────────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/definitely_missing.py");
    Check("T5 脚本不存在时返回可读错误而非抛异常", r.Contains("脚本不存在"), Brief(r));
}

// ── T6 不支持的扩展名 → 提示支持列表 ──────────────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/t6_unsupported.txt");
    Check("T6a 不支持的扩展名被拒绝", r.Contains("不支持的脚本类型"), Brief(r));
    Check("T6b 拒绝时列出支持的类型（含 .py/.js）",
        r.Contains(".py") && r.Contains(".js"), Brief(r));
}

// ── T7 超时熔断 ───────────────────────────────────────────────────────────
{
    var sw = Stopwatch.StartNew();
    string r = await BuiltinTools.RunScript("_verify_local_exec/t7_sleep.py", "", 3);
    sw.Stop();

    Check("T7a 超时返回可读提示而非挂死", r.Contains("执行超时"), Brief(r));
    Check($"T7b 超时后进程被终止、耗时受控（实测 {sw.Elapsed.TotalSeconds:F1}s）",
        sw.Elapsed.TotalSeconds < 20, $"{sw.Elapsed.TotalSeconds:F1}s");
}

// ── T8 输出截断 ───────────────────────────────────────────────────────────
{
    string r = await BuiltinTools.RunScript("_verify_local_exec/t8_big.py");
    Check("T8a 超长输出被截断", r.Contains("已省略"), Brief(r));
    Check($"T8b 截断后长度有界（实测 {r.Length} 字符）", r.Length <= 8300, $"{r.Length}");
}

// ── T9 RunShellCommand 默认工作目录 = TestStudio 工作区 ────────────────────
{
    string r = await BuiltinTools.RunShellCommand("cd");
    Check("T9a 默认工作目录不再是相对路径 TestScripts（不抛 Win32Exception）",
        r.Contains("[exit 0]"), Brief(r));
    Check("T9b 默认工作目录落在 TestStudio 工作区", r.Contains("TestStudio"), Brief(r));
}

// ── T10 RunShellCommand 执行含嵌套引号的命令（cmd /c 引号陷阱）─────────────
{
    string r = await BuiltinTools.RunShellCommand("python -c \"print(6*7)\"");
    Check("T10 嵌套引号命令不被 cmd 引号剥离规则破坏", r.Contains("42"), Brief(r));
}

// ── T11 相对工作目录解析 + 目录自动创建 ───────────────────────────────────
{
    string r = await BuiltinTools.RunShellCommand("cd", "_verify_local_exec");
    Check("T11 相对工作目录按工作区解析", r.Contains("_verify_local_exec"), Brief(r));
}

// ── T12 组合真实用法：RunShellCommand 里直接跑 python 脚本 ─────────────────
{
    string r = await BuiltinTools.RunShellCommand("python _verify_local_exec/t1_hello.py");
    Check("T12 命令行方式跑脚本同样捕获中文输出", r.Contains("你好，世界"), Brief(r));
}

// ── T13 绝对路径执行 ──────────────────────────────────────────────────────
{
    string abs = Path.Combine(sub, "t1_hello.py");
    string r = await BuiltinTools.RunScript(abs);
    Check("T13 接受绝对路径的脚本", r.Contains("[exit 0]") && r.Contains("你好，世界"), Brief(r));
}

// ── T14 空/空白路径与空命令的兜底 ─────────────────────────────────────────
{
    string r1 = await BuiltinTools.RunScript("   ");
    string r2 = await BuiltinTools.RunShellCommand("  ");
    Check("T14a 空脚本路径被拒绝", r1.Contains("不能为空"), Brief(r1));
    Check("T14b 空命令被拒绝", r2.Contains("不能为空"), Brief(r2));
}

Console.WriteLine();
Console.WriteLine($"========== 汇总: {pass} PASS / {fail} FAIL ==========");
return fail == 0 ? 0 : 1;
