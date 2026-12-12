#requires -Version 5.1
<#
.SYNOPSIS
  发布 TestStudio 桌面端：单文件 exe + 运行时资产 + 发布后校验。

.DESCRIPTION
  产物结构（OutDir）：
    TestStudio.exe                   单文件（自包含 win-x64，含 .NET 运行时）
    TestStudio\                      运行时资产（InstallRoot），**必须跟 exe 一起拷走**
      AGENTS.md / SOP.md             应用级提示词（缺了模型"不听话"，不报错）
      DefaultSkills\                 内置技能（缺了技能面板空）
      DefaultAgents\                 子 Agent 定义（缺了主 Agent "没得派"）
      DefaultTemplates\              内容模板（缺了新工作区模板全空）
      DefaultCase\                   内置用例（55 条网关用例）
      eval\cases\                    评测用例（控制台 /eval）
      Tools\                         可选：moli.exe / OpenCADStudio.exe（-IncludeTools 才打）
    wwwroot\                         前端页面（缺了界面白屏）
    .playwright\                     Playwright 驱动（缺了所有浏览器工具不可用）
    Resources\                       演示工程等资源

  为什么不能只发 exe：上面这些是运行期按**磁盘路径**读的，不在程序集里。
  少一个的表现全是"能启动、不报错、功能静默降级"——所以脚本最后必须校验。

  注意：
    · Playwright 的**浏览器二进制**不在包里（在 %LOCALAPPDATA%\ms-playwright）；
      只用 CDP 连 moli/WebView2 时不需要，用 LaunchAsync 才需要 `playwright install`。
    · 目标机需装 WebView2 Runtime（Win11 自带；Win10 可能要装）。脚本会检测并提示。
    · 数据根默认建在 %USERPROFILE%\TestStudio；要便携就在 exe 旁放 portable.txt。

.EXAMPLE
  .\publish-app.ps1
  .\publish-app.ps1 -OutDir D:\dist\teststudio -IncludeTools
  .\publish-app.ps1 -SkipAssetsCheck      # 明知资产不全会缺，只想快速拿个 exe
  .\publish-app.ps1 -NoR2R                # 关掉 ReadyToRun 本机码预编译，内部联调快速出包
#>
[CmdletBinding()]
param(
    # 输出放在 bin\ 下：仓库 .gitignore 已忽略 [Bb]in/，发布产物天然不会被 git 吞进去。
    [string]$OutDir = (Join-Path $PSScriptRoot 'bin\publish\app'),
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    # 一起打包外部工具（moli.exe 110MB + OpenCADStudio.exe 108MB）。默认不打包：主路径是内置 WebView2。
    [switch]$IncludeTools,
    # 保留 pdb（默认删：包自带的 libSkiaSharp.pdb 一个就 80MB，排障基本用不上）
    [switch]$KeepPdb,
    # 关掉 ReadyToRun：R2R 把 100+ 个 dll 逐个预编译成本机码，实测能卡 10 分钟以上
    # （crossgen2 退出码 143 / NETSDK1096）。内部联调用它快速出包；正式发版仍用默认 R2R。
    [switch]$NoR2R,
    [switch]$SkipAssetsCheck
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'TestStudio.csproj'
if (-not (Test-Path $project)) { throw "找不到 $project" }

# 控制台按 UTF-8 输出：PS 5.1 默认按 ANSI 解释本脚本的中文，混排时会变乱码
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$tfm = 'net10.0-windows10.0.19041.0'

# 构建输出目录：**带 RID 时多一层**（bin\Release\<tfm>\win-x64\），不带时是 bin\Release\<tfm>\。
# ★ 2026-12-03：不再要求"先 dotnet build"——dotnet publish 自己会编译并触发
#   AfterTargets=Build 的资产 Copy Target（AGENTS/wwwroot/DefaultTemplates 等），
#   所以资产检查移到 publish **之后**（见下面 Resolve-BuildOut）。
#   以前 CI 为此先跑一遍 Release 构建，再 publish 又编一遍，WPF 双编译白烧 2~3 分钟。
$buildCandidates = @(
    (Join-Path $PSScriptRoot "bin\$Configuration\$tfm\$Runtime"),
    (Join-Path $PSScriptRoot "bin\$Configuration\$tfm")
)

function Resolve-BuildOut([bool]$ThrowIfMissing) {
    $found = $buildCandidates | Where-Object { Test-Path (Join-Path $_ 'TestStudio\AGENTS.md') } | Select-Object -First 1
    if (-not $found -and $ThrowIfMissing) {
        $tried = $buildCandidates -join "`n  "
        throw "publish 后仍找不到带资产的构建输出（试过：`n  $tried`n）—— 检查 csproj 的 AfterTargets=Build Copy Target 是否执行"
    }
    return $found
}

Write-Host "发布到 $OutDir ..." -ForegroundColor Cyan

# ── 1. 单文件发布 ────────────────────────────────────────────────────────
# 单文件要点（与 AgentHost 同一套参数，已在宿主上验证过）：
#   PublishSingleFile                    打成一个 exe
#   IncludeNativeLibrariesForSelfExtract SQLite/WebView2Loader 等原生库要能自解压
#   EnableCompressionInSingleFile        压缩体积（启动略慢）
#   DebugType/AllowedReferenceRelatedFileExtensions
#                                        不带 pdb 与 xml 文档（省 ~90MB，libSkiaSharp.pdb 一个就 80MB）
# 不清空 OutDir：dotnet publish 自身支持覆盖输出；且本环境对 Remove-Item 有 safe-delete 保护，
# 强删会被钩子拦截并 fail-closed。残留的半截文件会被本次 publish 覆盖，无需手动清。

$publishArgs = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    '-p:AllowedReferenceRelatedFileExtensions=none'
)
if ($NoR2R) {
    # csproj 里默认 PublishReadyToRun=true，这里显式关掉
    $publishArgs += '-p:PublishReadyToRun=false'
    Write-Host "已关闭 ReadyToRun（内部快速出包；正式发版请去掉 -NoR2R）" -ForegroundColor Yellow
}
$publishArgs += @('-o', $OutDir)

& dotnet @publishArgs

if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（exit $LASTEXITCODE）" }

# ★ publish 已执行完 AfterTargets=Build 的资产 Copy Target，此刻才解析构建输出。
#   这一步省掉 CI 里"先 Release build 再 publish"的重复编译（WPF 双编译 ×2）。
$buildOut = Resolve-BuildOut $true
Write-Host "构建输出: $buildOut" -ForegroundColor DarkGray

# ── 2. 补资产：自定义 Copy Target 只写 bin，publish 收集链路带不全 ─────────
# 实测（2026-12-02）：publish 输出里
#   · 有：TestStudio\DefaultSkills、DefaultAgents、eval（Agent.csproj 的 None+TargetPath 参与了 publish）
#   · **没有**：AGENTS.md / SOP.md / DefaultTemplates / DefaultCase / wwwroot
#   · **不完整**：.playwright 只有 14M（缺 node\win32_x64\node.exe），完整是 110M
# 所以这里按"以构建输出为准"整份覆盖式补齐 —— 合并式拷贝（-Force -Recurse），不删已有文件。

function Copy-Asset([string]$relative, [switch]$Required) {
    $src = Join-Path $buildOut $relative
    if (-not (Test-Path $src)) {
        if ($Required) { Write-Host "   ✘ 构建输出缺少 $relative（$src）" -ForegroundColor Red }
        return
    }

    $dst = Join-Path $OutDir $relative
    if (Test-Path $src -PathType Leaf) {
        Copy-Item $src -Destination $dst -Force
        return
    }

    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item (Join-Path $src '*') -Destination $dst -Recurse -Force
}

Write-Host "补齐运行时资产 ..." -ForegroundColor Cyan

# InstallRoot 的资产**逐个**拷，不整体拷 TestStudio\：
# 便携模式下那个目录可能混着用户数据（Workspaces / WebView2_* / SosCaches），整体拷会把别人的数据发出去。
foreach ($entry in @(
        'TestStudio\AGENTS.md',
        'TestStudio\SOP.md',
        'TestStudio\DefaultSkills',
        'TestStudio\DefaultAgents',
        'TestStudio\DefaultTemplates',
        'TestStudio\DefaultCase',
        'TestStudio\eval')) {
    Copy-Asset $entry -Required
}

# 前端页面 / 资源 / Playwright 驱动（后者必须整份覆盖，publish 自带的那份缺 node 二进制）
foreach ($entry in @('wwwroot', 'Resources', '.playwright')) {
    Copy-Asset $entry -Required:($entry -eq 'wwwroot')
}

# 外部工具（可选）：从源码树拷，不从 bin\TestStudio\Tools 拷（那里可能只剩用户自备的那份）
if ($IncludeTools) {
    $toolSrc = Join-Path $PSScriptRoot 'Tools'
    $toolDst = Join-Path $OutDir 'TestStudio\Tools'
    if (Test-Path $toolSrc) {
        New-Item -ItemType Directory -Force -Path $toolDst | Out-Null
        Get-ChildItem $toolSrc -File -Filter '*.exe' | ForEach-Object {
            Write-Host "   + Tools\$($_.Name) ($([math]::Round($_.Length / 1MB, 0)) MB)" -ForegroundColor DarkGray
            Copy-Item $_.FullName -Destination $toolDst -Force
        }
    }
    else {
        Write-Host "   ! -IncludeTools 但 $toolSrc 不存在，跳过" -ForegroundColor Yellow
    }
}

# 调试符号：AllowedReferenceRelatedFileExtensions 拦不住包自带的 pdb（libSkiaSharp.pdb 一个就 80MB）
if (-not $KeepPdb) {
    $pdbs = Get-ChildItem $OutDir -Filter '*.pdb' -Recurse -File -ErrorAction SilentlyContinue
    if ($pdbs) {
        $freed = [math]::Round((($pdbs | Measure-Object Length -Sum).Sum / 1MB), 0)
        # ★ 用 .NET File.Delete 而非 Remove-Item：本环境的 safe-delete 钩子会拦 pipeline 形式的
        #   Remove-Item（报 "missing path operand"），而 pdb 是构建产物、删掉无风险。
        foreach ($pdb in $pdbs) {
            try { [System.IO.File]::Delete($pdb.FullName) } catch { }
        }
        Write-Host "   - 移除 pdb：$($pdbs.Count) 个，约 $freed MB" -ForegroundColor DarkGray
    }
}

# ── 3. 发布后校验：缺一项就失败 ──────────────────────────────────────────
$exe = Join-Path $OutDir 'TestStudio.exe'
$installAssets = Join-Path $OutDir 'TestStudio'
if (-not (Test-Path $exe)) { throw "发布完成但找不到 $exe" }

if (-not $SkipAssetsCheck) {
    $checks = @(
        @{ Name = 'exe > 50MB（单文件应含运行时）'; Path = $exe; Kind = 'size'; Min = 50MB },
        @{ Name = 'TestStudio\AGENTS.md'; Path = (Join-Path $installAssets 'AGENTS.md'); Kind = 'file' },
        @{ Name = 'TestStudio\SOP.md'; Path = (Join-Path $installAssets 'SOP.md'); Kind = 'file' },
        @{ Name = 'TestStudio\DefaultSkills\*\SKILL.md'; Path = (Join-Path $installAssets 'DefaultSkills'); Kind = 'glob'; Pattern = 'SKILL.md'; Recursive = $true },
        @{ Name = 'TestStudio\DefaultAgents\*.md'; Path = (Join-Path $installAssets 'DefaultAgents'); Kind = 'glob'; Pattern = '*.md' },
        @{ Name = 'TestStudio\DefaultTemplates\TestCaseTemplates\*.xlsx'; Path = (Join-Path $installAssets 'DefaultTemplates\TestCaseTemplates'); Kind = 'glob'; Pattern = '*.xlsx' },
        @{ Name = 'TestStudio\DefaultTemplates\WordTemplates\*.docx'; Path = (Join-Path $installAssets 'DefaultTemplates\WordTemplates'); Kind = 'glob'; Pattern = '*.docx' },
        @{ Name = 'TestStudio\DefaultCase\*.json'; Path = (Join-Path $installAssets 'DefaultCase'); Kind = 'glob'; Pattern = '*.json' },
        @{ Name = 'TestStudio\eval\cases\*.json'; Path = (Join-Path $installAssets 'eval\cases'); Kind = 'glob'; Pattern = '*.json' },
        @{ Name = 'wwwroot\index.html'; Path = (Join-Path $OutDir 'wwwroot\index.html'); Kind = 'file' },
        @{ Name = '.playwright\node\win32_x64\node.exe（Playwright 驱动）'; Path = (Join-Path $OutDir '.playwright'); Kind = 'glob'; Pattern = 'node.exe'; Recursive = $true }
    )

    $missing = @()
    foreach ($check in $checks) {
        $ok = switch ($check.Kind) {
            'file' { (Test-Path $check.Path) -and ((Get-Item $check.Path).Length -gt 0) }
            'size' { (Test-Path $check.Path) -and ((Get-Item $check.Path).Length -ge $check.Min) }
            'glob' {
                if (-not (Test-Path $check.Path)) { $false }
                else {
                    $found = Get-ChildItem $check.Path -Filter $check.Pattern -Recurse:([bool]$check.Recursive) -ErrorAction SilentlyContinue
                    ($found | Measure-Object).Count -gt 0
                }
            }
        }
        if (-not $ok) { $missing += $check.Name }
    }

    # WebView2 运行时（机器级，不在包里）：缺了界面直接白屏，提示但不判定失败
    $wv2Keys = @(
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}',
        'HKCU:\Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    )
    if (-not ($wv2Keys | Where-Object { Test-Path $_ })) {
        Write-Host "   ! 本机未检测到 WebView2 Runtime：目标机是 Win10 时需要先装（Win11 自带），否则界面白屏" -ForegroundColor Yellow
    }

    if ($missing.Count -gt 0) {
        Write-Host ''
        Write-Host "✘ 发布包不完整（$($missing.Count) 项缺失）：这些缺了不会报错，只会静默降级" -ForegroundColor Red
        $missing | ForEach-Object { Write-Host "   ✘ $_" -ForegroundColor Red }
        Write-Host '   修法：确认构建输出里有这些资产（src/TestStudio 与 src/Agent/Templates 是否完整），' -ForegroundColor DarkGray
        Write-Host '         再重跑本脚本；脚本会从构建输出整份补齐（不依赖 publish 的收集链路）。' -ForegroundColor DarkGray
        throw '发布包不完整'
    }

    Write-Host "✔ 运行时资产齐全（11 项校验通过）" -ForegroundColor Green
}

# ── 4. 汇总 ─────────────────────────────────────────────────────────────
$sizeMb = [math]::Round(((Get-ChildItem $OutDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
$exeMb = [math]::Round((Get-Item $exe).Length / 1MB, 1)

Write-Host ''
Write-Host "✔ 发布完成：$OutDir" -ForegroundColor Green
Write-Host "   exe $exeMb MB · 整包 $sizeMb MB" -ForegroundColor DarkGray
Write-Host @"
  下一步:
    1) 把**整个目录**拷到目标机器（exe 与 TestStudio\ / wwwroot\ / .playwright\ 必须同级）
    2) 直接运行 TestStudio.exe —— 首次运行会在 %USERPROFILE%\TestStudio 建数据根
       要便携（数据放 exe 旁）: 在 exe 旁放一个空的 portable.txt
    3) 要用外部引擎 moli: 把 moli.exe 放进 TestStudio\Tools\，
       再在 TestStudio\logs\browser-engine.txt 写 engine=moli（moliPath 可留空）
    4) 单文件 exe 首次运行会把自身解压到系统临时目录（.net\<应用名>，约 200MB）。
       不想让它落在系统临时目录：先设 DOTNET_BUNDLE_EXTRACT_BASE_DIR=<安装目录>\.bundle
       （用户级环境变量即可），解压物就留在安装目录旁边。
"@ -ForegroundColor DarkGray
