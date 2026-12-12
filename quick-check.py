#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
quick-check.py —— 本地秒级验证（2026-12-03）

为什么要有它：CI 完整回归 7.8 分钟（构建 2.4 + 门禁 4.9）。改一个文件就等
8 分钟太慢，而本机 MSBuild 又极慢（实测单工程增量编译 150s 还超时）。
本脚本**完全绕开 .NET 编译**，用纯 Python 做两类检查：

  ① 结构：全仓 XAML/csproj XML 格式（实测 127 个 XAML = 0.9 秒）
  ② 判据：把反复踩坑的"结构性判据"编码成形状断言（读文本，不编译）

用法：
  python quick-check.py                  # 全仓快速检查
  python quick-check.py <改动文件>       # 只跑与该路径相关的判据 + 全仓结构检查
  python quick-check.py --list           # 列出所有判据

★ 定位：这是**提交前的第一道网关**，不是 CI 的替代品。
  快速检查通过 ≠ CI 通过；它只保证"没犯已知的低级回归"。
  完整验证仍以 CI 为准（push 自动触发，7.8 分钟）。
"""

import sys
import re
import glob
import time
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PASS, FAIL = 0, 0
RULES = []


def rule(name, paths):
    """注册一条判据。paths=相关文件 glob（相对仓库根）。"""
    def deco(fn):
        RULES.append((name, paths, fn))
        return fn
    return deco


def read(rel):
    p = ROOT / rel
    return p.read_text(encoding="utf-8-sig") if p.exists() else ""


def report(ok, name, detail=""):
    global PASS, FAIL
    if ok:
        PASS += 1
        print(f"  PASS  {name}")
    else:
        FAIL += 1
        print(f"  FAIL  {name}" + (f"  → {detail}" if detail else ""))


# ── ① 结构：XML 合法性 ────────────────────────────────────────────────────
def check_xml():
    print("── 结构：XML 合法性 ──────────────────────────────────────")
    patterns = ["src/**/*.xaml", "src/**/*.csproj", "Tests/**/*.csproj", "*.slnx"]
    files = []
    for pat in patterns:
        files.extend(glob.glob(str(ROOT / pat), recursive=True))
    bad = []
    for f in files:
        # *_wpftmp.csproj 是 WPF 双编译的临时空文件（记忆里的坑），不是真源码
        if "_wpftmp" in f:
            continue
        try:
            ET.parse(f)
        except ET.ParseError as e:
            bad.append(f"{Path(f).relative_to(ROOT)}: {e}")
        except Exception as e:
            bad.append(f"{Path(f).relative_to(ROOT)}: {e}")
    report(not bad, f"全仓 XML 格式（{len(files)} 个文件）", "; ".join(bad[:3]))


# ── ② 高频结构性判据（反复踩坑的那些）────────────────────────────────────
@rule("中英等宽字体：嵌入 + 无硬编码 Consolas", ["src/Shared/**", "src/**/*.xaml"])
def r_font():
    csproj = read("src/Shared/Shared.csproj")
    theme = read("src/Shared/Resources/DarkTheme.xaml")
    ok_fonts = all(
        (ROOT / f"src/Shared/Resources/Fonts/MapleMono-CN-{v}.ttf").exists()
        and f"MapleMono-CN-{v}.ttf" in csproj
        for v in ("Regular", "Bold")
    )
    ok_uri = "Shared;component/Resources/Fonts/#Maple Mono CN" in theme
    hard = []
    for p in glob.glob(str(ROOT / "src/**/*.xaml"), recursive=True):
        if re.search(r"[/\\](bin|obj)[/\\]", p):
            continue
        if 'FontFamily="Consolas' in Path(p).read_text(encoding="utf-8-sig", errors="ignore"):
            hard.append(Path(p).name)
    report(ok_fonts and ok_uri and not hard, "中英等宽字体随包嵌入、无硬编码 Consolas",
           f"缺ttf/URI={not (ok_fonts and ok_uri)}, 硬编码={hard[:4]}")


@rule("分隔条拖拽用预览模式", ["src/TestStudio/Views/MainWindow.xaml", "src/ChatModule/Views/ChatPanel.xaml"])
def r_splitter():
    mw = read("src/TestStudio/Views/MainWindow.xaml")
    chat = read("src/ChatModule/Views/ChatPanel.xaml")
    targets = ("TreeSplitter_DragCompleted", "AiSplitter_DragCompleted", "LogSplitter_DragCompleted")
    miss = []
    for t in targets:
        i = mw.find(t)
        if i < 0:
            miss.append(t)
            continue
        start = mw.rfind("<GridSplitter", 0, i)
        end = mw.find("/>", i)   # ★ 截到标签结束（ShowsPreview 在 DragCompleted 之后）
        if start < 0 or end < 0 or 'ShowsPreview="True"' not in mw[start:end]:
            miss.append(t)
    # ★ IsSessionOpen 在文件里出现多次（顶栏按钮 + 右侧分隔条），用正则锁定
    #   GridSplitter 块里带 IsSessionOpen 的那一个。
    ok_right = bool(re.search(
        r'<GridSplitter[\s\S]{0,300}?ShowsPreview="True"[\s\S]{0,300}?IsSessionOpen', chat))
    report(not miss and ok_right, "Tree/AI/Log/右侧历史四条分隔条 ShowsPreview=True",
           f"缺失={miss}, 右侧={ok_right}")


@rule("右侧历史折叠不占/展开占满（SectionSplitPanel）", ["src/ChatModule/Views/ChatPanel.xaml", "src/ChatModule/ViewModels/ChatPanelViewModel.cs"])
def r_history_scroll():
    chat = read("src/ChatModule/Views/ChatPanel.xaml")
    g = chat.find('ItemsSource="{Binding SessionGroups}"')
    # ★ 必须和资源管理器用同一个 SectionSplitPanel：折叠只占 25px 标题、展开平分剩余；
    #   UniformGrid Rows=3 强制三等分是错的（折叠也占 1/3）。
    section_split = "<controls:SectionSplitPanel />" in chat
    no_uniform = '<UniformGrid Rows="3"' not in chat
    no_outer_scroll = not re.search(r'<ScrollViewer[^>]*>\s*<ItemsControl ItemsSource="\{Binding SessionGroups\}"', chat)
    s = chat.find('ItemsSource="{Binding Sessions}"', g) if g > 0 else -1
    e = chat.find("SelectionChanged=\"RightSessionListBox", s) if s > 0 else -1
    inner = chat[max(0, chat.rfind("<ListBox", 0, s)):e] if s > 0 and e > s else ""
    self_scroll = 'ScrollViewer.VerticalScrollBarVisibility="Auto"' in inner
    # 两分区：今天 / 更早以前（昨天并入更早以前），和资源树一样平分空间
    vm = read("src/ChatModule/ViewModels/ChatPanelViewModel.cs")
    two_groups = '"今天", "更早以前"' in vm and '"昨天"' not in vm
    report(g > 0 and section_split and no_uniform and no_outer_scroll and self_scroll and two_groups,
           "右侧历史两分区（今天/更早以前）用 SectionSplitPanel + 内层独立滚动",
           f"SectionSplitPanel={section_split}, 无UniformGrid={no_uniform}, "
           f"外层无Scroll={no_outer_scroll}, 内层自滚={self_scroll}, 两分区={two_groups}")


@rule("窄面板自动折叠会话历史", ["src/ChatModule/Views/ChatPanel.xaml", "src/ChatModule/Views/ChatPanel.xaml.cs", "src/ChatModule/ViewModels/ChatPanelViewModel.cs"])
def r_narrow_autoclose():
    xaml = read("src/ChatModule/Views/ChatPanel.xaml")
    cs = read("src/ChatModule/Views/ChatPanel.xaml.cs")
    vm = read("src/ChatModule/ViewModels/ChatPanelViewModel.cs")
    ok = ('SizeChanged="OnPanelSizeChanged"' in xaml
          and 'e.NewSize.Width >= 300' in cs
          and 'AutoCloseSessionPanelIfNarrow' in cs
          and 'AutoCloseSessionPanelIfNarrow' in vm)
    report(ok, "ChatPanel 宽度 <300 自动折叠右侧历史（只关不自动开）",
           f"XAML挂载={'SizeChanged' in xaml}, 阈值={'300' in cs}, VM方法={'AutoCloseSessionPanelIfNarrow' in vm}")


@rule("聊天 Markdown 字号紧凑档", ["src/ChatModule/Views/ChatPanel.xaml", "src/LogModule/Views/AgentConsoleView.xaml"])
def r_fontsize():
    chat = read("src/ChatModule/Views/ChatPanel.xaml")
    console = read("src/LogModule/Views/AgentConsoleView.xaml")
    heads = re.findall(r"Heading(\d)StyleKey[\s\S]{0,220}?FontSize\" Value=\"(\d+)\"", chat)
    ok_chat = heads[:4] == [("1", "13"), ("2", "12"), ("3", "12"), ("4", "11")]
    ok_console = 'FontSize" Value="11"' in console[:2200]
    ok_root = re.search(r'<Style x:Key="MarkdownStyle"[\s\S]{0,300}?FontSize" Value="11"', chat) is not None
    report(ok_chat and ok_console and ok_root, "聊天/控制台 Markdown 字号 13/12/12/11 + 正文 11",
           f"chat={heads[:4]}, console={ok_console}, root={ok_root}")


@rule("沙箱 Win32 5 降级", ["src/Agent/Sandbox/JobObjectSandbox.cs"])
def r_sandbox():
    src = read("src/Agent/Sandbox/JobObjectSandbox.cs")
    ok = ("err == 5 && IsProcessInJob" in src
          and "IsProcessInJob(processHandle, IntPtr.Zero, out var inJob)" in src
          and "继承其进程树终止语义" in src)
    report(ok, "外层 Job 的 Win32 5 降级为 warning（CI 不误伤）")


@rule("AG-UI tab 与热切换接口", ["src/Agent/Web/AgentWebHost.cs", "src/ChatModule/ViewModels/AiManagerViewModel.cs", "src/ChatModule/Views/AiManagerView.xaml"])
def r_agui_tab():
    host = read("src/Agent/Web/AgentWebHost.cs")
    vm = read("src/ChatModule/ViewModels/AiManagerViewModel.cs")
    xaml = read("src/ChatModule/Views/AiManagerView.xaml")
    api_ok = ('/v1/agent-config/model' in host and '/v1/agent-config/workspace' in host
              and 'AgentConfigBody' in host)
    tab_ok = ('IsAgUiTab' in vm and 'IsAgUiTab' in xaml and 'AG-UI' in xaml)
    switch_ok = 'SwitchAgUiModelAsync' in vm and 'SwitchAgUiWorkspaceAsync' in vm
    report(api_ok and tab_ok and switch_ok,
           "AG-UI：热切换接口 + AI 管理第 5 个 tab",
           f"接口={api_ok}, tab={tab_ok}, 切换逻辑={switch_ok}")


@rule("产品不含内嵌 WebHost（统一用独立 AgentHost）", ["src/TestStudio/App.xaml.cs"])
def r_no_embedded_webhost():
    app = read("src/TestStudio/App.xaml.cs")
    gone = not any(x in app for x in ("TryStartAgentWebHost", "_agentWebHost", "Agent.Web.AgentWebHost"))
    # 协同执行管道必须保留——独立宿主的「跑用例」还靠它转给桌面产品
    pipe_kept = "ExecutionPipeServer.Start()" in app
    report(gone and pipe_kept,
           "内嵌 WebHost 已删、协同执行管道保留（独立 AgentHost 独占 5280）",
           f"无内嵌WebHost={gone}, 执行管道保留={pipe_kept}")


@rule("CI 发布无重复构建", ["ci.ps1", "src/TestStudio/publish-app.ps1"])
def r_ci():
    ci = read("ci.ps1")
    pub = read("src/TestStudio/publish-app.ps1")
    # 发布步骤里不该再有前置 Release 构建（只看代码行，忽略注释里对旧行为的说明）
    step = ci[ci.find("Step '发布'"):]
    code_lines = [l for l in step.splitlines() if not l.lstrip().startswith("#")]
    no_prebuild = not any("build.ps1" in l and "-Configuration Release" in l for l in code_lines)
    resolve_after = pub.find("Resolve-BuildOut $true") > pub.find("dotnet @publishArgs")
    report(no_prebuild and resolve_after, "CI 发布无前置重复构建、资产检查在 publish 之后",
           f"无前置={no_prebuild}, 检查在后={resolve_after}")


@rule("数据根不硬编码用户目录", ["src/Core/**", "src/Agent/**"])
def r_dataroot():
    bad = []
    for p in glob.glob(str(ROOT / "src/**/*.cs"), recursive=True):
        if re.search(r"[/\\](bin|obj)[/\\]", p):
            continue
        txt = Path(p).read_text(encoding="utf-8-sig", errors="ignore")
        # 只看代码行：注释里常有「本机即 C:\Users\...\TestStudio」这类说明文字
        code_lines = [l for l in txt.splitlines() if not l.lstrip().startswith(("//", "///", "*"))]
        if any(re.search(r'C:\\Users\\Administrator\\TestStudio', l) for l in code_lines):
            bad.append(Path(p).relative_to(ROOT).as_posix())
    report(not bad, "源码无硬编码测试机数据根路径", str(bad[:4]))


# ── 入口 ──────────────────────────────────────────────────────────────────
def main():
    args = sys.argv[1:]
    if "--list" in args:
        print("可用判据：")
        for name, paths, _ in RULES:
            print(f"  - {name}  [{', '.join(paths)}]")
        return 0

    target = None
    if args and not args[0].startswith("--"):
        target = str(Path(args[0]).resolve())

    t0 = time.time()
    print("quick-check：本地秒级验证（提交前第一道网关，CI 仍是完整把关）\n")
    check_xml()
    print("\n── 结构性判据 ────────────────────────────────────────────")
    if target:
        print(f"（针对改动：{Path(target).relative_to(ROOT)}）")
    ran = 0
    for name, paths, fn in RULES:
        if target:
            matched = False
            for pat in paths:
                if fnmatch_path(target, pat):   # ★ 传相对 pattern（fnmatch_path 内部按相对路径比对）
                    matched = True
                    break
            if not matched:
                continue
        fn()
        ran += 1

    print(f"\n汇总: {PASS} PASS / {FAIL} FAIL —— {time.time()-t0:.2f} 秒")
    if FAIL == 0:
        print("快速检查通过 ✓  完整验证仍以 CI 为准（push 自动触发）")
    else:
        print("快速检查发现回归 ✗  请先修掉再提交")
    return 1 if FAIL else 0


def fnmatch_path(target, pattern):
    """判据路径匹配：精确路径相等，或目标落在 glob 的前缀目录/通配下。"""
    from fnmatch import fnmatch
    rel = str(Path(target).relative_to(ROOT)).replace("\\", "/")
    pat = pattern.replace("\\", "/").replace("/**", "")
    if "*" in pat:
        return fnmatch(rel, pat) or fnmatch(rel, pat + "/*")
    # 精确路径：相等，或目标是该文件的子路径
    return rel == pat or rel.startswith(pat + "/")


if __name__ == "__main__":
    sys.exit(main())
