#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
TestStudio 自动化测试实测日志的量化分析器
用法: python analyze-runs.py <name=log路径> [...]
输出: 每轮运行的步骤级统计、耗时分布、失败分类、误判（假绿/假红）计数
"""
import re, sys, statistics, collections

STEP_START = re.compile(r'\[步骤 (\d+)/(\d+)\] (.+)$')
STEP_END = re.compile(r'\[步骤 (\d+) (完成|失败|阻塞)\] (.*)$')
TS = re.compile(r'^\s*(\d{2}):(\d{2}):(\d{2})\.(\d{3})')

def ts2s(t):
    h, m, s, ms = t
    return int(h)*3600 + int(m)*60 + int(s) + int(ms)/1000.0

def analyze(path):
    st = collections.Counter()
    durations = []
    human_waits = []
    false_green = []
    fails = []
    prev_ts = None
    gap_candidates = []
    cur_case = None
    t_start = t_end = None
    framework_ms = []

    for raw in open(path, encoding='utf-8', errors='ignore'):
        m = TS.match(raw)
        if not m:
            continue
        now = ts2s(m.groups())
        if t_start is None:
            t_start = now
        t_end = now

        ms = re.search(r'\[用例开始\]：\[([^\]]+)\]', raw)
        if ms:
            cur_case = ms.group(1)

        ms2 = STEP_START.search(raw)
        if ms2:
            step_no, total, desc = ms2.groups()
            gap_candidates.append((now, 'start', cur_case, desc))
            continue

        me = STEP_END.search(raw)
        if me:
            step_no, kind, payload = me.groups()
            # 找到该步骤的开始时间
            start_ts = None
            for t, k, c, d in reversed(gap_candidates):
                if k == 'start':
                    start_ts = t
                    break
            if start_ts is not None:
                dur = now - start_ts
                durations.append(dur)
                if dur >= 55:      # 人工介入 60s 等待特征
                    human_waits.append((cur_case, step_no, round(dur, 1)))
                gap_candidates = []
            if kind == '完成':
                st['step_ok'] += 1
                if '人工跳过' in payload or '聊天指令' in payload:
                    st['false_green'] += 1
                    false_green.append((cur_case, step_no, payload[:70]))
            else:
                st['step_bad'] += 1
                fails.append((cur_case, step_no, kind, payload[:220]))

    return {
        'path': path,
        'wall': round((t_end - t_start), 1) if t_start and t_end else 0,
        'steps': st,
        'durations': durations,
        'human_waits': human_waits,
        'false_green': false_green,
        'fails': fails,
    }

def pct(v, p):
    if not v: return 0
    v = sorted(v)
    k = max(0, min(len(v)-1, int(round((p/100)*(len(v)-1)))))
    return v[k]

def main():
    files = sys.argv[1:]
    for f in files:
        r = analyze(f)
        d = r['durations']
        print('='*72)
        print(f"运行: {r['path']}")
        print(f"  墙钟时长 {r['wall']}s ｜ 步骤 完成={r['steps']['step_ok']} 失败/阻塞={r['steps']['step_bad']}"
              f" ｜ 假绿(人工跳过却记为完成)={r['steps']['false_green']}")
        if d:
            print(f"  步骤耗时: 中位 {statistics.median(d):.2f}s ｜ 均值 {statistics.mean(d):.2f}s ｜ "
                  f"p90 {pct(d,90):.2f}s ｜ p99 {pct(d,99):.2f}s ｜ max {max(d):.2f}s")
            slow = sorted(d)[-3:]
            print(f"  最慢 3 步: {[round(x,1) for x in slow]}  (>55s 的共 {len(r['human_waits'])} 步)")
        if r['human_waits']:
            tot = sum(x[2] for x in r['human_waits'])
            print(f"  人工介入等待: {len(r['human_waits'])} 次，合计 {tot:.0f}s（占墙钟 {tot/max(r['wall'],1)*100:.0f}%）")
        if r['false_green']:
            print('  假绿样本:', r['false_green'][:3])
        if r['fails']:
            print(f"  失败步骤 {len(r['fails'])} 条，前 5 条:")
            for c, n, k, p in r['fails'][:5]:
                print(f"    - [{c}] 步骤{n} {k}: {p}")

if __name__ == '__main__':
    main()
