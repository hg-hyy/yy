// ─────────────────────────────────────────────────────────────────────────────
// ContinuationPolicy —— 输出被 max_tokens 腰斩后的「续写协议」（2026-11-15）
//
// 现状：撞上限时只给一条提示 + 「继续生成」按钮，点了等于发一句"继续"。
// 三个问题：① 要用户守着点；② 只发"继续"，模型常常重开头或复述上一段；
// ③ 没有次数上限，用户连点几次就是几次全价请求。
//
// 这里给的是**有界、可关、带明确断点指令**的续写：
//   · 只在「本轮撞上限 + 没跑过工具」时触发（有工具的那一轮动作已经发生，
//     再说"继续"多半是让它把动作再做一遍，比截断更糟——沿用 P0-2 的判定）；
//   · 最多 N 次（默认 1），用完就回到原来的提示条；
//   · 指令写清"接着写、别重开头、别复述"，而不是一个字"继续"。
//
// 可配：`logs/continuation.txt` → `auto=0`（关闭）/ `auto=2`（多给一次）。
// ─────────────────────────────────────────────────────────────────────────────

namespace Agent.Middlewares;

public static class ContinuationPolicy
{
    public const int DefaultLimit = 1;
    public const int MaxLimit = 3;

    /// <summary>
    /// 续写指令。**不能只写"继续"**：实测那样模型会重新起头或把上一段再讲一遍，
    /// 用户看到的是重复内容，token 也白花。
    /// </summary>
    public const string Prompt =
        "（上一条回复在输出上限处被截断，不是你说完了。）" +
        "请**直接从断点接着写**：不要重复已经输出的任何内容，不要重新开头，" +
        "也不要加「继续如下」「接上文」这类过渡语。若内容其实已经写完，只回复「（已完）」。";

    private static bool _loaded;
    private static int _limit = DefaultLimit;

    public static int Limit
    {
        get { EnsureLoaded(); return _limit; }
    }

    public static void Reload()
    {
        _loaded = false;
        EnsureLoaded();
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;

        try
        {
            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "continuation.txt");
            if (!File.Exists(path)) return;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                if (line.Equals("off", StringComparison.OrdinalIgnoreCase)) { _limit = 0; continue; }
                if (line.Equals("on", StringComparison.OrdinalIgnoreCase)) { _limit = DefaultLimit; continue; }

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (line[..eq].Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line[(eq + 1)..].Trim(), out var n))
                    _limit = Math.Clamp(n, 0, MaxLimit);
            }
        }
        catch { /* 配置读不到用默认 */ }
    }

    /// <summary>测试用：直接设上限。</summary>
    internal static void SetLimitForTests(int limit)
    {
        _loaded = true;
        _limit = Math.Clamp(limit, 0, MaxLimit);
    }
}
