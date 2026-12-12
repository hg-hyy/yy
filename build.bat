@echo off
setlocal
cd /d "%~dp0"

REM ============================================================
REM  TestStudio 快速构建（参数取自 docs\build-benchmark-local-2026-12-04.md 本机实测）
REM
REM  用法：
REM    build.bat            增量构建主程序（最快，约 30s）
REM    build.bat -all       增量构建整个解决方案
REM    build.bat -full      全量 Rebuild 整个解决方案（约 159s）
REM    build.bat -strict    提交前门禁：默认档 + -m:1 + 强制重编（约 250~300s，要求 0 warning）
REM    build.bat -safe      单进程 -m:1（内存不足 MSB4166 时用）
REM    build.bat -nopause   不暂停（脚本/CI 用）
REM    build.bat -noRecycleClean  跳过构建后的回收站清理（排障用）
REM
REM  本机实测（i5-10210U / 4 核 8 线程 / 11.76 GB，全量 Rebuild）：
REM    默认档 -m:1            245.41 s（中位）
REM    默认档 -m:8            201.03 s
REM    FastDev -m:8           182.20 s
REM    FastDev -m:4           159.04 s   ← 最快
REM
REM  ★ 本机最优并行度是 4，不是 8：只有 4 个物理核，WPF 的 _wpftmp 二次编译
REM    在 4 核上争用严重，-m:8 反而慢约 15%。不要照搬 14 核机器上的 -m:8。
REM  ★ FastDevBuild 会关掉分析器（省 ~30s，警告 155→9），所以提交前必须用 -strict
REM    跑一次默认档，保住 0 warning 门禁。
REM  ★ 已证伪不要试：SkipGetTargetFrameworkProperties（无效）、
REM    关闭 GenerateTemporaryTargetAssembly（XAML Pass2 会编译不全）。
REM
REM  ★ 关于乱码：本脚本按 GBK 保存（cmd 解析 bat 用 OEM 代码页，存 UTF-8 会把中文行截断）。
REM    dotnet 自己打的「已成功生成 / 个警告」是 UTF-8，在 GBK 控制台下会显示成乱码，
REM    但不影响构建结果；真正要看的 error CS / MSBxxxx 都是英文，不会乱。
REM ============================================================

set "ALL=0"
set "FULL=0"
set "STRICT=0"
set "SAFE=0"
set "NOPAUSE=0"
set "NORECYCLECLEAN=0"
for %%A in (%*) do (
  if /i "%%~A"=="-all"     set "ALL=1"
  if /i "%%~A"=="-full"    set "FULL=1"
  if /i "%%~A"=="-strict"  set "STRICT=1"
  if /i "%%~A"=="-safe"    set "SAFE=1"
  if /i "%%~A"=="-nopause" set "NOPAUSE=1"
  if /i "%%~A"=="-noRecycleClean" set "NORECYCLECLEAN=1"
)

echo ============================================================
echo  TestStudio 快速构建
echo ============================================================
echo.

echo [1/3] 释放输出目录占用 ...
taskkill /F /IM TestStudio.exe >nul 2>&1 && echo       已结束 TestStudio.exe
taskkill /F /IM Test.exe        >nul 2>&1
REM MSBuild 常驻节点会抱着 bin 里的 dll 不放，也会吃内存（MSB4166「配额不足」的常见原因）
dotnet build-server shutdown    >nul 2>&1

REM ── 目标 ──
set "TARGET=src\TestStudio\TestStudio.csproj"
if "%ALL%"=="1"  set "TARGET=TestStudio.slnx"
if "%FULL%"=="1" set "TARGET=TestStudio.slnx"
if "%STRICT%"=="1" set "TARGET=TestStudio.slnx"

REM ── 参数 ──
REM 注意：if (...) 括号块里 set 完不能立刻读，括号内是解析时展开。这里用 goto 跳过分支。
set "JOBS=-m:4"
set "ARGS=-c Debug -v:q -nologo"
set "MODE=FastDev"

if "%STRICT%"=="1" goto :arg_strict
set "ARGS=%ARGS% -p:FastDevBuild=true"
goto :arg_jobs

:arg_strict
REM 提交门禁档：开分析器（不传 FastDevBuild）+ 单进程，与基准文档口径一致
set "JOBS=-m:1"
set "MODE=默认档（分析器开启）"
REM ★ 必须强制重编：只跑增量时，未改动的项目会被跳过，分析器根本不运行 ——
REM   那样报出来的「0 警告」是假的（实测增量档 15s 就"通过"了）。
set "FULL=1"

:arg_jobs
if "%SAFE%"=="1" set "JOBS=-m:1"
set "ARGS=%ARGS% %JOBS%"
if "%FULL%"=="1" set "ARGS=%ARGS% -t:Rebuild"

echo.
echo [2/3] 档位：%MODE%
echo       dotnet build %TARGET% %ARGS%
echo.
set "T0=%TIME%"

dotnet build "%TARGET%" %ARGS%
set "RC=%ERRORLEVEL%"

echo.
if not "%RC%"=="0" goto :failed

echo [3/3] [OK] 构建成功（开始 %T0%  结束 %TIME%）
if exist "src\TestStudio\bin\Debug\net10.0-windows10.0.19041.0\TestStudio.exe" (
    echo       可执行：src\TestStudio\bin\Debug\net10.0-windows10.0.19041.0\TestStudio.exe
)

REM 构建会自动替换 obj/bin 旧产物；本机 safe-delete 钩子把这些删除送进回收站，
REM 日积月累会撑爆回收站。构建成功后调安全模式清理：只删原始路径在本仓库 bin/obj
REM 下的条目，用户手动删的其它文件一律不碰。加 -noRecycleClean 可跳过。
if "%NORECYCLECLEAN%"=="1" goto :after_recycle_clean
where python >nul 2>&1
if errorlevel 1 goto :after_recycle_clean
python "tools\clean-recyclebin\clean_recycle_bin.py" --apply >nul 2>&1
:after_recycle_clean

if "%STRICT%"=="0" (
    echo.
    echo       提示：FastDev 档关掉了分析器。提交前请跑一次  build.bat -strict  确认 0 warning。
)
goto :end

:failed
echo [3/3] [FAIL] 构建失败（exit %RC%）
echo.
echo 常见原因与处置：
echo   1. bin 里的 dll 被占用
echo      现象：MSB3021 / MSB3027「无法将 ...obj\...\XxxModule.dll 复制到 ...bin\...」
echo      处置：关掉正在运行的 TestStudio，以及 VS 里挂着的调试会话，再重跑本脚本
echo            （本脚本已尝试结束 TestStudio.exe；VS 的调试宿主需在 VS 里点停止）
echo.
echo   2. 内存不足
echo      现象：MSB4166「子节点...退出」/「配额不足」
echo      处置：build.bat -safe
echo.
echo   3. 改过 ProjectReference 或包版本
echo      处置：先 dotnet restore TestStudio.slnx
echo.
echo   4. 编译错误
echo      处置：把上面带 error CS 的行贴出来（本档 -v:q 只打错误与警告）
goto :end

:end
if "%NOPAUSE%"=="0" pause
endlocal
