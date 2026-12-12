#!/usr/bin/env python3
r"""QA 工作区引文检查（2026-12-08，QA-ICM Phase 0 门禁）。

用途：文档里引用"原文"时，必须能在**源文件**里找到那句话。找不到 = 编的。

约定（写在文档 frontmatter 里）：

```
---
source: ../../../PRDocuments/需求文档.md
---
## Quotes
> 用户必须能用手机号登录。
> 连续输错 5 次锁定 30 分钟。
```

检查：`## Quotes` 段里每一行 `> ...` 都必须出现在 `source` 指定文件的正文里
（按归一化后的子串匹配）。

★★ 归一化是本脚本的核心（原 icm-architect 的 ``quotes.py`` 用 ``[^a-z0-9]``，
中文会被整句抹成空串，于是**任何中文引文都能通过**——这是 P0 假绿）：

1. ``unicodedata.normalize("NFKC", s)`` —— 全角/半角、兼容字符统一；
2. 去掉弯引号（``’`` → ``'`` 再去掉），避免"引号不同"误判；
3. ``re.sub(r"[^\w]+", " ", s, flags=re.UNICODE)`` —— **``\w`` 在 Unicode 下包含 CJK**，
   所以中文保留；``[^a-z0-9]`` 那种写法会把中文全删掉；
4. 压空格。

退出码：0 = 全部命中；1 = 有引文在源文里找不到（阻断）。

用法：``python -I quotes.py <root>``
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
import unicodedata

SKIP_DIRS = {"_vendor", "_tests", ".git", "node_modules", ".workbuddy", "bin", "obj"}


def norm(text):
    """归一化：NFKC → 小写 → 去引号 → 非 \\w 压成空格 → 压空格。"""
    if not text:
        return ""
    text = unicodedata.normalize("NFKC", text).lower()
    text = text.replace("\u2019", "'").replace("'", "")
    text = re.sub(r"[^\w]+", " ", text, flags=re.UNICODE)
    return re.sub(r"\s+", " ", text).strip()


def _read(path):
    try:
        with open(path, encoding="utf-8") as handle:
            return handle.read()
    except OSError:
        return None


def _frontmatter_value(text, key):
    """从 YAML frontmatter 里取一个标量值（不引第三方库）。"""
    if not text.startswith("---"):
        return None
    end = text.find("\n---", 3)
    if end < 0:
        return None
    for line in text[3:end].splitlines():
        if ":" not in line:
            continue
        name, _, value = line.partition(":")
        if name.strip().lower() == key:
            return value.strip().strip("\"'")
    return None


def _quotes_block(text):
    """取 ``## Quotes`` 段里的引用行（去掉 ``>`` 前缀）。"""
    out, inside, in_fence = [], False, False
    for line in text.splitlines():
        stripped = line.strip()
        if stripped.startswith("```"):
            in_fence = not in_fence
            continue
        if in_fence:
            continue
        if stripped.startswith("#"):
            level = len(stripped) - len(stripped.lstrip("#"))
            title = stripped[level:].strip().lower()
            if title.startswith("quotes"):
                inside = True
                continue
            if inside and level <= 2:
                inside = False
            continue
        if inside and stripped.startswith(">"):
            body = stripped.lstrip(">").strip()
            if body:
                out.append(body)
    return out


def check(root):
    """返回 [(md 文件, 引文, 原因)]。"""
    problems = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS]
        for name in filenames:
            if not name.lower().endswith(".md"):
                continue
            path = os.path.join(dirpath, name)
            text = _read(path)
            if text is None:
                continue

            quotes = _quotes_block(text)
            if not quotes:
                continue

            source_ref = _frontmatter_value(text, "source")
            if not source_ref:
                problems.append((path, quotes[0], "有 ## Quotes 但 frontmatter 没有 source"))
                continue

            source_path = os.path.normpath(
                os.path.join(os.path.dirname(path), source_ref.replace("\\", os.sep)))
            source_text = _read(source_path)
            if source_text is None:
                problems.append((path, quotes[0], f"source 指向的文件不存在：{source_ref}"))
                continue

            haystack = norm(source_text)
            for quote in quotes:
                needle = norm(quote)
                if not needle:
                    # 归一化后为空 ⇒ 无法验证。★ 必须判失败：这正是原脚本"中文全通过"的成因
                    problems.append((path, quote, "归一化后为空（无法验证，按失败处理）"))
                elif needle not in haystack:
                    problems.append((path, quote, "源文里找不到这句"))

    return problems


def main(argv):
    root = argv[1] if len(argv) > 1 else "."
    if not os.path.isdir(root):
        print(f"错误：{root} 不是目录")
        return 2

    problems = check(root)
    if not problems:
        print(f"quotes: OK（{root}）")
        return 0

    print(f"quotes: 发现 {len(problems)} 条问题（{root}）")
    for md, quote, reason in problems:
        print(f"  - {os.path.relpath(md, root)}：{reason}｜引文：{quote[:60]}")
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
