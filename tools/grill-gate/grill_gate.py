#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""PreToolUse hook（opt-in）：需求锁定卡硬闸。

把「/grill-me 先锁定需求再改代码」从**提示词软指引**升级为**技术约束**：
在核心目录写源码之前，检查今天（近 N 天）是否已有一张状态为 LOCKED 或「已降级」的
需求锁定卡（由 GrillLock 工具落盘）；没有则阻断这次写入（exit 2）。

与 dev-expert 的 hooks/socratic_gate.py 同口径 —— 同一套退出码约定、同一套
"默认关闭 / 非侵入 / 可豁免 / 异常一律放行"的设计原则。差别只有两处：
① 卡片格式是本产品的 grill-meta（单行 JSON 注释），不是 requirement_lock_*.md 正文；
② 卡片根目录取数据根（hook 进程的 cwd）而不是项目根的 .ai-memory。

设计原则：
- **默认关闭**：仅当环境变量 GRILL_GATE=1 时生效，未设置一律 exit 0。
  不改变未启用用户的行为，避免"装上就被卡"。
- **非侵入**：只拦「核心目录 + 源码扩展名」的写入；tests/docs/bin/obj/依赖/构建产物不拦。
- **可豁免**：{数据根}/ai-memory/{YYYYMMDD}/grill-bypass.md 存在即当天放行
  （用户明确授权跳过质询时由 Agent 落盘，留授权原话便于审计）。
- 任何异常一律 exit 0（绝不影响原工具执行）。

退出码：
  0 = 放行（未启用 / 豁免 / 已有合格锁定卡 / 非核心目录 / 异常）
  2 = 阻断（已启用、无合格锁定卡、命中核心目录源码写入）

启用（在 agent-hooks.json 里配好本 hook 之后）：
  Windows:  $env:GRILL_GATE = "1"
  POSIX:    export GRILL_GATE=1

安装 / 卸载（自动合并进 {数据根}/agent-hooks.json，幂等，只动自己那 3 条）：
  python grill_gate.py --install
  python grill_gate.py --uninstall
  ★ 默认数据根是 %USERPROFILE%\TestStudio；便携模式 / --data-root 时用
    GRILL_GATE_ROOT=<数据根> 显式指定（安装不看 cwd，运行时才看 cwd）。

可配置（环境变量）：
- GRILL_GATE              ：1 启用 / 0 或未设置关闭（默认关闭）
- GRILL_GATE_ROOT         ：数据根（默认进程 cwd —— hook 引擎就是用数据根做 cwd 起的）
- GRILL_GATE_CORE_DIRS    ：核心目录名，分号分隔；默认 src;app;lib;core;internal;engine
- GRILL_GATE_EXTS         ：受管扩展名，分号分隔
- GRILL_GATE_TOOLS        ：受管工具名（正则），默认文件写入类
- GRILL_GATE_MAX_AGE_DAYS ：卡片有效期天数，默认 3

自检（不接任何工具，纯本地跑一遍判定）：
  python grill_gate.py --selftest

★ 覆盖范围（诚实声明）：
  ① 文件写入类工具（CreateFile / EditFile / WriteJsonFile …）：看**路径参数**，
     只拦「核心目录 + 源码扩展名」，tests/docs/bin/obj 等一律放行。
  ② 命令类工具（RunShellCommand / RunScript / RunPythonSandbox）：参数里没有路径，
     改判**命令文本** —— 仅当同时出现「写动词」（sed -i / Set-Content / Add-Content /
     Out-File / apply_patch / git apply / tee / 重定向到源码文件）与「核心目录」才拦。
     `dotnet build src/...`、`git status src/` 这类只读命令不拦（它们没有写动词）。
  ③ **仍未覆盖**：RemoteHostExec（远端写入）、脚本内部的写入（RunScript 只看得到脚本名）、
     以及"先读进内存再整体覆盖"这种没有写动词的路径。要覆盖这些只能靠会话级记账
     （本轮是否查过锁定卡），那是另一套机制 —— 不要在这里假装做到了。
"""
import json
import os
import re
import sys
import time

# ★ 2026-12-12：Windows CI（cp1252）下打印中文会 UnicodeEncodeError ——
#   实测 GitHub Actions 上三条自检全崩在 print(name)，而本地（cp936）永远绿。
#   reconfigure 是 Python 3.7+ 的官方做法；失败就忽略，绝不因编码问题改变退出码。
# ★ 2026-12-12：Windows CI（cp1252）下打印中文会 UnicodeEncodeError ——
#   实测 GitHub Actions 上三条自检全崩在 print(name)，而本地（cp936）永远绿。
#   reconfigure 是 Python 3.7+ 的官方做法；失败就忽略，绝不因编码问题改变退出码。
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass
import glob

DEFAULT_CORE_DIRS = {"src", "app", "lib", "core", "internal", "engine"}

# 这些目录下的写入不属于"核心源码受影响面"
EXCLUDE_DIRS = {
    "tests", "test", "plan", "docs", "doc", "backup", "vendor", "node_modules",
    "uploads", "dist", "build", "public", "static", "assets", "__pycache__",
    ".git", "migrations", "fixtures", "bin", "obj", "packages", "recordings",
}

DEFAULT_EXTS = {
    ".cs", ".xaml", ".csproj", ".slnx", ".props", ".targets",
    ".py", ".js", ".jsx", ".ts", ".tsx", ".vue",
    ".java", ".go", ".rb", ".kt", ".rs", ".c", ".cpp", ".h",
    ".ps1", ".sh", ".bat", ".cmd",
}

# 受管工具（文件写入类）。RunShellCommand/RunScript 不在内 —— 见文件头「已知覆盖边界」。
DEFAULT_TOOLS = r"CreateFile|EditFile|WriteJsonFile|WriteFile|ReplaceInFile|write_to_file|replace_in_file"

ACCEPTED_STATES = ("LOCKED", "已降级")

META_PREFIX = "<!-- grill-meta "
META_SUFFIX = "-->"
CARD_PREFIX = "grill-lock-"
BYPASS_NAME = "grill-bypass.md"


def _split_env(name, default):
    val = os.environ.get(name, "")
    if not val.strip():
        return default
    return set(p.strip().lower() for p in val.split(";") if p.strip())


def _enabled():
    try:
        return os.environ.get("GRILL_GATE", "").strip() == "1"
    except Exception:
        return False


def _max_age_days():
    try:
        n = int(os.environ.get("GRILL_GATE_MAX_AGE_DAYS", "3").strip() or "3")
        return n if n > 0 else 3
    except Exception:
        return 3


def _data_root():
    """运行时数据根：hook 引擎就是用数据根做 cwd 起的，所以默认取 cwd。"""
    root = os.environ.get("GRILL_GATE_ROOT", "").strip()
    if root:
        return os.path.abspath(root)
    return os.path.abspath(os.getcwd())


def _install_root():
    """安装时的数据根：**不能用 cwd** —— 用户通常在仓库根敲 --install，
    而 agent-hooks.json 必须落在产品数据根（%USERPROFILE%\\TestStudio）。
    便携模式（exe 旁 portable.txt）没有可靠探测手段，请显式给 GRILL_GATE_ROOT。"""
    root = os.environ.get("GRILL_GATE_ROOT", "").strip()
    if root:
        return os.path.abspath(root)
    return os.path.join(os.path.expanduser("~"), "TestStudio")


def memory_root(data_root):
    return os.path.join(data_root, "ai-memory")


def has_bypass(data_root):
    """显式豁免标记：当天或近几天的目录下存在 grill-bypass.md。"""
    try:
        mem = memory_root(data_root)
        if not os.path.isdir(mem):
            return False
        if os.path.isfile(os.path.join(mem, time.strftime("%Y%m%d"), BYPASS_NAME)):
            return True
        return bool(glob.glob(os.path.join(mem, "*", BYPASS_NAME)))
    except Exception:
        return False


def _parse_card(path):
    """读卡片末尾的 grill-meta 注释，返回 (state, session, written_at) 或 None。"""
    try:
        with open(path, encoding="utf-8", errors="ignore") as f:
            text = f.read()
        at = text.rfind(META_PREFIX)
        if at < 0:
            return None
        start = at + len(META_PREFIX)
        end = text.find(META_SUFFIX, start)
        if end < 0:
            return None
        meta = json.loads(text[start:end].strip())
        return (str(meta.get("state", "")), str(meta.get("session", "")))
    except Exception:
        return None


def find_lock_state(data_root, max_age_days):
    """找最近一张卡片。返回 (found, state, path)；只看近 N 天的日目录。"""
    try:
        mem = memory_root(data_root)
        if not os.path.isdir(mem):
            return False, None, None

        today = time.localtime()
        candidates = []
        for day_dir in os.listdir(mem):
            if not re.fullmatch(r"\d{8}", day_dir):
                continue
            full = os.path.join(mem, day_dir)
            if not os.path.isdir(full):
                continue
            try:
                day = time.mktime(time.strptime(day_dir, "%Y%m%d"))
            except Exception:
                continue
            # 天数差按"自然日"算：今天 00:00 与卡片日 00:00 的差
            age_days = (time.mktime((today.tm_year, today.tm_mon, today.tm_mday, 0, 0, 0, 0, 0, -1))
                        - day) / 86400.0
            if age_days > max_age_days or age_days < -1:
                continue
            for p in glob.glob(os.path.join(full, CARD_PREFIX + "*.md")):
                parsed = _parse_card(p)
                if parsed is None:
                    continue
                candidates.append((os.path.getmtime(p), parsed[0], p))

        if not candidates:
            return False, None, None

        candidates.sort(reverse=True)
        _, state, newest = candidates[0]
        return (state in ACCEPTED_STATES), state, newest
    except Exception:
        return False, None, None


def extract_path(payload):
    """从工具参数里取目标路径。键名按本产品 + Claude Code 两种约定都认。"""
    if not isinstance(payload, dict):
        return ""
    for key in ("path", "filePath", "file_path", "targetPath", "target_path", "filename"):
        val = payload.get(key)
        if isinstance(val, str) and val.strip():
            return val.strip()
    return ""


def extract_command(payload):
    """取命令文本（shell / 脚本类工具）。路径类工具没有这两个键，自然返回空。"""
    if not isinstance(payload, dict):
        return ""
    parts = []
    for key in ("command", "arguments", "cmd"):
        val = payload.get(key)
        if isinstance(val, str) and val.strip():
            parts.append(val.strip())
    return " ".join(parts)


# ── shell 写入启发式 ────────────────────────────────────────────────────────
# 为什么需要它：本产品的源码写入多数走 RunShellCommand / RunScript，参数里没有
# "path" 字段，光看路径参数等于对最常用的那条路完全不设防。
# 判据刻意收窄到「写动词 + 核心目录」，所以 `dotnet build src/Agent/Agent.csproj`
# 这类**只读**命令不会被误拦（它们没有写动词）。
SHELL_TOOLS = {"runshellcommand", "runscript", "runpythonsandbox", "run_in_terminal", "shell"}

SHELL_WRITE_VERBS = re.compile(
    r"(sed\s+-i|apply_patch|git\s+apply|patch\s+-p|Set-Content|Add-Content|Out-File|"
    r"\btee\b|>\s*[^\s|&;]*\.(?:cs|xaml|csproj|py|ts|tsx|js|jsx|ps1|sh|bat|cmd))",
    re.IGNORECASE,
)


def _shell_write_suspect(tool_name, command_text):
    """命令文本是否疑似"写核心目录源码"。返回命中的命令（空串＝不拦）。"""
    try:
        if not command_text:
            return ""
        name = (tool_name or "").strip().lower()
        if name and name not in SHELL_TOOLS:
            return ""
        if not SHELL_WRITE_VERBS.search(command_text):
            return ""
        norm = command_text.replace("\\", "/").lower()
        for d in _split_env("GRILL_GATE_CORE_DIRS", DEFAULT_CORE_DIRS):
            if re.search(r"(^|[\s\"'/=])%s/" % re.escape(d), norm):
                return command_text
        return ""
    except Exception:
        return ""


def evaluate(path, tool_name, data_root, command_text=""):
    """核心判定（纯函数式，自检也走它）。返回 (block: bool, lines: list[str])。"""
    if not _enabled():
        return False, []

    # ① 命令类：看"写动词 + 核心目录"
    shell_hit = _shell_write_suspect(tool_name, command_text)
    if shell_hit:
        target = shell_hit.strip().splitlines()[0][:200]
    elif path:
        # ② 路径类：扩展名 / 排除目录 / 核心目录 / 受管工具
        ext = os.path.splitext(path)[1].lower()
        if ext not in _split_env("GRILL_GATE_EXTS", DEFAULT_EXTS):
            return False, []

        norm = os.path.abspath(path).replace("\\", "/").lower()
        parts = norm.split("/")
        if any(part in EXCLUDE_DIRS for part in parts):
            return False, []

        core_dirs = _split_env("GRILL_GATE_CORE_DIRS", DEFAULT_CORE_DIRS)
        if not any(("/%s/" % d) in norm or norm.endswith("/%s" % d) for d in core_dirs):
            return False, []   # Trivial Fix 通道：非核心目录不拦

        tools_re = os.environ.get("GRILL_GATE_TOOLS", "").strip() or DEFAULT_TOOLS
        try:
            if tool_name and not re.search(tools_re, tool_name, re.IGNORECASE):
                return False, []
        except Exception:
            pass

        target = path
    else:
        return False, []

    if has_bypass(data_root):
        return False, []

    found, state, lock_path = find_lock_state(data_root, _max_age_days())
    if found:
        return False, []

    lines = [
        "[GRILL-GATE] 阻断：核心目录源码写入前须先完成「需求锁定」（/grill-me）。",
        "目标: %s" % target,
    ]
    if lock_path:
        lines.append("已找到锁定卡但状态未达 LOCKED / 已降级（当前: %s）: %s" % (state, lock_path))
    else:
        lines.append("未找到锁定卡。预期位置: %s/{YYYYMMDD}/grill-lock-*.md"
                     % memory_root(data_root))
    lines += [
        "",
        "请任选其一后重试：",
        "  1) 用 /grill-me 完成质询，收敛后调用 GrillLock 工具落盘（state=LOCKED 或 degraded）",
        "  2) 用户已明确授权跳过质询：落盘豁免标记 %s/{YYYYMMDD}/%s"
        % (memory_root(data_root), BYPASS_NAME),
        "  3) 不希望本闸生效：取消环境变量 GRILL_GATE（默认即关闭）",
    ]
    return True, lines


def read_payload():
    """优先 HOOK_CONTEXT（本产品），其次 stdin（Claude Code 风格），两者都没有就空。"""
    raw = os.environ.get("HOOK_CONTEXT", "")
    if raw.strip():
        try:
            return json.loads(raw)
        except Exception:
            return {}
    if sys.stdin is not None and not sys.stdin.isatty():
        try:
            text = sys.stdin.read()
            if text.strip():
                data = json.loads(text)
                # Claude Code 把参数放在 tool_input 里
                if isinstance(data, dict) and isinstance(data.get("tool_input"), dict):
                    return data["tool_input"]
                return data
        except Exception:
            return {}
    return {}


# ── 自检 ────────────────────────────────────────────────────────────────────

def _selftest():
    import tempfile
    import shutil

    failures = []

    def check(name, cond, detail=""):
        if not cond:
            failures.append("%s %s" % (name, detail))
        print("%s %s%s" % ("PASS" if cond else "FAIL", name, "" if cond else ("  <- " + detail)))

    tmp = tempfile.mkdtemp(prefix="grill-gate-selftest-")
    os.environ["GRILL_GATE"] = "1"
    os.environ["GRILL_GATE_ROOT"] = tmp
    try:
        root = tmp
        src = os.path.join(root, "src")
        os.makedirs(src, exist_ok=True)
        target = os.path.join(src, "Foo.cs")

        # ① 没有卡片 → 阻断
        block, lines = evaluate(target, "CreateFile", root)
        check("无卡片时核心目录源码写入被阻断", block and any("GRILL-GATE" in x for x in lines))

        # ② 非源码扩展名 → 放行
        block, _ = evaluate(os.path.join(src, "readme.txt"), "CreateFile", root)
        check("非源码扩展名放行", not block)

        # ③ 非核心目录 → 放行
        block, _ = evaluate(os.path.join(root, "docs", "a.md"), "CreateFile", root)
        check("非核心目录放行", not block)

        # ④ LOCKED 卡片 → 放行
        day = os.path.join(root, "ai-memory", time.strftime("%Y%m%d"))
        os.makedirs(day, exist_ok=True)
        card = os.path.join(day, CARD_PREFIX + "deadbeef-120000.md")
        with open(card, "w", encoding="utf-8") as f:
            f.write("# card\n\n<!-- grill-meta {\"v\":1,\"state\":\"LOCKED\",\"session\":\"s\"} -->\n")
        block, _ = evaluate(target, "CreateFile", root)
        check("LOCKED 卡片放行", not block)

        # ⑤ 阻塞卡片 → 仍阻断（阻塞不等于放行）
        with open(card, "w", encoding="utf-8") as f:
            f.write("# card\n\n<!-- grill-meta {\"v\":1,\"state\":\"阻塞\"} -->\n")
        block, _ = evaluate(target, "CreateFile", root)
        check("阻塞卡片不放行", block)

        # ⑥ 已降级卡片 → 放行
        with open(card, "w", encoding="utf-8") as f:
            f.write("# card\n\n<!-- grill-meta {\"v\":1,\"state\":\"已降级\"} -->\n")
        block, _ = evaluate(target, "CreateFile", root)
        check("已降级卡片放行", not block)

        # ⑦ 豁免标记 → 放行
        os.remove(card)
        with open(os.path.join(day, BYPASS_NAME), "w", encoding="utf-8") as f:
            f.write("用户授权跳过\n")
        block, _ = evaluate(target, "CreateFile", root)
        check("豁免标记放行", not block)
        os.remove(os.path.join(day, BYPASS_NAME))

        # ⑧ 命令类工具 + 路径参数 → 不走路径判定（改看命令文本）
        block, _ = evaluate(target, "RunShellCommand", root)
        check("命令类工具不看路径参数（改判命令文本）", not block)

        # ⑧b shell 写入启发式：sed -i 改 src 源码 → 阻断
        block, _ = evaluate("", "RunShellCommand", root,
                            "sed -i 's/a/b/' src/Agent/Foo.cs")
        check("shell 里 sed -i 改核心目录源码被阻断", block)

        # ⑧c 只读命令（build / status）不许误拦
        block, _ = evaluate("", "RunShellCommand", root, "dotnet build src/Agent/Agent.csproj -c Debug")
        check("dotnet build 这类只读命令不被误拦", not block)
        block, _ = evaluate("", "RunShellCommand", root, "git status --short src/")
        check("git status 不被误拦", not block)

        # ⑨ 未启用 → 放行
        os.environ["GRILL_GATE"] = "0"
        block, _ = evaluate(target, "CreateFile", root)
        check("GRILL_GATE=0 时一律放行", not block)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

    print("")
    if failures:
        print("FAILED: %d" % len(failures))
        return 1
    print("ALL PASS")
    return 0


# ── 安装 / 卸载（把本 hook 合并进 {数据根}/agent-hooks.json）─────────────────

MANAGED_TOOLS = ("CreateFile", "EditFile", "WriteJsonFile")


def _hook_name(tool):
    return "grill-gate:%s" % tool


def _hooks_path(data_root):
    return os.path.join(data_root, "agent-hooks.json")


def _load_hooks(path):
    try:
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, list) else []
    except FileNotFoundError:
        return []
    except Exception:
        raise SystemExit("agent-hooks.json 解析失败（%s），先手工修好再装。" % path)


def _save_hooks(path, hooks):
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(hooks, f, ensure_ascii=False, indent=2)
    os.replace(tmp, path)


def _hook_command(python_bin, script):
    """拼 hook 命令。

    ★ 2026-12-11 实测两个坑（都是"规则写了却没生效"那一类，跑一次链路才发现）：

    ① Windows 的 hook 引擎用 PowerShell 执行，而 `"py" "script.py"` 在 PowerShell 里是
       **字符串表达式**不是命令调用 —— 报 "表达式或语句中包含意外的标记"。必须带调用符 `&`。
       与 G6 那个 `-Command 'exit 2'` 的引号坑同源：命令文本要按宿主的 shell 语法写。

    ② PowerShell 不传播**原生子进程**的退出码：`& python script.py` 里脚本 exit 2，
       PowerShell 进程的退出码会被压成 1 ⇒ 引擎判不出"显式拒绝"（exit 2），
       规则静默失效。必须显式 `exit $LASTEXITCODE` 把子进程的码带出来。
       （PowerShell 脚本自己 `exit 2` 不受影响 —— 这条只影响"hook 里再起原生进程"的写法。）
    """
    if os.name == "nt":
        return '& "%s" "%s"; exit $LASTEXITCODE' % (python_bin, script)
    return '"%s" "%s"' % (python_bin, script)


def install(data_root):
    script = os.path.abspath(__file__)
    python_bin = os.environ.get("GRILL_GATE_PYTHON", "").strip() or sys.executable
    command = _hook_command(python_bin, script)

    path = _hooks_path(data_root)
    if not os.path.isdir(data_root):
        print("✗ 数据根不存在：%s" % data_root)
        print("  便携模式或自定义 --data-root 时，请显式指定：")
        print("  GRILL_GATE_ROOT=<数据根> python grill_gate.py --install")
        return 1

    hooks = _load_hooks(path)
    names = {_hook_name(t) for t in MANAGED_TOOLS}

    hooks = [h for h in hooks if not (isinstance(h, dict) and h.get("Name") in names)]
    for tool in MANAGED_TOOLS:
        hooks.append({
            "Name": _hook_name(tool),
            "Event": "PreToolUse",
            "MatchTool": tool,
            "Command": command,
            "Enabled": True,
            "TimeoutSeconds": 10,
        })
    _save_hooks(path, hooks)

    print("已写入 %s（%d 条规则）" % (path, len(MANAGED_TOOLS)))
    print("命令: %s" % command)
    print("")
    print("还差一步：设置环境变量后重启宿主（默认关闭，不设就一直放行）")
    print('  Windows:  $env:GRILL_GATE = "1"   # 或 setx GRILL_GATE 1')
    print("  POSIX:    export GRILL_GATE=1")
    print("")
    print("验证规则本身（不依赖宿主）: python \"%s\" --selftest" % script)
    return 0


def uninstall(data_root):
    path = _hooks_path(data_root)
    hooks = _load_hooks(path)
    names = {_hook_name(t) for t in MANAGED_TOOLS}
    kept = [h for h in hooks if not (isinstance(h, dict) and h.get("Name") in names)]
    removed = len(hooks) - len(kept)
    _save_hooks(path, kept)
    print("已从 %s 移除 %d 条 grill-gate 规则（其余 hook 未动）" % (path, removed))
    return 0


def main():
    args = sys.argv[1:]
    if "--selftest" in args:
        return _selftest()
    if "--install" in args:
        return install(_install_root())
    if "--uninstall" in args:
        return uninstall(_install_root())

    try:
        if not _enabled():
            return 0
        payload = read_payload()
        # 工具名由宿主注入（AgentHookEngine 的 HOOK_TOOL）；拿不到就只按路径判 ——
        # 路径参数只有文件写入类工具才有，所以"没工具名"不等于"一律放行"。
        tool_name = os.environ.get("HOOK_TOOL", "")
        block, lines = evaluate(extract_path(payload), tool_name, _data_root(),
                                extract_command(payload))
        if not block:
            return 0
        for line in lines:
            print(line)
        # 拒绝理由走 stderr：HookAIFunction 优先取 stderr 回给模型
        sys.stderr.write("\n".join(lines) + "\n")
        return 2
    except Exception:
        return 0


if __name__ == "__main__":
    sys.exit(main())
