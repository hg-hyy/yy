@echo off
rem ============================================================================
rem  TestStudio TUI launcher (2026-12-09)
rem
rem  Why this file exists: launching the TUI from a shell that carries a proxy
rem  (HTTP_PROXY / HTTPS_PROXY) makes every LLM request go through that proxy.
rem  If the proxy is gone -- which happens with per-command / sandbox proxies --
rem  the TUI fails with "connection actively refused (127.0.0.1:<port>)" and it
rem  looks like the model endpoint is down. Clearing them here keeps the launch
rem  reproducible no matter who starts it.
rem
rem  Usage: double-click, or run  src\AgentHost\tui.cmd  from any directory.
rem ============================================================================

set "HTTP_PROXY="
set "HTTPS_PROXY="
set "ALL_PROXY="
set "http_proxy="
set "https_proxy="
set "all_proxy="

set "HERE=%~dp0"
set "EXE=%HERE%bin\Debug\net10.0\TestStudio.AgentHost.exe"
set "ROOT=%HERE%..\.."

if not exist "%EXE%" (
    echo [tui] Not built yet: %EXE%
    echo [tui] Run:  dotnet build src\AgentHost\AgentHost.csproj
    exit /b 2
)

where wt.exe >nul 2>nul
if errorlevel 1 (
    rem Windows Terminal missing: fall back to the current console
    pushd "%ROOT%"
    "%EXE%" --tui
    popd
    exit /b %errorlevel%
)

start "" wt.exe -d "%ROOT%" "%EXE%" --tui
