#requires -Version 5.1
<#
.SYNOPSIS
  发布 TestStudio Agent Host（单文件 exe + 运行时资产 + 部署脚本）。

.DESCRIPTION
  产物结构（OutDir）：
    TestStudio.AgentHost.exe     单文件（自包含 win-x64，含 .NET 运行时）
    TestStudio\                  运行时资产，必须跟 exe 一起拷走
      AGENTS.md / SOP.md / DefaultSkills\ / DefaultAgents\ / config.json（首次运行播种）
    .playwright\                 Playwright 驱动（性能/浏览器类工具用）
    install-host.ps1             注册成 Windows 服务的脚本
    README.md

  注意 .playwright：Playwright 的**浏览器二进制**不在包里（在 %LOCALAPPDATA%\ms-playwright），
  第一次用浏览器类工具前要 `playwright install` 或从开发机拷过去。

.EXAMPLE
  .\publish-host.ps1
  .\publish-host.ps1 -OutDir D:\dist\agenthost
#>
[CmdletBinding()]
param(
    # 输出放在 bin\ 下：主仓库的 .gitignore 已忽略 [Bb]in/，
    # 这样发布产物**天然不会**被 git add 吞进去（2026-11-22 曾把 dist-host 误提交 305k 行）。
    [string]$OutDir = (Join-Path $PSScriptRoot 'bin\publish'),
    [string]$Runtime = 'win-x64',
    [switch]$SkipAssetsCheck
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'AgentHost.csproj'

if (-not (Test-Path $project)) { throw "找不到 $project" }

Write-Host "发布到 $OutDir ..." -ForegroundColor Cyan

# 单文件要点：
#   PublishSingleFile            打成一个 exe
#   IncludeNativeLibrariesForSelfExtract  SQLite 等原生库要能自解压，否则运行期找不到
#   EnableCompressionInSingleFile  压缩（体积 ~161MB → 更小，启动稍慢）
#   DebugType / AllowedReferenceRelatedFileExtensions=none
#                                不带 pdb 与 xml 文档（少约 90MB；libSkiaSharp.pdb 一个就占 80MB）
& dotnet publish $project `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -p:AllowedReferenceRelatedFileExtensions=none `
    -o $OutDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（exit $LASTEXITCODE）" }

# 部署脚本与说明一起进包：否则运维还得回仓库翻
foreach ($file in @('install-host.ps1', 'README.md')) {
    $src = Join-Path $PSScriptRoot $file
    if (Test-Path $src) { Copy-Item $src -Destination $OutDir -Force }
}

$exe = Join-Path $OutDir 'TestStudio.AgentHost.exe'
if (-not (Test-Path $exe)) { throw "发布完成但找不到 $exe" }

if (-not $SkipAssetsCheck) {
    $assets = Join-Path $OutDir 'TestStudio'
    $required = @(
        (Join-Path $assets 'AGENTS.md'),
        (Join-Path $assets 'SOP.md'),
        (Join-Path $assets 'DefaultSkills'),
        (Join-Path $assets 'DefaultAgents')
    )
    $missing = $required | Where-Object { -not (Test-Path $_) }
    if ($missing) {
        Write-Host "✘ 运行时资产缺失（服务能起但提示词/技能不生效）：" -ForegroundColor Red
        $missing | ForEach-Object { Write-Host "   $_" -ForegroundColor Red }
        throw '发布包不完整'
    }
    Write-Host "✔ 运行时资产齐全: $assets" -ForegroundColor Green
}

$sizeMb = [math]::Round(((Get-ChildItem $OutDir -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host ''
Write-Host "✔ 发布完成：$OutDir（共 $sizeMb MB）" -ForegroundColor Green
Write-Host @"
  下一步:
    1) 把整个目录拷到目标机器
    2) 首次运行一次（播种配置 / 看是否缺模型）:
         .\TestStudio.AgentHost.exe --config <产品的 TestStudio\config.json>
    3) 注册成服务（管理员）:
         .\install-host.ps1 -Port 5280 -Model deepSeek-V4
"@ -ForegroundColor DarkGray
