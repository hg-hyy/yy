#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""PLC SCL 静态检查（plc-program skill 脚本）。

镜像产品 SclStaticValidator.Validate / BuildRetryMessage
（src/ElectricalModule/Services/SclStaticValidator.cs，C# 为最终真源）。

用法:
    python validate_scl.py --scl program.scl --io io-list.json \
        [--known "FB_Old,FB_Old_DB"] [--report report.json] [--retry-message retry.md]

退出码: 0=通过；4=有 Error；2=用法/输入错误。
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import plc_common as pc  # noqa: E402

# ── 规则表（与 SclStaticValidator 逐条对应）─────────────────────────────

DIALECT_CHECKS = [
    (r"\bPROGRAM\b|\bEND_PROGRAM\b", "CODESYS_PROGRAM",
     "TIA 的 SCL 不支持 PROGRAM，应使用 ORGANIZATION_BLOCK（主程序）或 FUNCTION_BLOCK"),
    (r"\bVAR_GLOBAL\b", "CODESYS_GLOBAL",
     "TIA 的 SCL 源文件不能声明全局变量 VAR_GLOBAL：全局 IO 变量在 PLC 变量表中定义，程序里用 \"符号名\" 引用"),
    (r"\bAT\s+%", "CODESYS_AT",
     "TIA 不支持用 AT %I0.0 声明变量到绝对地址：请在 PLC 变量表中定义，程序里用 \"符号名\" 引用"),
    (r"\{\s*attribute\b", "CODESYS_ATTRIBUTE", "出现 Codesys 的 {attribute ...} 语法，TIA 不支持"),
    (r"\bADR\s*\(|\bTHIS\^|\bREFERENCE\s+TO\b", "CODESYS_POINTER",
     "出现 Codesys 的指针/引用写法（ADR、THIS^、REFERENCE TO），TIA 不支持"),
]

BARE_FB_CALL = re.compile(r"(?<![\w#.\"])(TON|TOF|TP|CTU|CTD|CTUD|R_TRIG|F_TRIG)\s*\(")
HEADER_RE = re.compile(
    r"\b(ORGANIZATION_BLOCK|FUNCTION_BLOCK|FUNCTION|DATA_BLOCK)\b\s+"
    r"(?:\"([^\"\r\n]+)\"|([A-Za-z_]\w*))")
PAIRS = [
    ("ORGANIZATION_BLOCK", "END_ORGANIZATION_BLOCK"), ("FUNCTION_BLOCK", "END_FUNCTION_BLOCK"),
    ("FUNCTION", "END_FUNCTION"), ("DATA_BLOCK", "END_DATA_BLOCK"),
    ("IF", "END_IF"), ("CASE", "END_CASE"), ("FOR", "END_FOR"),
    ("WHILE", "END_WHILE"), ("REPEAT", "END_REPEAT"), ("REGION", "END_REGION"),
]
VAR_COUNT_RE = re.compile(r"\bVAR(?:_INPUT|_OUTPUT|_IN_OUT|_TEMP|_GLOBAL|_STAT)?\b")
LOCALS_RE = re.compile(r"\bVAR(?:_[A-Z_]+)?\b(.*?)\bEND_VAR\b", re.S)
LOCAL_REF_RE = re.compile(r"(?<!\w)#([A-Za-z_]\w*)")
QUOTED_RE = re.compile(r"\"([^\"\r\n]+)\"")
ABS_ADDR_RE = re.compile(r"%[IQ]X?\d+\.[0-7]\b")
WORD_ADDR_RE = re.compile(r"%[IQ][BWD]\d+")

ERROR, WARNING, INFO = "Error", "Warning", "Info"


class Finding:
    __slots__ = ("severity", "code", "message", "line")

    def __init__(self, severity, code, message, line=0):
        self.severity, self.code, self.message, self.line = severity, code, message, line


def strip_code(raw):
    """注释与单引号字符串 → 等长空白（长度与行号不变）。"""
    return re.sub(r"\(\*.*?\*\)|//[^\r\n]*|'(?:[^'\r\n]|'')*'",
                  lambda m: pc.blank(m.group(0)), raw, flags=re.S)


def parse_locals(clean):
    locals_ = set()
    for sec in LOCALS_RE.finditer(clean):
        for stmt in sec.group(1).split(";"):
            idx = stmt.find(":")
            if idx <= 0:
                continue
            left = re.sub(r"\{[^}]*\}", " ", stmt[:idx])
            left = re.sub(r"^\s*(CONSTANT|RETAIN|NON_RETAIN)\b", "", left)
            for part in left.split(","):
                n = part.strip()
                if re.match(r"^[A-Za-z_]\w*$", n):
                    locals_.add(n)
    return locals_


class Usage:
    __slots__ = ("reads", "not_reads", "writes")

    def __init__(self):
        self.reads = self.not_reads = self.writes = 0


def validate(code, io, extra_known=()):
    """镜像 SclStaticValidator.Validate，返回 Finding 列表（顺序与 C# 一致）。"""
    findings = []
    raw = code or ""
    clean = strip_code(raw)

    def add(sev, code_, msg, index=-1):
        findings.append(Finding(sev, code_, msg,
                                pc.line_of(raw, index) if index >= 0 else 0))

    # ───── 1. 结构完整性 ─────
    open_comments = len(re.findall(r"\(\*", raw))
    close_comments = len(re.findall(r"\*\)", raw))
    if open_comments != close_comments:
        add(ERROR, "COMMENT_UNBALANCED",
            "块注释 (* 与 *) 数量不一致（%d 个 vs %d 个），输出可能被截断"
            % (open_comments, close_comments))

    declared = {k for k in extra_known}
    declared_ci = {k.lower() for k in extra_known}
    headers = list(HEADER_RE.finditer(clean))
    for h in headers:
        name = h.group(2) if h.group(2) is not None else h.group(3)
        declared.add(name)
        declared_ci.add(name.lower())

    if not headers:
        add(ERROR, "NO_BLOCK",
            "没有找到 ORGANIZATION_BLOCK / FUNCTION_BLOCK / FUNCTION 定义，不是 TIA 可导入的 SCL 源文件")
    elif any(h.group(1) != "DATA_BLOCK" for h in headers) and not re.search(r"\bBEGIN\b", clean):
        add(ERROR, "NO_BEGIN", "块定义缺少 BEGIN，程序主体不完整")

    for open_kw, close_kw in PAIRS:
        o = len(re.findall(r"\b%s\b" % open_kw, clean))
        c = len(re.findall(r"\b%s\b" % close_kw, clean))
        if o != c:
            add(ERROR, "UNBALANCED",
                "%s 与 %s 数量不一致（%d 个 vs %d 个）：输出可能被截断或写错"
                % (open_kw, close_kw, o, c))

    var_open = len(VAR_COUNT_RE.findall(clean))
    var_close = len(re.findall(r"\bEND_VAR\b", clean))
    if var_open != var_close:
        add(ERROR, "UNBALANCED",
            "VAR 段与 END_VAR 数量不一致（%d 个 vs %d 个）" % (var_open, var_close))

    # ───── 2. 方言：混入 Codesys 写法 ─────
    for pattern, code_, message in DIALECT_CHECKS:
        m = re.search(pattern, clean)
        if m:
            add(ERROR, code_, message, m.start())

    for m in BARE_FB_CALL.finditer(clean):
        add(ERROR, "FB_NO_INSTANCE",
            "%s(...) 没有实例：定时器、计数器、边沿检测必须声明实例（如 timer : TON_TIME;）后用 #timer(...) 调用"
            % m.group(1), m.start())

    # ───── 3. 局部变量 ─────
    locals_ci = {n.lower() for n in parse_locals(clean)}
    reported_locals = set()
    for m in LOCAL_REF_RE.finditer(clean):
        name = m.group(1)
        if name.lower() not in locals_ci and name.lower() not in reported_locals:
            reported_locals.add(name.lower())
            add(ERROR, "LOCAL_UNDECLARED",
                "局部变量 #%s 没有在 VAR 段中声明" % name, m.start())

    # ───── 4. 对 IO 清单的引用 ─────
    active = io.active
    io_by_symbol = {}
    for p in active:
        if p.symbol and p.symbol.lower() not in io_by_symbol:
            io_by_symbol[p.symbol.lower()] = p

    usage = {id(p): Usage() for p in io_by_symbol.values()}
    unknown = {}
    for m in QUOTED_RE.finditer(clean):
        name = m.group(1)
        if name.lower() in declared_ci:
            continue
        point = io_by_symbol.get(name.lower())
        if point is None:
            if name not in unknown:
                unknown[name] = m.start()
            continue
        if name != point.symbol:
            add(WARNING, "NAME_CASE",
                "\"%s\" 与 IO 清单中的「%s」大小写不同，请保持一致" % (name, point.symbol),
                m.start())
        after = clean[m.end():min(len(clean), m.end() + 8)]
        before = clean[max(0, m.start() - 12):m.start()]
        u = usage[id(point)]
        if re.match(r"^\s*:=", after):
            u.writes += 1
        else:
            u.reads += 1
            if re.search(r"\bNOT\s+$", before):
                u.not_reads += 1

    io_names = list(io_by_symbol.keys())
    for name, index in unknown.items():
        if len(name) >= 4:
            near = None
            near_d = 3
            for n in io_names:
                d = pc.levenshtein(name.lower(), n)
                if d <= 2 and d < near_d:
                    near, near_d = n, d
            near = io_by_symbol[near].symbol if near else None
        else:
            near = None
        if near is not None:
            add(ERROR, "SYMBOL_TYPO",
                "\"%s\" 不在 IO 清单中，疑似拼错，是否应为 \"%s\"？" % (name, near), index)
        else:
            add(WARNING, "SYMBOL_UNKNOWN",
                "\"%s\" 不在 IO 清单中，也不是本次生成的块；如果它是工程里已有的块/DB，请加入已知符号，否则 TIA 编译会失败"
                % name, index)

    # PLC 变量必须带双引号，否则 TIA 会把它当成未声明的局部变量
    no_quotes = re.sub(r"\"[^\"\r\n]*\"", lambda m: pc.blank(m.group(0)), clean)
    for p in io_by_symbol.values():
        if p.symbol.lower() in locals_ci:
            continue
        m = re.search(r"(?<![\w#.])%s(?!\w)" % re.escape(p.symbol), no_quotes, re.IGNORECASE)
        if m:
            add(ERROR, "TAG_UNQUOTED",
                "IO 符号 %s 没有加双引号：TIA 中引用 PLC 变量必须写成 \"%s\"" % (p.symbol, p.symbol),
                m.start())

    # ───── 5. 绝对地址 ─────
    seen_addr = set()
    for m in ABS_ADDR_RE.finditer(clean):
        a = pc.try_parse_bit(m.group(0))
        if a is None or a in seen_addr:
            continue
        seen_addr.add(a)
        point = next((p for p in active if p.address == a), None)
        if point is None:
            add(ERROR, "ADDR_UNKNOWN", "程序使用了 IO 清单之外的地址 %s" % a, m.start())
        else:
            add(WARNING, "ADDR_ABSOLUTE",
                "直接使用了绝对地址 %s，清单中已有符号名「%s」，建议改用符号名" % (a, point.symbol),
                m.start())
    word_addr = WORD_ADDR_RE.search(clean)
    if word_addr:
        add(WARNING, "ADDR_WORD",
            "程序使用了字/双字地址 %s，本次 IO 清单只包含位地址，请人工核对" % word_addr.group(0),
            word_addr.start())

    # ───── 6. 读写与安全信号 ─────
    if all(u.reads + u.writes == 0 for u in usage.values()):
        add(ERROR, "NO_IO_USED", "程序没有引用 IO 清单中的任何符号")

    for p in io_by_symbol.values():
        u = usage[id(p)]
        if p.direction == "Input" and u.writes > 0:
            add(ERROR, "WRITE_INPUT",
                "输入 \"%s\"（%s）被赋值：输入点不能在程序中写入" % (p.symbol, p.address))
        if p.direction == "Output" and u.writes >= 3:
            add(WARNING, "MULTI_WRITE",
                "输出 \"%s\" 在 %d 处被赋值，请确认没有互相覆盖" % (p.symbol, u.writes))
        if p.direction == "Input" and p.role in ("EStop", "Overload") and u.reads == 0:
            add(ERROR, "SAFETY_UNUSED",
                "安全相关输入 \"%s\"（%s）没有在程序中使用" % (p.symbol, p.role))
        elif p.direction == "Input" and p.role in ("Start", "Stop") and u.reads == 0:
            add(WARNING, "INPUT_UNUSED",
                "输入 \"%s\"（%s）没有在程序中使用" % (p.symbol, p.role))
        if p.direction == "Output" and p.role in ("Coil", "Indicator", "Valve", "Alarm") \
                and u.writes == 0:
            add(WARNING, "OUTPUT_UNUSED", "输出 \"%s\" 从未被赋值" % p.symbol)
        # 极性不能靠语法判断，只列出来让人核对
        if p.direction == "Input" and p.role in ("EStop", "Overload", "Stop") \
                and u.reads > 0 and p.contact:
            meaning = "TRUE=回路完好，FALSE=已动作" if p.contact == "NC" else "TRUE=已动作"
            add(INFO, "POLARITY",
                "%s（%s 接入，%s）被读取 %d 次，其中 %d 次带 NOT——请核对每处的极性是否与接线一致"
                % (p.symbol, p.contact, meaning, u.reads, u.not_reads))
    return findings


def to_feedback(findings, max_items=25):
    """镜像 SclValidationResult.ToFeedback。"""
    sev_rank = {ERROR: 0, WARNING: 1, INFO: 2}
    lines = []
    for f in sorted((f for f in findings if f.severity != INFO),
                    key=lambda f: sev_rank[f.severity]):
        head = "第 %d 行：" % f.line if f.line > 0 else " "
        lines.append("- [%s]%s%s" % ("错误" if f.severity == ERROR else "警告", head, f.message))
    if len(lines) > max_items:
        extra = len(lines) - max_items
        lines = lines[:max_items]
        lines.append("- …另有 %d 条未列出" % extra)
    return "\n".join(lines)


def prompt_table(io):
    """镜像 IoListExporter.ToPromptTable（Ordinal 排序）。"""
    lines = ["| 符号名 | 地址 | 方向 | 触点 | 角色 | 说明 |",
             "| :--- | :--- | :--- | :--- | :--- | :--- |"]
    for p in sorted(io.active, key=lambda p: (0 if p.direction == "Input" else 1, p.address)):
        lines.append("| %s | %s | %s | %s | %s | %s |" % (
            p.symbol, p.address, "输入" if p.direction == "Input" else "输出",
            p.contact if p.contact else "-", p.role if p.role else "-",
            pc.esc(p.comment)))
    return "\n".join(lines).rstrip()


def build_retry_message(io_table, previous_code, findings):
    """镜像 SclStaticValidator.BuildRetryMessage。"""
    return ("你上一次生成的 SCL 程序未通过静态检查，请逐条修正后重新输出完整的程序"
            "（仍然只输出一个 ```scl 代码块，不要解释）。\n\n"
            "【IO 清单（只能使用这里的符号）】\n%s\n\n"
            "【检查结果】\n%s\n\n"
            "【上一次的程序】\n%s\n" % (io_table, to_feedback(findings), previous_code))


def main():
    ap = argparse.ArgumentParser(description="TIA SCL 静态检查（镜像 SclStaticValidator）")
    ap.add_argument("--scl", required=True, help="待检查的 .scl 文件")
    ap.add_argument("--io", required=True, help="io-list.json")
    ap.add_argument("--known", default="",
                    help="工程里已有的块/DB 名称，逗号分隔（加入已知符号）")
    ap.add_argument("--report", help="JSON 报告输出路径")
    ap.add_argument("--retry-message", dest="retry_message",
                    help="把修正提示词（含检查结果与上一次代码）写入该文件")
    args = ap.parse_args()

    try:
        io = pc.load_io_list(args.io)
    except Exception as ex:  # noqa: BLE001
        pc.die("io-list.json 读取失败: %s" % ex)
    try:
        with open(args.scl, "r", encoding="utf-8-sig") as f:
            code = f.read()
    except OSError as ex:
        pc.die("SCL 文件读取失败: %s" % ex)

    known = [k.strip() for k in args.known.split(",") if k.strip()]
    findings = validate(code, io, known)

    for f in findings:
        mark = {ERROR: "✗", WARNING: "⚠", INFO: "·"}[f.severity]
        line = "第 %d 行 " % f.line if f.line > 0 else ""
        print("   %s %s[%s] %s" % (mark, line, f.code, f.message))
    warn_count = sum(1 for f in findings if f.severity == WARNING)
    err_count = sum(1 for f in findings if f.severity == ERROR)
    print("\n── 静态检查：错误 %d｜警告 %d｜提示 %d"
          % (err_count, warn_count, len(findings) - err_count - warn_count))

    if args.report:
        with open(args.report, "w", encoding="utf-8") as f:
            json.dump({
                "file": os.path.basename(args.scl),
                "hasErrors": err_count > 0,
                "errors": err_count,
                "warnings": warn_count,
                "findings": [{"severity": f.severity, "code": f.code,
                              "message": f.message, "line": f.line} for f in findings],
            }, f, ensure_ascii=False, indent=2)

    if args.retry_message and err_count > 0:
        with open(args.retry_message, "w", encoding="utf-8") as f:
            f.write(build_retry_message(prompt_table(io), code, findings))
        print("修正提示词已写入: %s" % args.retry_message)

    sys.exit(4 if err_count > 0 else 0)


if __name__ == "__main__":
    main()
