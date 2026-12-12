# -*- coding: utf-8 -*-
"""只在**注释**里把全角标点换成半角。

背景：用户的编辑器对「全角标点可能被误读成 ASCII」发告警（U+FF08/U+FF09/U+FF1A/U+FF0C/U+FF0B...）。
本地 dotnet build / .NET 分析器都不产出这条告警（全盘搜过 SDK、VS、扩展目录都没有该资源串），
说明它来自编辑器侧的 lint。代码里保留全角等于每条注释都报一次，所以这里只改注释、不动字符串与代码。

用法: python build/normalize-cs-comments.py <file...>
"""
import sys

MAP = {
    "\uff08": "(",   # （
    "\uff09": ")",   # ）
    "\uff1a": ":",   # ：
    "\uff0c": ",",   # ，
    "\u3001": ",",   # 、
    "\uff1b": ";",   # ；
    "\uff01": "!",   # ！
    "\uff1f": "?",   # ？
    "\u300c": '"',   # 「
    "\u300d": '"',   # 」
    "\uff05": "%",   # ％
    "\uff1d": "=",   # ＝
    "\u3002": ".",   # 。
    "\uff0e": ".",   # ．
    "\uff03": "#",   # ＃
    "\uff06": "&",   # ＆
    "\uff0a": "*",   # ＊
    "\uff0b": "+",   # ＋
    "\uff0d": "-",   # －
    "\uff0f": "/",   # ／
    "\uff1c": "<",   # ＜
    "\uff1e": ">",   # ＞
    "\uff5e": "~",   # ～
    "\u3000": " ",   # 全角空格
}

def convert(text: str) -> str:
    out = []
    i, n = 0, len(text)
    state = "code"      # code | line_comment | block_comment | string | char | verbatim
    while i < n:
        c = text[i]
        nxt = text[i + 1] if i + 1 < n else ""

        if state == "code":
            if c == "/" and nxt == "/":
                state = "line_comment"; out.append(c); out.append(nxt); i += 2; continue
            if c == "/" and nxt == "*":
                state = "block_comment"; out.append(c); out.append(nxt); i += 2; continue
            if c == "@" and nxt == '"':
                state = "verbatim"; out.append(c); out.append(nxt); i += 2; continue
            if c == "$" and nxt == '"':
                state = "string"; out.append(c); out.append(nxt); i += 2; continue
            if c == '"':
                state = "string"; out.append(c); i += 1; continue
            if c == "'":
                state = "char"; out.append(c); i += 1; continue
            out.append(c); i += 1; continue

        if state == "line_comment":
            if c == "\n":
                state = "code"; out.append(c); i += 1; continue
            out.append(MAP.get(c, c)); i += 1; continue

        if state == "block_comment":
            if c == "*" and nxt == "/":
                state = "code"; out.append(c); out.append(nxt); i += 2; continue
            out.append(MAP.get(c, c)); i += 1; continue

        if state == "verbatim":
            if c == '"' and nxt == '"':
                out.append(c); out.append(nxt); i += 2; continue
            if c == '"':
                state = "code"; out.append(c); i += 1; continue
            out.append(c); i += 1; continue

        if state == "string":
            if c == "\\":
                out.append(c); out.append(nxt); i += 2; continue
            if c == '"':
                state = "code"; out.append(c); i += 1; continue
            out.append(c); i += 1; continue

        if state == "char":
            if c == "\\":
                out.append(c); out.append(nxt); i += 2; continue
            if c == "'":
                state = "code"; out.append(c); i += 1; continue
            out.append(c); i += 1; continue

    return "".join(out)


total = 0
for path in sys.argv[1:]:
    with open(path, encoding="utf-8", newline="") as f:
        src = f.read()
    new = convert(src)
    if new != src:
        with open(path, "w", encoding="utf-8", newline="") as f:
            f.write(new)
        changed = sum(1 for a, b in zip(src, new) if a != b) + abs(len(src) - len(new))
        total += 1
        print(f"converted {changed:4d} chars  {path}")
print(f"files changed: {total}")
