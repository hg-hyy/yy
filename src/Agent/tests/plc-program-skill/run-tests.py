#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""plc-program skill 回归测试（含反向验证 + 与产品 C# 的交叉验证）。

三层验证：
  A. 正向：好程序 0 Error；好 IO 清单 exit 0，prompt/io-table/tags 产物齐全。
  B. 反向：对好程序/好清单施加**单一变异**，断言预期问题代码必须出现、退出码必须翻转
     （变异表即反向验证证据；find 字符串失配会直接报错，防止夹具漂移后假绿）。
  C. 交叉：用产品 scl-cli（C# SclStaticValidator）对同一输入跑 validate，
     与 Python 脚本的 findings 代码集合逐一比对（证明镜像一致）。

用法:
    python run-tests.py                # A+B+C（无 dotnet 自动跳过 C）
    python run-tests.py --skip-csharp  # 只跑 A+B
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
SKILL_DIR = os.path.normpath(os.path.join(
    HERE, "..", "..", "Templates", "DefaultSkills", "plc-program"))
SCRIPTS = os.path.join(SKILL_DIR, "scripts")
S_CLI = os.path.normpath(os.path.join(
    HERE, "..", "..", "..", "ElectricalModule", "tools", "scl-cli", "scl-cli.csproj"))

PY = sys.executable or "python"
BASE_IO = os.path.join(HERE, "io-list.json")
BASE_SCL = os.path.join(HERE, "good", "motor_control.scl")

passed, failed = 0, 0


def check(name, ok, detail=""):
    global passed, failed
    if ok:
        passed += 1
        print("  ✔ %s" % name)
    else:
        failed += 1
        print("  ✗ %s\n    %s" % (name, detail.replace("\n", "\n    ")))


def run(cmd, cwd=None):
    p = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    return p.returncode, p.stdout, p.stderr


def mutate(text, *pairs):
    for old, new in pairs:
        if old not in text:
            raise AssertionError("变异锚点未找到（夹具漂移？）: %r" % old[:60])
        text = text.replace(old, new)
    return text


def load_base_io():
    with open(BASE_IO, "r", encoding="utf-8") as f:
        return json.load(f)


def write_json(path, obj):
    with open(path, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=2)


def report_codes(report_path):
    with open(report_path, "r", encoding="utf-8") as f:
        r = json.load(f)
    by_sev = {}
    for f_ in r["findings"]:
        by_sev.setdefault(f_["severity"], set()).add(f_["code"])
    return by_sev, r


# ────────────────────────── A. 正向 ──────────────────────────

def test_positive(tmp):
    print("\n[A] 正向：好程序 / 好清单")
    out = os.path.join(tmp, "good-out")
    rc, so, se = run([PY, os.path.join(SCRIPTS, "build_io_prompt.py"),
                      "--io", BASE_IO, "--out", out])
    check("build_io_prompt 好清单 exit=0", rc == 0, "rc=%s\n%s\n%s" % (rc, so, se))
    for fn in ("prompt.md", "io-table.md", "tags.csv", "io-issues.json"):
        check("产物 %s 存在" % fn, os.path.exists(os.path.join(out, fn)))
    prompt = open(os.path.join(out, "prompt.md"), encoding="utf-8").read()
    check("prompt.md 含用户提示词结尾",
          "请生成完整的 SCL 程序。" in prompt and "## IO 清单" in prompt)
    check("prompt.md 含系统规则（tia-scl-rules）",
          "语法规则（TIA Portal SCL，不是 Codesys）" in prompt)
    table = open(os.path.join(out, "io-table.md"), encoding="utf-8").read()
    check("io-table 10 个点位（6 输入 + 4 输出）", table.count("\n| ") == 10 + 2 - 1 + 0
          or len([l for l in table.splitlines() if l.startswith("| ")]) == 10,
          table)
    csv = open(os.path.join(out, "tags.csv"), encoding="utf-8-sig").read()
    check("tags.csv 表头 + 10 行", csv.startswith("Name,Path,Data Type") and
          len([l for l in csv.splitlines() if l.strip()]) == 11, csv)

    rep = os.path.join(tmp, "good-report.json")
    rc, so, se = run([PY, os.path.join(SCRIPTS, "validate_scl.py"),
                      "--scl", BASE_SCL, "--io", BASE_IO, "--report", rep])
    by_sev, r = report_codes(rep)
    check("validate_scl 好程序 exit=0", rc == 0, "rc=%s\n%s" % (rc, so))
    check("好程序 0 Error", not by_sev.get("Error"), str(by_sev))
    check("好程序 0 Warning", not by_sev.get("Warning"), str(by_sev))
    check("POLARITY 提示存在（NC 信号被读取）", by_sev.get("Info") == {"POLARITY"},
          str(by_sev))


# ────────────────────────── B. 反向（变异） ──────────────────────────

SCL_MUTATIONS = [
    # (名称, [(find, replace)...], 预期 Error 代码, 预期 Warning 代码, 预期退出码)
    ("codesys_program",
     [('ORGANIZATION_BLOCK "Main"', 'PROGRAM "Main"'),
      ("END_ORGANIZATION_BLOCK", "END_PROGRAM")],
     {"CODESYS_PROGRAM"}, set(), 4),
    ("codesys_var_global",
     [("   VAR\n      rtReset : R_TRIG;",
       "   VAR_GLOBAL\n      gFake : Bool;\n   END_VAR\n   VAR\n      rtReset : R_TRIG;")],
     {"CODESYS_GLOBAL"}, set(), 4),
    ("bare_timer",
     [("#tonStart(IN := TRUE, PT := T#5s);", "TON(IN := TRUE, PT := T#5s);")],
     {"FB_NO_INSTANCE"}, set(), 4),
    ("write_input",
     [('#bFault := NOT "I_EStop_SB0" OR NOT "I_Overload_FR1";',
       '#bFault := NOT "I_EStop_SB0" OR NOT "I_Overload_FR1";\n   "I_EStop_SB0" := TRUE;')],
     {"WRITE_INPUT"}, set(), 4),
    ("unquoted_tag",
     [('AND "I_Start_SB2" AND NOT "I_Stop_SB1"',
       'AND I_Start_SB2 AND NOT "I_Stop_SB1"')],
     {"TAG_UNQUOTED"}, set(), 4),
    ("unbalanced_if",
     [("         IF #tonStart.Q THEN\n            #bRun := TRUE;\n         END_IF;\n",
       "         IF #tonStart.Q THEN\n            #bRun := TRUE;\n")],
     {"UNBALANCED"}, set(), 4),
    ("safety_unused",
     [('#bFault := NOT "I_EStop_SB0" OR NOT "I_Overload_FR1";',
       '#bFault := NOT "I_Overload_FR1";')],
     {"SAFETY_UNUSED"}, set(), 4),
    ("symbol_typo",
     [('#bFault := NOT "I_EStop_SB0" OR NOT "I_Overload_FR1";',
       '#bFault := NOT "I_EStop_SB" OR NOT "I_Overload_FR1";')],
     {"SYMBOL_TYPO", "SAFETY_UNUSED"}, set(), 4),
    ("unknown_symbol",
     [("IF #bFault THEN", 'IF "I_Spare_X1" THEN')],
     set(), {"SYMBOL_UNKNOWN"}, 0),
    ("absolute_addr_unknown",
     [("IF #bFault THEN", "IF %I0.7 THEN")],
     {"ADDR_UNKNOWN"}, set(), 4),
    ("local_undeclared",
     [("      #bRun := FALSE;\n      #tonStart(IN := FALSE, PT := T#5s);\n   ELSE",
       "      #bGhost := FALSE;\n      #tonStart(IN := FALSE, PT := T#5s);\n   ELSE")],
     {"LOCAL_UNDECLARED"}, set(), 4),
]

IO_MUTATIONS = [
    # (名称, 变异函数, 预期 Error 代码, 预期退出码)
    ("dup_symbol", lambda io: io["Points"][1].update(Symbol="I_EStop_SB0"),
     {"SYMBOL_DUP"}, 5),
    ("unconfirmed", lambda io: io["Points"][0].update(Confirmed=False),
     {"UNCONFIRMED"}, 5),
    ("dir_mismatch", lambda io: io["Points"][0].update(Address="%Q0.0"),
     {"DIR_MISMATCH", "ADDR_DUP"}, 5),
]


def test_reverse(tmp):
    print("\n[B] 反向：SCL 变异（每个变异必须触发预期问题代码）")
    base = open(BASE_SCL, encoding="utf-8").read()
    for name, pairs, exp_err, exp_warn, exp_rc in SCL_MUTATIONS:
        scl_path = os.path.join(tmp, "broken_%s.scl" % name)
        with open(scl_path, "w", encoding="utf-8") as f:
            f.write(mutate(base, *pairs))
        rep = os.path.join(tmp, "broken_%s.json" % name)
        rc, so, se = run([PY, os.path.join(SCRIPTS, "validate_scl.py"),
                          "--scl", scl_path, "--io", BASE_IO, "--report", rep])
        by_sev, _ = report_codes(rep)
        err, warn = by_sev.get("Error", set()), by_sev.get("Warning", set())
        check("%s: 退出码 %d" % (name, exp_rc), rc == exp_rc, "rc=%s\n%s" % (rc, so))
        check("%s: Error 含 %s" % (name, sorted(exp_err) or "（无）"),
              exp_err <= err, "期望 %s 实际 %s" % (sorted(exp_err), sorted(err)))
        check("%s: Warning 含 %s" % (name, sorted(exp_warn) or "（无）"),
              exp_warn <= warn, "期望 %s 实际 %s" % (sorted(exp_warn), sorted(warn)))

    print("\n[B] 反向：IO 清单变异")
    base_io = load_base_io()
    for name, fn, exp_err, exp_rc in IO_MUTATIONS:
        io = json.loads(json.dumps(base_io))
        fn(io)
        io_path = os.path.join(tmp, "broken-io-%s.json" % name)
        write_json(io_path, io)
        rc, so, se = run([PY, os.path.join(SCRIPTS, "build_io_prompt.py"),
                          "--io", io_path, "--out", os.path.join(tmp, "io-%s" % name)])
        issues = json.load(open(os.path.join(tmp, "io-%s" % name, "io-issues.json"),
                                encoding="utf-8"))
        err = {i["code"] for i in issues if i["severity"] == "Error"}
        check("%s: 退出码 %d" % (name, exp_rc), rc == exp_rc, "rc=%s\n%s" % (rc, so))
        check("%s: Error 含 %s" % (name, sorted(exp_err)), exp_err <= err,
              "期望 %s 实际 %s" % (sorted(exp_err), sorted(err)))

    print("\n[B] 反向：模拟量字通道按预期放行（不刷 Error）")
    io = json.loads(json.dumps(base_io))
    io["Points"].append({"Enabled": True, "Confirmed": True, "Direction": "Input",
                         "Symbol": "I_PT1", "Address": "AIW16", "Module": "PLC1_AI",
                         "Channel": "AI0", "Device": "PT1", "DeviceType": "Transmitter_4Wire",
                         "Role": "Other", "Contact": "", "Comment": "PT1 压力变送器",
                         "DataType": "Word", "Note": ""})
    io["Points"].append({"Enabled": True, "Confirmed": True, "Direction": "Output",
                         "Symbol": "Q_AO_Freq", "Address": "AQW16", "Module": "PLC1_AO",
                         "Channel": "AO0", "Device": "VF1", "DeviceType": "Transmitter_4Wire",
                         "Role": "Other", "Contact": "", "Comment": "VF1 变频器频率给定",
                         "DataType": "Word", "Note": ""})
    io_path = os.path.join(tmp, "io-analog.json")
    write_json(io_path, io)
    out = os.path.join(tmp, "io-analog-out")
    rc, so, se = run([PY, os.path.join(SCRIPTS, "build_io_prompt.py"),
                      "--io", io_path, "--out", out])
    check("模拟量清单 exit=0（ADDR_INVALID 归为预期）", rc == 0, "rc=%s\n%s" % (rc, so))
    check("输出模拟量放行说明", "模拟量字通道地址（AIW/AQW 记法）按预期" in so, so)


# ────────────────────────── C. 与产品 C# 交叉验证 ──────────────────────────

CSHARP_CODE_RE = re.compile(r"\[([A-Z][A-Z_]+)\]")


def to_csharp_io(io):
    """IoDirection { Input=0, Output=1 }；scl-cli 的 JsonOpt 无字符串枚举转换器。"""
    io = json.loads(json.dumps(io))
    for p in io.get("Points", []):
        d = p.get("Direction")
        if isinstance(d, str):
            p["Direction"] = 0 if d.lower() in ("input", "0") else 1
    return io


def test_cross(tmp):
    print("\n[C] 交叉验证：Python 脚本 vs 产品 scl-cli（C# SclStaticValidator）")
    if shutil.which("dotnet") is None:
        print("  （未找到 dotnet，跳过）")
        return
    print("  构建 scl-cli ...")
    rc, so, se = run(["dotnet", "build", S_CLI, "--nologo", "-v", "q"])
    if rc != 0:
        check("scl-cli 构建", False, (so + se)[-2000:])
        return

    io_num = os.path.join(tmp, "io-list.csharp.json")
    write_json(io_num, to_csharp_io(load_base_io()))

    base = open(BASE_SCL, encoding="utf-8").read()
    cases = [("good", base)]
    for name, pairs, _e, _w, _r in SCL_MUTATIONS:
        cases.append((name, mutate(base, *pairs)))

    mismatch = 0
    for name, code in cases:
        scl_path = os.path.join(tmp, "x_%s.scl" % name)
        with open(scl_path, "w", encoding="utf-8") as f:
            f.write(code)
        py_rep = os.path.join(tmp, "x_%s.py.json" % name)
        rc, so, se = run([PY, os.path.join(SCRIPTS, "validate_scl.py"),
                          "--scl", scl_path, "--io", BASE_IO, "--report", py_rep])
        by_sev, _ = report_codes(py_rep)
        py_codes = {c for f_ in by_sev.values() for c in f_}

        rc2, so2, se2 = run(["dotnet", "run", "--project", S_CLI, "--no-build", "--",
                             "validate", "--scl", scl_path, "--io", io_num])
        cs_codes = set(CSHARP_CODE_RE.findall(so2))

        same = py_codes == cs_codes
        if not same:
            mismatch += 1
            print("    ✗ %s\n      Python: %s\n      C#    : %s\n      C#输出:\n%s"
                  % (name, sorted(py_codes), sorted(cs_codes), so2))
        else:
            print("    ✔ %s 代码集合一致: %s" % (name, sorted(cs_codes) or "（空）"))
    check("全部 %d 个用例的 findings 代码集合与 C# 一致" % len(cases), mismatch == 0,
          "%d 个用例不一致" % mismatch)


def main():
    skip_csharp = "--skip-csharp" in sys.argv
    for d in (SCRIPTS,):
        if not os.path.isdir(d):
            print("找不到 skill 脚本目录: %s" % d)
            sys.exit(2)
    tmp = tempfile.mkdtemp(prefix="plc-skill-test-")
    try:
        test_positive(tmp)
        test_reverse(tmp)
        if not skip_csharp:
            test_cross(tmp)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print("\n══ 结果：通过 %d｜失败 %d ══" % (passed, failed))
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
