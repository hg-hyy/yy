@echo off
REM 数采网关 / 管控平台回归跑批 —— 双击或 CMD 入口
REM
REM 实际逻辑在 run-regression.ps1（唯一实现），这里只负责带上执行策略参数，
REM 免得用户先去改 ExecutionPolicy。
REM
REM 用法：
REM   run-regression.cmd gateway
REM   run-regression.cmd platform
REM   run-regression.cmd all
REM
REM 口令走环境变量（本窗口内先 set，或用 setx 持久化）：
REM   set SUT_GW_USER=administrator
REM   set SUT_GW_PASS=***
REM   run-regression.cmd gateway
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-regression.ps1" %*
exit /b %ERRORLEVEL%
