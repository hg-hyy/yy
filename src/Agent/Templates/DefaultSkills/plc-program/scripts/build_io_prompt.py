#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""PLC IO 清单自检 + 提示词组装（plc-program skill 脚本）。

镜像产品代码（C# 为最终真源）：
  - ElectricalModule/Services/IoListBuilder.cs   IoListValidator / IoListExporter / MakeSymbol 规则
  - ElectricalModule/Services/Plc/SclPromptBuilder.cs  BuildTiaUserPrompt
  - ElectricalModule/tools/scl-cli/Program.cs    extract 子命令的产物与退出码约定

用法:
    python build_io_prompt.py --io io-list.json [--control "<控制要求 或 @文件>"] [--out 目录]

产物（写入 --out，默认 ./plc_io_out）:
    prompt.md      系统规则 + 用户提示词（可直接喂给任何模型）
    io-table.md    给 AI 的 IO 表
    tags.csv       TIA 变量表（UTF-8 BOM）
    io-issues.json IO 清单自检问题全量清单

退出码: 0=通过；5=存在 Error 级问题；2=用法/输入错误。
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import plc_common as pc  # noqa: E402

ERROR, WARNING, INFO = "Error", "Warning", "Info"
ANALOG_ADDR_RE = re.compile(r"A[IQ]W?\d*")

CONTROL_FALLBACK = ("（用户未提供。只实现最通用的启保停、急停和过载处理，"
                    "不要编造工艺顺序，缺少的信息用“需补充：…”注释标出。）")

IO_TABLE_HEADER = "| 符号名 | 地址 | 方向 | 触点 | 角色 | 说明 |"
IO_TABLE_SEP = "| :--- | :--- | :--- | :--- | :--- | :--- |"


class IoIssue:
    __slots__ = ("severity", "code", "message", "address", "symbol")

    def __init__(self, severity, code, message, address=None, symbol=None):
        self.severity, self.code, self.message = severity, code, message
        self.address, self.symbol = address, symbol


def validate_io(io):
    """镜像 IoListValidator.Validate。"""
    issues = []
    pts = io.active
    if not pts:
        issues.append(IoIssue(ERROR, "EMPTY", "没有启用的点位"))
        return issues

    # 符号名
    for p in pts:
        if not p.symbol:
            issues.append(IoIssue(ERROR, "SYMBOL_EMPTY", "%s 没有符号名" % p.address,
                                  p.address))
        elif p.symbol.upper() in pc.RESERVED:
            issues.append(IoIssue(ERROR, "SYMBOL_RESERVED",
                                  "符号名「%s」是 SCL 关键字或常用类型名" % p.symbol,
                                  p.address, p.symbol))
        elif not pc.SYMBOL_PATTERN.match(p.symbol):
            only_ascii_word = all(c.isalnum() or c == "_" for c in p.symbol)
            issues.append(IoIssue(
                WARNING if only_ascii_word else ERROR, "SYMBOL_CHARS",
                "符号名「%s」含非 ASCII 字符或非法字符：TIA 允许中文名，"
                "但建议用英文字母/数字/下划线，便于程序引用" % p.symbol,
                p.address, p.symbol))

    groups = {}
    for p in pts:
        if p.symbol:
            groups.setdefault(p.symbol.lower(), []).append(p)
    for key, g in groups.items():
        if len(g) > 1:
            issues.append(IoIssue(ERROR, "SYMBOL_DUP",
                                  "符号名「%s」重复：%s"
                                  % (g[0].symbol, "、".join(x.address for x in g)),
                                  None, g[0].symbol))

    # 地址
    for p in pts:
        bit = pc.try_parse_bit(p.address)
        if bit is None:
            issues.append(IoIssue(ERROR, "ADDR_INVALID",
                                  "「%s」的地址「%s」不是合法的位地址（如 %%I0.0）"
                                  % (p.symbol, p.address), p.address, p.symbol))
            continue
        if p.direction == "Input" and bit[1] != "I":
            issues.append(IoIssue(ERROR, "DIR_MISMATCH",
                                  "「%s」是输入点，但地址 %s 是输出区"
                                  % (p.symbol, bit), p.address, p.symbol))
        if p.direction == "Output" and bit[1] != "Q":
            issues.append(IoIssue(ERROR, "DIR_MISMATCH",
                                  "「%s」是输出点，但地址 %s 是输入区"
                                  % (p.symbol, bit), p.address, p.symbol))

    addr_groups = {}
    for p in pts:
        if pc.try_parse_bit(p.address) is not None:
            addr_groups.setdefault(p.address, []).append(p)
    for key, g in addr_groups.items():
        if len(g) > 1:
            issues.append(IoIssue(ERROR, "ADDR_DUP",
                                  "地址 %s 被多个点位使用：%s"
                                  % (key, "、".join(x.symbol for x in g)), key))

    # 触点性质：直接决定程序里信号电平的含义
    for p in pts:
        if p.direction != "Input":
            continue
        if p.role in ("EStop", "Stop", "Start", "Overload") and not p.contact:
            issues.append(IoIssue(WARNING, "CONTACT_UNKNOWN",
                                  "「%s」触点性质（NC/NO）未知，程序无法确定信号电平含义"
                                  % p.symbol, p.address, p.symbol))
        if p.role == "EStop" and p.contact == "NO":
            issues.append(IoIssue(WARNING, "ESTOP_NO",
                                  "急停「%s」以常开触点接入：断线时无法被发现，"
                                  "急停通常应使用常闭触点" % p.symbol, p.address, p.symbol))
        if p.role == "Overload" and p.contact == "NO":
            issues.append(IoIssue(WARNING, "OVERLOAD_NO",
                                  "过载信号「%s」以常开触点接入，请确认设计意图"
                                  % p.symbol, p.address, p.symbol))

    unconfirmed = sum(1 for p in pts if not p.confirmed)
    if unconfirmed > 0:
        issues.append(IoIssue(ERROR, "UNCONFIRMED",
                              "还有 %d 个点位未确认（草稿地址是按通道号推算的，必须对照硬件组态核对）"
                              % unconfirmed))
    return issues


def safety_circuits(io):
    """镜像 ExtractPlcIoContext 的 SafetyCircuits 推导。"""
    out = []
    for p in io.active:
        if p.direction == "Input" and p.role in ("EStop", "Overload"):
            contact = "触点性质未知" if not p.contact else p.contact + " 接入"
            out.append("%s → %s（%s）" % (p.device, p.address, contact))
    return out


def to_prompt_table(io):
    """镜像 IoListExporter.ToPromptTable。"""
    lines = [IO_TABLE_HEADER, IO_TABLE_SEP]
    for p in sorted(io.active, key=lambda p: (0 if p.direction == "Input" else 1, p.address)):
        lines.append("| %s | %s | %s | %s | %s | %s |" % (
            p.symbol, p.address, "输入" if p.direction == "Input" else "输出",
            p.contact if p.contact else "-", p.role if p.role else "-",
            pc.esc(p.comment)))
    return "\n".join(lines).rstrip()


def to_tia_csv(io, tag_table_name="Default tag table"):
    """镜像 IoListExporter.ToTiaCsv。"""
    lines = ["Name,Path,Data Type,Logical Address,Comment,Hmi Visible,Hmi Accessible,Hmi Writeable"]
    for p in io.active:
        lines.append(",".join([
            pc.csv_quote(p.symbol), pc.csv_quote(tag_table_name), pc.csv_quote(p.data_type),
            pc.csv_quote(p.address), pc.csv_quote(p.comment), "True", "True", "True"]))
    return "\n".join(lines) + "\n"


def build_user_prompt(io, io_table, control):
    """镜像 SclPromptBuilder.BuildTiaUserPrompt。"""
    parts = []
    parts.append("# 控制器: %s（目标平台：%s）" % (io.controller_type, io.target_platform))
    parts.append("")
    parts.append("## IO 清单（已由工程师确认，只能使用这里的符号）")
    parts.append(io_table)
    safety = safety_circuits(io)
    if safety:
        parts.append("")
        parts.append("## 安全相关输入")
        parts.extend("- %s" % s for s in safety)
    parts.append("")
    parts.append("## 控制要求")
    parts.append(control if control.strip() else CONTROL_FALLBACK)
    parts.append("")
    parts.append("请生成完整的 SCL 程序。")
    return "\n".join(parts)


def main():
    ap = argparse.ArgumentParser(description="IO 清单自检 + SCL 提示词组装")
    ap.add_argument("--io", required=True, help="io-list.json")
    ap.add_argument("--control", default="",
                    help="控制要求文本；@前缀表示从文件读取。缺省用清单里的 ControlRequirements")
    ap.add_argument("--out", default="plc_io_out", help="输出目录（默认 ./plc_io_out）")
    args = ap.parse_args()

    try:
        io = pc.load_io_list(args.io)
    except Exception as ex:  # noqa: BLE001
        pc.die("io-list.json 读取失败: %s" % ex)

    control = io.control_requirements
    if args.control:
        control = (open(args.control[1:], "r", encoding="utf-8-sig").read()
                   if args.control.startswith("@") else args.control)

    issues = validate_io(io)

    # 模拟量字通道（AIW/AQW 记法）的 ADDR_INVALID 是预期，不当硬错误（与 scl-cli 一致）
    expected_analog = [i for i in issues
                       if i.code == "ADDR_INVALID" and ANALOG_ADDR_RE.search(i.message or "")]
    unexpected = [i for i in issues if i not in expected_analog]
    for i in unexpected:
        if i.severity == ERROR:
            print("   ✗ [%s] %s" % (i.code, i.message))
        else:
            print("   · [%s] %s" % (i.code, i.message))
    if expected_analog:
        print("   ℹ %d 个模拟量字通道地址（AIW/AQW 记法）按预期不在位地址校验范围，需人工核对"
              % len(expected_analog))

    io_table = to_prompt_table(io)
    user_prompt = build_user_prompt(io, io_table, control)

    os.makedirs(args.out, exist_ok=True)
    # 系统规则：skill 自带的 references/tia-scl-rules.md（与产品 plc_tia_scl.md 同源）
    rules_path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                              "references", "tia-scl-rules.md")
    rules = ""
    if os.path.exists(rules_path):
        with open(rules_path, "r", encoding="utf-8") as f:
            rules = f.read()
    else:
        print("   ⚠ 未找到 references/tia-scl-rules.md，prompt.md 只含用户提示词", file=sys.stderr)

    with open(os.path.join(args.out, "prompt.md"), "w", encoding="utf-8") as f:
        f.write("# 系统提示词（references/tia-scl-rules.md，与产品 plc_tia_scl.md 同源）\n\n")
        f.write(rules)
        f.write("\n\n# 用户提示词（build_io_prompt.py 原样拼装）\n\n")
        f.write(user_prompt)
    with open(os.path.join(args.out, "io-table.md"), "w", encoding="utf-8") as f:
        f.write(io_table + "\n")
    with open(os.path.join(args.out, "tags.csv"), "w", encoding="utf-8-sig") as f:
        f.write(to_tia_csv(io))
    with open(os.path.join(args.out, "io-issues.json"), "w", encoding="utf-8") as f:
        json.dump([{"severity": i.severity, "code": i.code, "message": i.message,
                    "address": i.address, "symbol": i.symbol} for i in issues],
                  f, ensure_ascii=False, indent=2)

    n_in = sum(1 for p in io.active if p.direction == "Input")
    n_out = sum(1 for p in io.active if p.direction == "Output")
    print("\n── IO 清单：输入 %d｜输出 %d" % (n_in, n_out))
    print(io_table)
    print("\n产物：%s\\prompt.md | io-table.md | tags.csv | io-issues.json"
          % os.path.abspath(args.out))

    hard_errors = sum(1 for i in unexpected if i.severity == ERROR)
    if hard_errors:
        print("\n✗ IO 清单存在 %d 个 Error 级问题，修正前不要生成程序。" % hard_errors)
        sys.exit(5)
    if any(not p.confirmed for p in io.active):
        print("\n⚠ 存在未确认点位：地址按通道号推算，生成前必须经工程师对照硬件组态确认。")
    sys.exit(0)


if __name__ == "__main__":
    main()
