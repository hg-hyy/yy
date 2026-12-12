"""QA 门禁脚本的自测（2026-12-08，QA-ICM Phase 0）。

为什么必须有：这两个脚本是"后面所有'已检查'的前提"。原 icm-architect 的
``quotes.py`` 用 ``[^a-z0-9]`` 归一化，中文引文被整句抹成空串 —— **任何中文引文都能通过**，
于是"引文校验"这个门禁对中文项目完全无效（假绿）。这里用负控制钉住它。

运行：``python -m unittest discover -s tests -v``（在 qa-gates 目录下）
"""
import os
import subprocess
import sys

# ★ 2026-12-12：Windows CI 的 stdout 是 cp1252，打印中文直接 UnicodeEncodeError ——
#   实测 GitHub Actions 上 qa-gates 自测全崩在 print("…（…）")，本地 cp936 永远绿。
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
FIXTURES = os.path.join(HERE, "fixtures")


def run(script, target):
    """跑脚本，返回 (exitcode, stdout)。

    ★ 子进程带 -I（隔离模式）会**忽略** PYTHONIOENCODING，Windows 控制台按 GBK 输出，
    捕获到的中文是乱码 ⇒ 断言中文子串会假红。所以断言只用 ASCII 标记（退出码 / 文件名）。
    """
    env = dict(os.environ, PYTHONIOENCODING="utf-8", PYTHONUTF8="1")
    proc = subprocess.run(
        [sys.executable, "-I", os.path.join(ROOT, script), target],
        capture_output=True, text=True, encoding="utf-8", errors="replace", env=env)
    return proc.returncode, (proc.stdout or "") + (proc.stderr or "")


def norm(text):
    sys.path.insert(0, ROOT)
    import quotes
    return quotes.norm(text)


class LinksTests(unittest.TestCase):
    def test_good_fixture_passes(self):
        code, out = run("links.py", os.path.join(FIXTURES, "good"))
        self.assertEqual(code, 0, out)

    def test_table_inputs_are_checked(self):
        """原脚本只查 bullet 行；表格里的 Inputs 完全不看 —— 这是 P1 漏检。"""
        code, out = run("links.py", os.path.join(FIXTURES, "bad_link_table"))
        self.assertEqual(code, 1, out)
        self.assertIn("quality-gates.md", out)

    def test_path_with_space_is_checked(self):
        code, out = run("links.py", os.path.join(FIXTURES, "bad_link_space"))
        self.assertEqual(code, 1, out)

    def test_do_not_load_lines_are_skipped(self):
        """`Do NOT load:` 是"不要加载"的声明，不能当成断链。"""
        code, out = run("links.py", os.path.join(FIXTURES, "good"))
        self.assertEqual(code, 0, out)
        self.assertNotIn("never.md", out)


class SampleCycleTests(unittest.TestCase):
    """样例周期 01–04（tests/fixtures/cycle-001）：设计侧链路必须整体可过。"""

    def setUp(self):
        self.cycle = os.path.join(FIXTURES, "cycle-001")

    def test_links_pass(self):
        code, out = run("links.py", self.cycle)
        self.assertEqual(code, 0, out)

    def test_quotes_pass(self):
        code, out = run("quotes.py", self.cycle)
        self.assertEqual(code, 0, out)

    def test_every_stage_has_a_check(self):
        for stage in ("01_requirements", "02_design_analysis", "03_test_plan", "04_test_cases"):
            path = os.path.join(self.cycle, "cycles", "CYCLE-001", stage, "check.md")
            self.assertTrue(os.path.exists(path), f"{stage} 缺 check.md")
            with open(path, encoding="utf-8") as handle:
                self.assertTrue(handle.read().lstrip().startswith("pass"), f"{stage} 的 check 不是 pass")


class QuotesTests(unittest.TestCase):
    def test_good_fixture_passes(self):
        code, out = run("quotes.py", os.path.join(FIXTURES, "good"))
        self.assertEqual(code, 0, out)

    def test_forged_chinese_quote_fails(self):
        """★ P0：中文伪造引文必须被判失败（原脚本会通过）。"""
        code, out = run("quotes.py", os.path.join(FIXTURES, "bad_quote_zh"))
        self.assertEqual(code, 1, out)
        # ★ 不断言中文子串：子进程用 -I（隔离模式，忽略 PYTHONIOENCODING），
        #   Windows 控制台按 GBK 输出，捕获后是乱码 —— 断言中文会假红。只看退出码 + 文件名。
        self.assertIn("doc.md", out)

    def test_unverifiable_quote_fails(self):
        """归一化后为空（纯标点）无法验证 —— 按失败处理，不能算通过。"""
        code, out = run("quotes.py", os.path.join(FIXTURES, "bad_quote_empty"))
        self.assertEqual(code, 1, out)

    def test_norm_keeps_cjk(self):
        """归一化必须保留中文，否则中文引文永远"匹配"。"""
        self.assertEqual(norm("用户必须能用手机号登录。"), "用户必须能用手机号登录")
        self.assertNotEqual(norm("用户必须能用手机号登录。"), "")

    def test_norm_is_fullwidth_insensitive(self):
        self.assertEqual(norm("ＡＢＣ１２３"), norm("abc123"))


if __name__ == "__main__":
    unittest.main()
