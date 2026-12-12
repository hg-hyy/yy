#!/usr/bin/env bash
# Git Bash / WSL 入口 —— 实际逻辑只有一份：run-regression.ps1（Windows 原生实现）。
#
# 为什么不在这里再写一套 bash 实现：两份逻辑必然不同步（路径拼接、正则、退出码各改各的），
# 而定时任务走的是 .cmd/.ps1，修了 bash 那份等于没修。转发是最省心的做法。
#
# 用法与 ps1 完全一致：./run-regression.sh gateway
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec powershell -NoProfile -ExecutionPolicy Bypass -File "$here/run-regression.ps1" "$@"
