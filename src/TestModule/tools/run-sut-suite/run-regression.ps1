#Requires -Version 5.1
<#
.SYNOPSIS
    数采网关 / 管控平台 Web 回归跑批 —— Windows 原生入口

.DESCRIPTION
    为什么要有这个脚本：run-sut-suite 的参数很多（用例目录、站点配置、输出路径、口令环境变量），
    每次手敲必然走样（路径写错、忘了 --site-profile、口令写进命令行历史）。固化成一个入口后，
    本机、CI、定时任务调的都是同一条命令。

.PARAMETER Target
    gateway（192.168.18.136，55 条）/ platform（192.168.3.246，29 条）/ all

.PARAMETER Out
    报告路径。all 模式下忽略（各自一份，避免互相覆盖）。

.PARAMETER Collect
    顺带采集取证基线。注意：需要**外部已有登录态引擎**（WebView2 常驻，或人手动开的 moli），
    否则跑批结束后引擎被回收，重新拉起的实例没有登录态，只能采到 0 页的空基线。

.PARAMETER CasesDir
    覆盖用例目录（调试用，如只跑一个小集合验证脚本本身）。

.PARAMETER CredentialFile
    凭据文件路径（KEY=VALUE 每行一条）。PowerShell 没有 `source`，
    所以这里自己解析 —— 定时任务用它，避免把口令写进 prompt 或命令行历史。

.EXAMPLE
    $env:SUT_GW_USER='administrator'; $env:SUT_GW_PASS='***'
    .\run-regression.ps1 gateway

.EXAMPLE
    .\run-regression.ps1 gateway -CredentialFile "$HOME\.sut-credentials\gateway.env"

.EXAMPLE
    .\run-regression.cmd all -Collect

.NOTES
    口令来源（优先级）：-CredentialFile 导入 > 已存在的环境变量。
      gateway : SUT_GW_USER / SUT_GW_PASS
      platform: SUT_PLT_USER / SUT_PLT_PASS
    退出码：0 全通过 ｜ 1 有失败项 ｜ 2 环境问题（不可达 / 缺口令 / 浏览器未就绪）
#>
param(
    [Parameter(Position = 0)]
    [ValidateSet('gateway', 'platform', 'all')]
    [string]$Target = 'all',

    [string]$Out = '',
    [switch]$Collect,
    [string]$CasesDir = '',
    [string]$CredentialFile = ''
)

$ErrorActionPreference = 'Stop'
# 不强制把 OutputEncoding 设成 UTF8：PowerShell 5.1 在 GBK 控制台下，
# 设 UTF8 反而让中文（未采集/站点可达）显示成乱码。跟随系统默认即可，
# 文件读写另外显式指定 -Encoding UTF8。

$Root    = Split-Path -Parent $MyInvocation.MyCommand.Path
$Exe     = if ($env:SUT_EXE) { $env:SUT_EXE } else { Join-Path $Root 'bin\Debug\net10.0-windows10.0.19041.0\run-sut-suite.exe' }
$History = Join-Path $Root 'report\regression-history.tsv'
$ReportDir = Join-Path $Root 'report'

if (-not (Test-Path $Exe)) {
    Write-Host "X 找不到跑批程序：$Exe"
    Write-Host "  先编译：dotnet build src/TestModule/tools/run-sut-suite/run-sut-suite.csproj -m:1"
    exit 2
}

New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null
$Stamp = Get-Date -Format 'yyyyMMdd-HHmm'

# 凭据文件解析：PowerShell 没有 `source`，而定时任务又不该把口令写进 prompt。
# 只认 KEY=VALUE，# 开头为注释；值两端的引号会去掉。
if ($CredentialFile) {
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CredentialFile)
    if (-not (Test-Path $resolved)) {
        Write-Host "X 凭据文件不存在：$resolved"
        Write-Host "  先创建（参考 sut-credentials.example.env），例如："
        Write-Host "  mkdir `$HOME\.sut-credentials; copy sut-credentials.example.env `$HOME\.sut-credentials\gateway.env"
        exit 2
    }
    Get-Content $resolved -Encoding UTF8 | ForEach-Object {
        $line = $_.Trim()
        if (-not $line -or $line.StartsWith('#')) { return }
        $i = $line.IndexOf('=')
        if ($i -lt 1) { return }
        $k = $line.Substring(0, $i).Trim()
        $v = $line.Substring($i + 1).Trim().Trim('"').Trim("'")
        if ($k) { Set-Item -Path "Env:$k" -Value $v }
    }
}

function Test-SiteReachable {
    param([string]$Url)
    # ★ 不用 Invoke-WebRequest：本机 IE 代理（127.0.0.1:10808）会让内网请求直接失败
    #   （实测 "基础连接已经关闭: 发送时发生错误"），于是"设备在线"被误判成"站点不可达"。
    #   判端口通不通既不受代理影响，也不受自签证书影响；这里只回答"环境在不在线"，
    #   不承担"服务是否正常"的职责（那是用例的事）。
    try {
        $uri = [Uri]$Url
        $host_ = $uri.Host
        $port = $uri.Port
    } catch {
        return $false
    }

    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $iar = $client.BeginConnect($host_, $port, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne(6000)) { return $false }
        $client.EndConnect($iar)
        return $true
    } catch {
        return $false
    } finally {
        try { $client.Close() } catch { }
    }
}

function Add-History {
    param([string]$Name, [string]$ReportPath)

    try {
        $md = Get-Content -Path $ReportPath -Encoding UTF8 -Raw
    } catch {
        return
    }

    $ver = '未采集'; $passed = 0; $failed = 0; $total = 0
    if ($md -match 'SUT 版本：\*\*(.+?)\*\*')   { $ver    = $Matches[1] }
    if ($md -match '全通过：\*\*(\d+)\*\*')      { $passed = [int]$Matches[1] }
    if ($md -match '有失败项：\*\*(\d+)\*\*')    { $failed = [int]$Matches[1] }
    if ($md -match '用例总数：\*\*(\d+)\*\*')    { $total  = [int]$Matches[1] }

    $header = "time`ttarget`tversion`tpassed`tfailed`ttotal`treport"
    if (-not (Test-Path $History)) {
        [System.IO.File]::AppendAllText($History, $header + "`r`n", [System.Text.UTF8Encoding]::new($false))
    }

    # 必须用双引号：PowerShell 里单引号是字面量，`t 不会变成制表符
    # （踩过：写成单引号 ⇒ history 里整行是字面量 `t，TSV 直接失效）
    $line = "{0}`t{1}`t{2}`t{3}`t{4}`t{5}`t{6}" -f `
        (Get-Date -Format 'yyyy-MM-dd HH:mm'), $Name, $ver, $passed, $failed, $total, (Split-Path -Leaf $ReportPath)
    [System.IO.File]::AppendAllText($History, $line + "`r`n", [System.Text.UTF8Encoding]::new($false))

    Write-Host "  -> $ReportPath"
    Write-Host "  -> 通过 $passed/$total，版本 $ver"
}

function Invoke-One {
    param(
        [string]$Name,
        [string]$Url,
        [string]$Cases,
        [string]$Profile,
        [string]$UserVar,
        [string]$PassVar
    )

    $user = [Environment]::GetEnvironmentVariable($UserVar)
    $pass = [Environment]::GetEnvironmentVariable($PassVar)
    if ([string]::IsNullOrEmpty($user) -or [string]::IsNullOrEmpty($pass)) {
        Write-Host "X [$Name] 缺少口令环境变量 $UserVar / $PassVar"
        Write-Host "  例：`$env:$UserVar='administrator'; `$env:$PassVar='***'"
        return 2
    }

    # 先判可达：不可达就报环境问题，不要让整批用例逐条 20~40s 超时（报告会写满"失败"）
    if (-not (Test-SiteReachable $Url)) {
        Write-Host "X [$Name] 站点不可达（TCP 连接失败）：$Url"
        return 2
    }
    Write-Host "OK [$Name] 站点可达"

    $casesPath = if ($CasesDir) { $CasesDir } else { Join-Path $Root $Cases }
    if (-not (Test-Path $casesPath)) {
        Write-Host "X [$Name] 用例目录不存在：$casesPath"
        return 2
    }

    $outPath = $Out
    if ([string]::IsNullOrEmpty($outPath) -or $Target -eq 'all') {
        $outPath = Join-Path $ReportDir "regression-$Stamp-$Name.md"
    }

    $argv = @(
        '--url', $Url,
        '--cases', $casesPath,
        '--site-profile', (Join-Path $Root $Profile),
        '--out', $outPath
    )
    if ($Collect) { $argv += @('--collect-evidence', 'auto') }

    Write-Host ">  [$Name] 开跑：$casesPath"
    $env:SUT_USER = $user
    $env:SUT_PASS = $pass
    try {
        & $Exe @argv
        $rc = $LASTEXITCODE
    } finally {
        Remove-Item Env:\SUT_USER -ErrorAction SilentlyContinue
        Remove-Item Env:\SUT_PASS -ErrorAction SilentlyContinue
    }

    if (Test-Path $outPath) { Add-History -Name $Name -ReportPath $outPath }
    return $rc
}

$rcAll = 0
switch ($Target) {
    'gateway' {
        $rcAll = Invoke-One -Name 'gateway' -Url 'https://192.168.18.136/login' `
            -Cases 'cases' -Profile 'sut136.json' -UserVar 'SUT_GW_USER' -PassVar 'SUT_GW_PASS'
    }
    'platform' {
        $rcAll = Invoke-One -Name 'platform' -Url 'https://192.168.3.246/login' `
            -Cases 'cases-platform' -Profile 'sut246.json' -UserVar 'SUT_PLT_USER' -PassVar 'SUT_PLT_PASS'
    }
    'all' {
        $rcAll = Invoke-One -Name 'gateway' -Url 'https://192.168.18.136/login' `
            -Cases 'cases' -Profile 'sut136.json' -UserVar 'SUT_GW_USER' -PassVar 'SUT_GW_PASS'
        $rcPlt = Invoke-One -Name 'platform' -Url 'https://192.168.3.246/login' `
            -Cases 'cases-platform' -Profile 'sut246.json' -UserVar 'SUT_PLT_USER' -PassVar 'SUT_PLT_PASS'
        if ($rcPlt -ne 0) { $rcAll = $rcPlt }
    }
}

Write-Host ''
if (Test-Path $History) {
    Write-Host "最近记录（$History）："
    Get-Content $History -Encoding UTF8 | Select-Object -Last 6
}

exit $rcAll
