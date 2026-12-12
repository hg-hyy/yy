#!/usr/bin/env python3
"""QA 工作区链接检查（2026-12-08，QA-ICM Phase 0 门禁）。

用途：校验 QA 周期文档里的**路径引用**是否都存在。两类来源都要查：

1. Markdown 链接：``[说明](../records/RUN-20261208-01/run.md)``
2. ``## Inputs`` 段里的反引号路径：``- Working: `../../_shared/quality-gates.md```
   —— 包括**表格形式**（这是原 icm-architect ``links.py`` 的已知漏洞：
   只认 ``-``/``*`` 列表行，表格里的 Inputs 完全不检查）。

跳过规则：
- ``Do NOT load`` 开头的行（那是"不要加载"的声明，不是引用）
- 代码围栏内的内容
- 目录 ``_vendor`` / ``_tests`` / ``.git`` / ``node_modules``
- http(s) / mailto / 纯锚点 / 模板占位（含 ``{`` ``}``）

退出码：0 = 无断链；1 = 有断链（**有断链就必须阻断**，不能只告警）。

用法：``python -I links.py <root>``
"""
import os
import re
import sys

# ★ 2026-12-12：Windows CI 的 stdout 是 cp1252，打印中文直接 UnicodeEncodeError ——
#   实测 GitHub Actions 上 qa-gates 自测全崩在 print("…（…）")，本地 cp936 永远绿。
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

SKIP_DIRS = {"_vendor", "_tests", ".git", "node_modules", ".workbuddy", "bin", "obj"}

# [说明](路径) —— 只取相对路径，忽略协议与纯锚点
MD_LINK = re.compile(r"\[[^\]]*\]\(([^)]+)\)")
# 反引号里的路径（`a/b.md`）
BACKTICK_PATH = re.compile(r"`([^`\n]+)`")


def _iter_markdown(root):
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS]
        for name in filenames:
            if name.lower().endswith(".md"):
                yield os.path.join(dirpath, name)


def _strip_fences(lines):
    """去掉 ``` 围栏内的行（围栏里的示例路径不该被当成真实引用）。"""
    in_fence = False
    for line in lines:
        if line.lstrip().startswith("```"):
            in_fence = not in_fence
            continue
        if not in_fence:
            yield line


def _inputs_lines(lines):
    """产出 ``## Inputs`` 段里的行（到下一个同级或更高级标题为止）。"""
    inside = False
    for line in lines:
        stripped = line.strip()
        if stripped.startswith("#"):
            level = len(stripped) - len(stripped.lstrip("#"))
            title = stripped[level:].strip().lower()
            if title.startswith("inputs"):
                inside = True
                continue
            if inside and level <= 2:
                inside = False
            continue
        if inside:
            yield line


def _looks_like_path(candidate):
    if not candidate or len(candidate) > 400:
        return False
    if candidate.startswith(("http://", "https://", "mailto:", "#", "tel:")):
        return False
    if "{" in candidate or "}" in candidate:      # 模板占位
        return False
    # 必须像路径：有扩展名或含分隔符
    return ("/" in candidate) or ("\\" in candidate) or ("." in os.path.basename(candidate))


def _normalise_ref(ref):
    ref = ref.strip().strip("<>")
    ref = ref.split("#", 1)[0].strip()          # 去掉锚点
    ref = ref.split(" ", 1)[0] if ref.startswith(("http", "mailto")) else ref
    return ref


def check(root):
    """返回断链列表 [(md 文件, 引用, 期望路径)]。"""
    broken = []
    for path in _iter_markdown(root):
        try:
            with open(path, encoding="utf-8") as handle:
                raw = handle.read()
        except OSError:
            continue

        lines = list(_strip_fences(raw.splitlines()))
        refs = []

        for line in lines:
            for match in MD_LINK.finditer(line):
                refs.append(match.group(1))

        for line in _inputs_lines(lines):
            if "do not load" in line.lower():
                continue
            for match in BACKTICK_PATH.finditer(line):
                refs.append(match.group(1))

        base = os.path.dirname(path)
        for ref in refs:
            ref = _normalise_ref(ref)
            if not _looks_like_path(ref):
                continue
            target = os.path.normpath(os.path.join(base, ref.replace("\\", os.sep)))
            if not os.path.exists(target):
                broken.append((path, ref, target))

    return broken


def main(argv):
    root = argv[1] if len(argv) > 1 else "."
    if not os.path.isdir(root):
        print(f"错误：{root} 不是目录")
        return 2

    broken = check(root)
    if not broken:
        print(f"links: OK（{root}）")
        return 0

    print(f"links: 发现 {len(broken)} 条断链（{root}）")
    for md, ref, target in broken:
        print(f"  - {os.path.relpath(md, root)} → {ref}（解析为 {target}）")
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
