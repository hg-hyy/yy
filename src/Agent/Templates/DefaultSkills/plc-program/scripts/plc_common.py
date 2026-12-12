#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""plc-program skill 共享helper：IO 清单读取/地址口径/转义。

镜像产品代码（C# 为最终真源）：
  - Core/Models/ElectricalModel.cs        IoAddress / IoPoint / IoList
  - ElectricalModule/Services/IoModels.cs IoAddress.TryParseBit / IsWordAddress / NormalizeOrKeep
  - ElectricalModule/Services/IoListBuilder.cs  IoListValidator.RESERVED / IoListExporter.Esc/Csv
"""
from __future__ import annotations

import json
import re
import sys

# ── IO 地址口径（IoAddress）─────────────────────────────────────────────

_BIT_RE = re.compile(r"^%?\s*([IQEA])X?\s*(\d+)\s*\.\s*([0-7])$", re.IGNORECASE)
_WORD_RE = re.compile(r"^%?\s*[IQEAM][BWD]\s*\d+$", re.IGNORECASE)


def try_parse_bit(text):
    """返回归一化 '%I0.0'（E→I、A→Q）；不是位地址返回 None。"""
    if text is None:
        return None
    m = _BIT_RE.match(str(text).strip())
    if not m:
        return None
    area = m.group(1).upper()
    if area == "E":
        area = "I"
    elif area == "A":
        area = "Q"
    return "%%%s%s.%s" % (area, int(m.group(2)), int(m.group(3)))


def is_word_address(text):
    return bool(text) and bool(_WORD_RE.match(str(text).strip()))


def normalize_or_keep(text):
    bit = try_parse_bit(text)
    if bit:
        return bit
    return ("" if text is None else str(text)).strip()


# ── IoList 读取（PascalCase，兼容 camelCase 与数字枚举）─────────────────

def _get(d, *names, default=None):
    for n in names:
        if isinstance(d, dict) and n in d and d[n] is not None:
            return d[n]
    return default


def parse_direction(value):
    """Input→'Input'；Output→'Output'；无法识别返回 None。"""
    if value is None:
        return None
    s = str(value).strip().lower()
    if s in ("input", "0", "i", "输入", "e"):
        return "Input"
    if s in ("output", "1", "q", "输出", "a"):
        return "Output"
    return None


class IoPoint:
    __slots__ = ("enabled", "confirmed", "direction", "symbol", "address", "module",
                 "channel", "device", "device_type", "role", "contact", "comment",
                 "data_type", "note")

    def __init__(self, raw):
        self.enabled = bool(_get(raw, "Enabled", "enabled", default=True))
        self.confirmed = bool(_get(raw, "Confirmed", "confirmed", default=False))
        self.direction = parse_direction(_get(raw, "Direction", "direction"))
        # Symbol setter 会 Trim；Address setter 会 NormalizeOrKeep（与产品属性行为一致）
        self.symbol = str(_get(raw, "Symbol", "symbol", default="")).strip()
        self.address = normalize_or_keep(_get(raw, "Address", "address", default=""))
        self.module = str(_get(raw, "Module", "module", default="") or "")
        self.channel = str(_get(raw, "Channel", "channel", default="") or "")
        self.device = str(_get(raw, "Device", "device", "ConnectedDevice", default="") or "")
        self.device_type = str(_get(raw, "DeviceType", "deviceType", default="") or "")
        self.role = str(_get(raw, "Role", "role", default="") or "")
        self.contact = str(_get(raw, "Contact", "contact", default="") or "")
        self.comment = str(_get(raw, "Comment", "comment", default="") or "")
        self.data_type = str(_get(raw, "DataType", "dataType", default="Bool") or "Bool")
        self.note = str(_get(raw, "Note", "note", default="") or "")

    @property
    def is_input(self):
        return self.direction == "Input"


class IoList:
    def __init__(self, raw):
        self.raw = raw
        self.project_name = str(_get(raw, "ProjectName", "projectName", default="") or "")
        self.controller_type = str(_get(raw, "ControllerType", "controllerType",
                                        default="Siemens S7-1200 / S7-1500") or "")
        self.target_platform = str(_get(raw, "TargetPlatform", "targetPlatform",
                                        default="TIA Portal (SCL)") or "")
        self.control_requirements = str(_get(raw, "ControlRequirements",
                                             "controlRequirements", default="") or "")
        pts = _get(raw, "Points", "points", default=[]) or []
        self.points = [IoPoint(p) for p in pts if isinstance(p, dict)]
        self.retired = _get(raw, "Retired", "retired", default=[]) or []

    @property
    def active(self):
        return [p for p in self.points if p.enabled]


def load_io_list(path):
    with open(path, "r", encoding="utf-8-sig") as f:
        raw = json.load(f)
    if not isinstance(raw, dict) or not isinstance(
            _get(raw, "Points", "points"), list):
        raise ValueError("io-list.json 结构不对：缺少 Points 数组")
    return IoList(raw)


# ── 符号名口径（IoListValidator）────────────────────────────────────────

SYMBOL_PATTERN = re.compile(r"^[A-Za-z_][A-Za-z0-9_]{0,127}$")

RESERVED = {
    "AND", "OR", "XOR", "NOT", "MOD", "IF", "THEN", "ELSIF", "ELSE", "END_IF",
    "CASE", "OF", "END_CASE", "FOR", "TO", "BY", "DO", "END_FOR", "WHILE",
    "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT", "EXIT", "CONTINUE", "RETURN",
    "GOTO", "VAR", "END_VAR", "BEGIN", "TRUE", "FALSE", "BOOL", "BYTE", "WORD",
    "DWORD", "INT", "DINT", "REAL", "TIME", "STRING", "ARRAY", "STRUCT",
    "FUNCTION", "FUNCTION_BLOCK", "ORGANIZATION_BLOCK", "DATA_BLOCK", "TON",
    "TOF", "TP", "CTU", "CTD", "R_TRIG", "F_TRIG",
}


def esc(s):
    """IoListExporter.Esc：markdown 表格单元格转义。"""
    if s is None or str(s).strip() == "":
        return "-"
    return (str(s).replace("|", "\\|").replace("\r", " ")
            .replace("\n", " ").strip())


def csv_quote(s):
    """IoListExporter.Csv：含 , " \r \n 时加双引号并转义。"""
    s = "" if s is None else str(s)
    if any(c in s for c in (",", '"', "\r", "\n")):
        return '"' + s.replace('"', '""') + '"'
    return s


# ── 文本工具 ───────────────────────────────────────────────────────────

def blank(s):
    """把除 \r\n 外的字符替换为等长空白（SclStaticValidator.Blank）。"""
    return re.sub(r"[^\r\n]", " ", s)


def line_of(text, index):
    """SclStaticValidator.LineOf：1 起始行号。"""
    return text.count("\n", 0, index) + 1


def levenshtein(a, b):
    """SclStaticValidator.Distance。"""
    if len(a) < len(b):
        a, b = b, a
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1,
                           prev[j - 1] + (0 if ca == cb else 1)))
        prev = cur
    return prev[-1]


def die(msg, code=2):
    sys.stderr.write(msg.rstrip() + "\n")
    sys.exit(code)
