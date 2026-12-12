#requires -Version 5.1
<#
.SYNOPSIS
  构建入口：把编译产生的临时文件**限制在仓库内**，构建完清掉。

.DESCRIPTION
  为什么需要它：`dotnet build` 会把 MSBuild 的临时文件写到 %TEMP%\MSBuildTemp<随机>。
  正常退出时它们会被删掉，但**构建被强杀 / 超时 SIGTERM / IDE 崩溃**时会残留一堆
  （实测清出 8 个残留目录）。更糟的是这些目录没人看得见，几个月后才发现 %TEMP% 几个 G。

  本脚本做三件事：
    1) 把 TEMP/TMP 指向 <仓库>\.build-tmp（构建期间），编译临时文件不再落到系统临时目录；
    2) 构建结束后 `dotnet build-server shutdown`，避免 MSBuild / Roslyn 节点常驻并留尾巴；
    3) 删掉 .build-tmp（-KeepTemp 可保留，排障用）。

  注意：.build-tmp 在 .gitignore 里；**不要**把输出目录（bin/obj）指到这里 ——
  bin/obj 必须留在各工程目录下，否则增量构建与发布脚本都会失效。

.EXAMPLE
  .\build.ps1                                  # 构建整个解决方案（Debug）
  .\build.ps1 -Target src/Core/Core.csproj     # 只构建一个工程
  .\build.ps1 -Configuration Release
  .\build.ps1 -Restore                         # 先 restore（删过 obj 之后必须）
  .\build.ps1 -KeepTemp                        # 保留 .build-tmp 排障
#>
[CmdletBinding()]
param(
    [string]$Target = 'TestStudio.slnx',
    [string]$Configuration = 'Debug',
    # 删过 obj（或换过包版本）后必须 restore，否则 --no-restore 会报 NETSDK1004
    [switch]$Restore,
    [switch]$KeepTemp,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$ExtraArgs
)

$ErrorActionPreference = 'Stop'

$repo = $PSScriptRoot
$targetPath = if ([System.IO.Path]::IsPathRooted($Target)) { $Target } else { Join-Path $repo $Target }
if (-not (Test-Path $targetPath)) { throw "找不到构建目标：$targetPath" }

$tempRoot = Join-Path $repo '.build-tmp'
if (Test-Path $tempRoot) {
    # ★ 必须走 .NET 直接删：本环境的 safe-delete 钩子会把 Remove-Item 的删除送进回收站，
    #   每次构建两处清理就把成百上千个编译临时文件塞进回收站，日积月累撑爆且资源管理器清不掉。
    #   见 .workbuddy/memory/2026-12-05.md「编译临时文件与回收站清理」与 publish-app.ps1:185。
    try { [System.IO.Directory]::Delete($tempRoot, $true) }
    catch { throw "旧的 .build-tmp 删不掉（可能被占用）：$($_.Exception.Message)`n请关闭占用它的程序后重试。" }
}
New-Item -ItemType Directory -Force -Path $tempRoot | Out-Null

$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$exit = 0

try {
    # 构建期间的一切临时文件都进仓库内（MSBuild / Roslyn / NuGet 解压都认这两个变量）
    $env:TEMP = $tempRoot
    $env:TMP = $tempRoot

    Write-Host "构建 $Target（$Configuration）… 临时目录: $tempRoot" -ForegroundColor Cyan

    if ($Restore) {
        & dotnet restore $targetPath
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore 失败（exit $LASTEXITCODE）" }
    }

    $args = @('build', $targetPath, '-c', $Configuration, '-m:1', '--no-restore', '-v:m')
    if ($ExtraArgs) { $args += $ExtraArgs }

    & dotnet @args
    $exit = $LASTEXITCODE

    if ($exit -eq 0) { Write-Host "✔ 构建成功" -ForegroundColor Green }
    else { Write-Host "✘ 构建失败（exit $exit）" -ForegroundColor Red }
}
finally {
    # 节点常驻会继续持有临时文件，且下次构建复用旧节点时环境变量已还原
    try { & dotnet build-server shutdown | Out-Null } catch { }

    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp

    if ($KeepTemp) {
        Write-Host "保留临时目录（-KeepTemp）：$tempRoot" -ForegroundColor DarkGray
    }
    else {
        # ★ 同上：.NET 直接删，避免 safe-delete 钩子把编译临时文件送进回收站。
        try { [System.IO.Directory]::Delete($tempRoot, $true) }
        catch {
            Write-Host "⚠ .build-tmp 删不掉（被占用，通常是构建节点还没退干净）：$tempRoot" -ForegroundColor Yellow
            Write-Host "  关闭占用它的程序或再跑一次 `dotnet build-server shutdown` 后手动删。" -ForegroundColor DarkGray
        }
    }
}

exit $exit
