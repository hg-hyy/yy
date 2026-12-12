#!/usr/bin/env bash
# ─────────────────────────────────────────────────────────────────────────────
# build-tests.sh —— 在「产品正在运行、src/TestStudio/bin 被锁」的情况下编译单测
#
# 为什么需要（D1 / 铁律）：
#   * 产品运行时会锁住 src/TestStudio/bin，整包编译必失败（MSB3021）；
#   * 多项目共用同一个 OutDir 时，Directory.Build.targets 的
#     TrimNonWindowsRuntimeAssets 会并发抢 .playwright 目录 → MSB3231，
#     所以 **必须 -m:1 串行**；
#   * nuget.org 不可达时（内网/代理）用 fallbackPackageFolders 离线还原。
#
# 用法：
#   Tests/build-tests.sh                 # 输出到 C:/temp/ts-build
#   OUT=C:/temp/my-out Tests/build-tests.sh
#
# 之后跑测试（产物在仓库外也能跑，仓库根会自动定位）：
#   cd "$OUT" && ./Test.exe -class "StudioTest.TestRunSemanticsTests"
# ─────────────────────────────────────────────────────────────────────────────
set -uo pipefail

# 给 dotnet.exe 的路径尽量用 Windows 形式（pwd -W），Git Bash 的 /c/... 形式在部分
# NuGet 版本上会解析失败；这不是 restore 挂掉的唯一原因，但成本最低，先排除掉。
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
REPO_WIN="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -W)"
OUT="${OUT:-C:/temp/ts-build}"
NUGET_CFG="${NUGET_CFG:-$REPO_WIN/src/TestModule/tools/run-sut-suite/ci/offline-nuget.config}"

# .NET SDK 路径（Git Bash 里通常不在 PATH）
if ! command -v dotnet >/dev/null 2>&1; then
  export PATH="$PATH:/c/Program Files/dotnet"
fi

cd "$REPO_ROOT"

echo "==> restore (offline config: $NUGET_CFG)"
# ★ restore 可能挂在一个与配置无关的环境问题上：
#   "The type initializer for 'NuGet.Configuration.ConfigurationDefaults' threw an exception
#    -> Value cannot be null (Parameter 'path1')"
#   两个离线配置都会挂，且 --configfile 换绝对路径/补 LOCALAPPDATA 都无效（2026-10-29 实测）。
#   只要 obj/project.assets.json 已存在（之前还原过），直接用 --no-restore 编译即可，
#   所以这里**不因 restore 失败就中断**，改为检查 assets 是否可用。
RESTORE_OK=1
dotnet restore Tests/StudioTest/Test.csproj --configfile "$NUGET_CFG" || RESTORE_OK=0
ASSETS="$REPO_ROOT/Tests/StudioTest/obj/project.assets.json"
if [ "$RESTORE_OK" = "0" ]; then
  if [ -f "$ASSETS" ]; then
    echo "!! restore 失败，但 $ASSETS 已存在 → 跳过还原继续编译"
  else
    echo "!! restore 失败且无 project.assets.json，无法继续（见 Tests/build-tests.sh 注释）" >&2
    exit 1
  fi
fi

echo "==> build (OutDir=$OUT, -m:1)"
# ★★★ 2026-11-30（P1，`优化.md` §8.2）：旧版不检查退出码 —— build 失败后仍然 echo done 并返回 0，
#   CI 里"测试脚本通过"其实是"编译失败了但没人知道"。
if ! dotnet build Tests/StudioTest/Test.csproj --no-restore -p:OutDir="$OUT" -m:1 -v:m; then
  echo "!! 编译失败：不输出 done，脚本以非零退出（见上面 dotnet build 的错误）" >&2
  exit 1
fi

# 被 SIGTERM / 超时杀掉的构建会留下 **0 字节的 apphost**，下一次运行报
# "not a valid application for this OS platform"，很容易被当成环境问题查半天。
if [ ! -s "$OUT/Test.exe" ]; then
  echo "!! $OUT/Test.exe 不存在或为 0 字节 —— 构建产物不完整（常见原因：上一次构建被强制结束）" >&2
  exit 1
fi

echo "==> done: $OUT"
echo "    run: cd \"$OUT\" && ./Test.exe -class \"StudioTest.TestRunSemanticsTests\""
