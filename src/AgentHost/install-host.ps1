#requires -Version 5.1
<#
.SYNOPSIS
  把 TestStudio Agent Host 注册成 Windows 服务（或卸载）。

.DESCRIPTION
  在**发布目录**里运行（install-host.ps1 与 TestStudio.AgentHost.exe 同级）。
  服务以 `--service` 启动，日志写 <安装目录>\TestStudio\logs\agent-host-YYYYMMDD.log。

  安全口径与宿主一致：
    · 监听非本机地址（0.0.0.0）时**必须**给 -Token，否则拒绝安装；
    · 令牌会出现在服务定义里（管理员 `sc qc <服务名>` 可见），这是取舍：
      本机调试方便，对外部署请配 TLS 反代并限制来源 IP。

.EXAMPLE
  # 只监听本机（最常用）
  .\install-host.ps1 -Port 5280 -Model deepSeek-V4

.EXAMPLE
  # 对外提供服务（自动开防火墙，必须给强口令）
  .\install-host.ps1 -AllowRemote -Port 5280 -Token 'S3cure-T0ken' -Model deepSeek-V4

.EXAMPLE
  # 团队共用：对外监听 + 数据放用户可见目录（推荐）
  .\install-host.ps1 -AllowRemote -Port 5290 -Token 'S3cure-T0ken' -Model deepSeek-V4 -DataRoot 'D:\TestStudioData'

.EXAMPLE
  # 只看会做什么，不落任何改动
  .\install-host.ps1 -DryRun -Port 5280 -Model deepSeek-V4

.EXAMPLE
  .\install-host.ps1 -Uninstall
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$InstallDir = $PSScriptRoot,
    [string]$ServiceName = 'TestStudioAgentHost',
    [string]$DisplayName = 'TestStudio Agent Host',
    [int]$Port = 5280,
    [string]$Token = '',
    [string]$Model = '',
    [string]$Workspace = '',
    [string]$ConfigPath = '',
    [string]$DataRoot = '',
    [string]$Identity = '',
    [int]$QuotaRequests = 0,
    [long]$QuotaTokens = 0,
    [string]$Alerts = '',
    [switch]$AllowRemote,
    [switch]$SkipFirewall,
    [switch]$Uninstall,
    [switch]$PrintCommandLine,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) { Write-Host "  $Message" -ForegroundColor Cyan }
function Write-Ok([string]$Message) { Write-Host "OK  $Message" -ForegroundColor Green }
function Write-Warn([string]$Message) { Write-Host "!   $Message" -ForegroundColor Yellow }
function Fail([string]$Message) { Write-Host "X   $Message" -ForegroundColor Red; exit 1 }

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Fail '需要管理员权限：请用「以管理员身份运行」的终端执行本脚本。'
    }
}

# Windows 命令行参数转义（CommandLineToArgvW 规则）。
# ★ 2026-11-29(P2-18)：旧实现只给 exe 路径加引号，其余参数 -join ' ' —— 令牌/路径/工作区
#   里带空格就被 SCM 拆成多个参数（服务起不来或参数张冠李戴），带引号则直接语法错。
function ConvertTo-CommandLineArg([string]$Value) {
    if ($null -eq $Value) { return '""' }
    if ($Value.Length -eq 0) { return '""' }
    if ($Value -notmatch '[\s"]' ) { return $Value }
    # 引号前若有反斜杠，反斜杠要翻倍；再转义引号本身
    $escaped = $Value -replace '(\\*)"', '$1$1\"'
    # 结尾反斜杠会吃掉收尾引号，同样翻倍
    $escaped = $escaped -replace '(\\+)$', '$1$1'
    return '"' + $escaped + '"'
}

# 统一的外部命令出口：DryRun 只打印，不执行（只读环境也能验证配置对不对）
function Invoke-External {
    param([string]$FilePath, [string[]]$Arguments)
    $line = "$FilePath $($Arguments -join ' ')"
    if ($DryRun) {
        Write-Host "    [DryRun] $line" -ForegroundColor DarkGray
        return 0
    }
    & $FilePath @Arguments | Out-Host
    return $LASTEXITCODE
}

function Test-ServiceExists {
    if ($DryRun) {
        Write-Host "    [DryRun] 检查服务是否存在: $ServiceName（按不存在处理）" -ForegroundColor DarkGray
        return $false
    }
    & sc.exe query $ServiceName *> $null
    return ($LASTEXITCODE -eq 0)
}

$exePath = Join-Path $InstallDir 'TestStudio.AgentHost.exe'

# 数据根：给了 -DataRoot 就用它（用户可见目录），否则还是装在 exe 旁的 TestStudio\
# ★ 服务定义里必须带上同一个值，否则装成服务后数据又跑回 bin 目录，用户找不到。
$programData = if ([string]::IsNullOrWhiteSpace($DataRoot)) { Join-Path $InstallDir 'TestStudio' } else { $DataRoot }

# ── 卸载 ────────────────────────────────────────────────────────────
if ($Uninstall) {
    Assert-Administrator
    if (-not (Test-ServiceExists)) {
        Write-Warn "服务 $ServiceName 不存在，无需卸载。"
        exit 0
    }

    if ($PSCmdlet.ShouldProcess($ServiceName, '停止并删除服务')) {
        Write-Step "停止 $ServiceName ..."
        Invoke-External 'sc.exe' @('stop', $ServiceName) | Out-Null
        Start-Sleep -Seconds 2
        Write-Step "删除 $ServiceName ..."
        Invoke-External 'sc.exe' @('delete', $ServiceName) | Out-Null

        if (-not $SkipFirewall -and -not $DryRun) {
            Get-NetFirewallRule -DisplayName "TestStudio Agent Host ($ServiceName)" -ErrorAction SilentlyContinue |
                Remove-NetFirewallRule -ErrorAction SilentlyContinue
        }
        Write-Ok '已卸载（安装目录与 TestStudio 数据保留，需要时手工删除）'
    }
    exit 0
}

# ── 安装前校验 ──────────────────────────────────────────────────────

if (-not (Test-Path $exePath)) {
    Fail "找不到 $exePath 。请在发布目录里运行本脚本（publish-host.ps1 会把脚本一起拷过去）。"
}

if ($AllowRemote -and [string]::IsNullOrWhiteSpace($Token) -and [string]::IsNullOrWhiteSpace($Identity)) {
    Fail '对外监听必须给 -Token 或 -Identity <个人身份表>（否则同网段任何人都能驱动 Agent 与本机工具）。'
}
if (-not [string]::IsNullOrWhiteSpace($Identity) -and -not (Test-Path $Identity)) {
    Fail "个人身份表不存在：$Identity"
}
if (-not [string]::IsNullOrWhiteSpace($Alerts) -and -not (Test-Path $Alerts)) {
    Fail "告警规则文件不存在：$Alerts"
}

$bindHost = if ($AllowRemote) { '0.0.0.0' } else { '127.0.0.1' }
$urls = "http://${bindHost}:${Port}"

$arguments = @('--service', '--urls', $urls)
if (-not [string]::IsNullOrWhiteSpace($Token)) { $arguments += @('--token', $Token) }
if (-not [string]::IsNullOrWhiteSpace($Model)) { $arguments += @('--model', $Model) }
if (-not [string]::IsNullOrWhiteSpace($Workspace)) { $arguments += @('--workspace', $Workspace) }
if (-not [string]::IsNullOrWhiteSpace($ConfigPath)) { $arguments += @('--config', $ConfigPath) }
if (-not [string]::IsNullOrWhiteSpace($DataRoot)) { $arguments += @('--data-root', $DataRoot) }
if (-not [string]::IsNullOrWhiteSpace($Identity)) { $arguments += @('--identity', $Identity) }
if ($QuotaRequests -gt 0) { $arguments += @('--quota-requests', "$QuotaRequests") }
if ($QuotaTokens -gt 0) { $arguments += @('--quota-tokens', "$QuotaTokens") }
if (-not [string]::IsNullOrWhiteSpace($Alerts)) { $arguments += @('--alerts', $Alerts) }

# ★ 每个参数单独转义：exe 路径、令牌、数据根都可能带空格/引号/中文
$binPath = (@($exePath) + $arguments | ForEach-Object { ConvertTo-CommandLineArg $_ }) -join ' '

# 供脚本核对"到底会传给 SCM 什么"：不需要管理员、不落任何改动
if ($PrintCommandLine) { Write-Output $binPath; exit 0 }

Assert-Administrator

Write-Host ''
Write-Host 'TestStudio Agent Host 安装' -ForegroundColor White
Write-Host "  服务名  : $ServiceName"
Write-Host "  程序    : $exePath"
Write-Host "  监听    : $urls"
$authText = if ($Identity) { "个人身份表 $Identity" } elseif ($Token) { '共享令牌' } else { '未启用（仅本机）' }
Write-Host "  鉴权    : $authText"
if ($QuotaRequests -gt 0 -or $QuotaTokens -gt 0) {
    Write-Host "  默认配额: 每天 $QuotaRequests 次请求 / $QuotaTokens token（身份表里的值优先）"
}
if ($Alerts) { Write-Host "  告警规则: $Alerts" }
Write-Host "  数据目录: $programData"
Write-Host ''

if (-not (Test-Path (Join-Path $programData 'config.json')) -and -not $DryRun) {
    if (-not (Test-Path $programData)) { New-Item -ItemType Directory -Path $programData -Force | Out-Null }
    Write-Warn 'TestStudio\config.json 不存在：服务能起，但没有 AI 模型会用不了。'
    Write-Warn "先手工跑一次（带 --config 播种），或把产品的 config.json 拷到 $programData 。"
}

if (-not $PSCmdlet.ShouldProcess($ServiceName, '注册并启动服务')) { exit 0 }

# ── 注册 / 更新 ─────────────────────────────────────────────────────
$exists = Test-ServiceExists

if ($exists) {
    Write-Step '服务已存在，先停止再更新配置...'
    Invoke-External 'sc.exe' @('stop', $ServiceName) | Out-Null
    Start-Sleep -Seconds 2
    Invoke-External 'sc.exe' @('config', $ServiceName, 'binPath=', $binPath) | Out-Null
}
else {
    Write-Step '创建服务...'
    if ($DryRun) {
        Write-Host "    [DryRun] New-Service -Name $ServiceName -BinaryPathName $binPath -StartupType Automatic" -ForegroundColor DarkGray
    }
    else {
        New-Service -Name $ServiceName -BinaryPathName $binPath `
            -DisplayName $DisplayName -StartupType Automatic -ErrorAction Stop | Out-Null
    }
}

Invoke-External 'sc.exe' @('description', $ServiceName, 'TestStudio Agent HTTP/SSE 宿主（独立进程）') | Out-Null

# 崩溃自动重启：5s / 10s / 30s，之后每天重置计数（最常见故障是模型网关抖动）
Invoke-External 'sc.exe' @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/10000/restart/30000') | Out-Null

if ($AllowRemote -and -not $SkipFirewall) {
    $ruleName = "TestStudio Agent Host ($ServiceName)"
    if ($DryRun) {
        Write-Host "    [DryRun] New-NetFirewallRule -DisplayName $ruleName -LocalPort $Port -Action Allow" -ForegroundColor DarkGray
    }
    elseif (-not (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
        Write-Step "开放防火墙端口 $Port ..."
        New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP `
            -LocalPort $Port -Action Allow -Profile Domain, Private | Out-Null
    }
}

Write-Step '启动服务...'
Invoke-External 'sc.exe' @('start', $ServiceName) | Out-Null

if ($DryRun) {
    Write-Ok 'DryRun 完成（未做任何改动）'
    exit 0
}

Start-Sleep -Seconds 2
& sc.exe query $ServiceName | Out-Host

$healthUrl = "http://127.0.0.1:$Port/healthz"
try {
    $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 10
    Write-Ok "健康检查通过: $($health | ConvertTo-Json -Compress)"
}
catch {
    Write-Warn "健康检查暂不可用（$healthUrl）：服务可能还在初始化，稍后重试。"
    Write-Warn "日志目录: $(Join-Path $programData 'logs')"
}

Write-Host ''
Write-Ok '安装完成'
Write-Host @"
  常用命令:
    sc.exe query  $ServiceName
    sc.exe stop   $ServiceName
    sc.exe start  $ServiceName
    Get-Content "$programData\logs\agent-host-$(Get-Date -Format yyyyMMdd).log" -Tail 50
"@ -ForegroundColor DarkGray
