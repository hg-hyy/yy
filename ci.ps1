#requires -Version 5.1
<#
.SYNOPSIS
  CI 入口（Windows）：还原 → 构建 → 单测 → 契约门禁 →（可选）发布。
  任何 CI 系统只要能在 Windows 上执行 `powershell -File ci.ps1`，就能接。

.DESCRIPTION
  为什么要有这一层：仓库里已经有四个入口（build.ps1 / Tests / verify-all.sh / publish-app.ps1），
  各自解决一个具体问题（临时目录、bin 被锁、离线门禁、发布资产）。CI 配置里逐条拼命令，
  一旦某处改了（比如发布资产清单），流水线会**静默跑旧流程**。所以统一收在这一个脚本里。

  步骤与判据：
    1. 环境     dotnet --info（SDK 版本不对时后面全错，先打出来）
    2. 还原     dotnet restore TestStudio.slnx
    3. 构建     build.ps1（临时文件留在仓库内，构建完自删）
    4. 单测     Tests/StudioTest（xUnit v3，Test.exe 可直接跑）
    5. 门禁     src/ChatModule/tools/verify-all.sh（30 套契约，需 Git Bash）
    5b. QA门禁  src/ChatModule/tools/qa-gates（links/quotes 自测 + 夹具负控制，需 Python）
    6. 发布     publish-app.ps1（-Publish 才跑；自带 11 项资产校验）

  设计取舍：
    · **默认串行（-m:1）**：并行构建在这台机器上触发过 MSB4166 + 配额不足（内存耗尽），
      门禁还要求 `TrimNonWindowsRuntimeAssets` 不并发抢 .playwright（MSB3231）。
      牺牲速度换稳定 —— CI 上一次跑 20~40 分钟是可以接受的，跑挂了重试才贵。
    · **临时文件不落系统临时目录**：走 build.ps1 / verify-all.sh 的重定向（见 docs/build-optimization §9）。
    · **测试与门禁都可以单独跳过**：-SkipTests / -SkipGates，用于只验证打包的流水线。

.EXAMPLE
  .\ci.ps1                        # 完整流水线（构建 + 单测 + 门禁）
  .\ci.ps1 -SkipGates             # 只想快速拿构建/单测结果
  .\ci.ps1 -Publish               # 再加一步单文件发布 + 资产校验
  .\ci.ps1 -Publish -OutDir D:\artifacts\teststudio
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [switch]$Publish,
    [string]$OutDir,
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [switch]$SkipGates,
    # ★ 2026-12-12：**默认跑全量**（4,186 条 / 90 秒），-FastTests 才退回 112 条子集。
    #   原来默认只跑 11 个类（2.7%），理由是"全量有个未定位的挂点"。实测那个挂点
    #   在当前环境不复现（全量 90 秒、1 failed 且是测试自身竞态，已修）。
    #   拿 2.7% 的覆盖率当门禁，等于没有门禁 —— 这一条比任何新门禁都重要。
    [switch]$FastTests,
    # 单测超时（分钟）：整套测试里若有等待外部环境的用例，CI 不能无限挂
    [int]$TestTimeoutMinutes = 30,
    # 只打印将要执行的步骤，不做任何事（CI 配置自检用）
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$repo = $PSScriptRoot
$steps = New-Object System.Collections.ArrayList

function Step([string]$name, [scriptblock]$body) {
    [void]$steps.Add([pscustomobject]@{ Name = $name; Body = $body })
}

Step '环境' {
    & dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'dotnet 不可用：CI 机器需装 .NET 10 SDK' }
    Write-Host ("  运行时：" + ((& dotnet --list-runtimes) -join '; ')) -ForegroundColor DarkGray
}

Step '还原' {
    & dotnet restore (Join-Path $repo 'TestStudio.slnx')
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore 失败（exit $LASTEXITCODE）" }
}

Step '构建' {
    & (Join-Path $repo 'build.ps1') -Target 'TestStudio.slnx' -Configuration $Configuration
    if ($LASTEXITCODE -ne 0) { throw "构建失败（exit $LASTEXITCODE）" }
}

Step '单测' {
    # xUnit v3 工程会产出可直接运行的 Test.exe；先构建再跑（构建失败=编译错误，不能算测试失败）
    & dotnet build (Join-Path $repo 'Tests/StudioTest/Test.csproj') -c $Configuration -m:1 --no-restore -v:m
    if ($LASTEXITCODE -ne 0) { throw "测试工程编译失败（exit $LASTEXITCODE）" }

    $exe = Join-Path $repo "Tests/StudioTest/bin/$Configuration/net10.0-windows10.0.19041.0/Test.exe"
    if (-not (Test-Path $exe)) { throw "找不到 $exe（测试工程输出路径变了？）" }

    # ★★★ 2026-12-09：钉死「仓库内 Test.exe」口径，并**验证它不是旧的**。
    #   为什么必须加这道闸：`dotnet build` 在"看起来是最新"时会跳过编译，
    #   而 bin 里上一次的 Test.dll 照样能跑 —— 改的代码根本没进二进制，跑出来的绿是假绿。
    #   判据只认时间戳：Test.dll 不能旧于 src/Tests 下最新的源文件。
    #   （本仓已经因为"旧 dll 假绿"误判过一次，这条是那次事故的机器化版本。）
    $dll = Join-Path (Split-Path $exe) 'Test.dll'
    if (-not (Test-Path $dll)) { throw "找不到 $dll" }
    $newestSource = Get-ChildItem -Path (Join-Path $repo 'src'), (Join-Path $repo 'Tests') -Recurse -File `
            -Include '*.cs', '*.xaml' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($newestSource -and (Get-Item $dll).LastWriteTime -lt $newestSource.LastWriteTime) {
        throw "Test.dll（$((Get-Item $dll).LastWriteTime)）比源文件 $($newestSource.Name)（$($newestSource.LastWriteTime)）旧 —— 这次跑的是旧二进制，结果是假绿"
    }
    Write-Host "  二进制新鲜度: OK（Test.dll $((Get-Item $dll).LastWriteTime)）" -ForegroundColor DarkGray

    Push-Location (Split-Path $exe)
    try {
        # 输出同时写文件与控制台：测试跑很久时 CI 日志里能看到进度，失败时也能回看完整输出。
        $artifacts = Join-Path $repo '.ci-artifacts'
        New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
        $outLog = Join-Path $artifacts 'tests.out'

        # ★ 不用 Start-Process：Windows 环境里若同时存在 HTTPS_PROXY 与 https_proxy
        #   （大小写不同但语义相同），Start-Process 复制环境字典时会抛
        #   "已添加项。字典中的关键字..."，测试根本没跑起来。
        #   超时交给 CI 平台自己的 job timeout（GitHub Actions / Jenkinsfile 都设了 90 分钟）。
        # ★ 串行 + 稳定子集（CI 默认）：
        #   · 进程级静态表（DataRoot.Override / BrowserEngineManager.ConfigPathOverride ...）
        #     在并行下互相污染：实测并行 23 个 FAIL、串行只剩 1 个；
        #   · 那 1 个是 NavigationPerformanceTests 的 Playwright.Chromium.LaunchAsync，
        #     没浏览器二进制时会挂住整套件 ⇒ 标了 Category=LiveBrowser，全量模式跳过它；
        #   · 全量套件目前仍有一个未定位的挂点（10 分钟不结束、0 FAIL），所以默认只跑
        #     ★ 2026-12-12：默认改成全量；-FastTests 才退回子集（见参数注释）。
        $testArgs = [System.Collections.ArrayList]@('-parallel', 'none')
        if (-not $FastTests) {
            [void]$testArgs.Add('-notrait')
            [void]$testArgs.Add('Category=LiveBrowser')
            # ★ 2026-12-12：LiveSos 一起排除。SosSyncSearchE2ETests 连的是内网 192.168.5.19:7555，
            #   GitHub runner 上没有这个网段 ⇒ 必然超时失败（实测第一次全量就是它唯一红的）。
            #   它自己是 [Trait("Category","LiveSos")]，文档也写了"全量回归用 -notrait Category=LiveSos"，
            #   只是 CI 从来没加过这一行。
            [void]$testArgs.Add('-notrait')
            [void]$testArgs.Add('Category=LiveSos')
        }
        else {
            foreach ($class in @(
                    'StudioTest.AgentEvalTests',
                    'StudioTest.EvalConsoleWiringTests',
                    'StudioTest.MoliVersionTests',
                    'StudioTest.MoliPathResolutionTests',
                    'StudioTest.DataRootMigrationTests',
                    'StudioTest.DataRootLayoutNormalizeTests',
                    'StudioTest.DataRootLegacyLogTests',
                    'StudioTest.DataRootLayoutTests',
                    'StudioTest.TemplateSeedTests',
                    'StudioTest.BrowserEngineManagerTests',
                    'StudioTest.TestStudioChainTests')) {
                [void]$testArgs.Add('-class')
                [void]$testArgs.Add($class)
            }
        }

        & $exe @testArgs 2>&1 | Tee-Object -FilePath $outLog
        $code = $LASTEXITCODE

        if ($code -ne 0) { throw "单测失败（exit $code，完整日志 $outLog）" }
    }
    finally { Pop-Location }
}

Step '门禁' {
    $bash = Get-Command bash -ErrorAction SilentlyContinue
    if (-not $bash) { throw '门禁需要 Git Bash（verify-all.sh）：CI 机器请装 Git for Windows 并把 bash 加进 PATH' }

    & bash (Join-Path $repo 'src/ChatModule/tools/verify-all.sh')
    if ($LASTEXITCODE -ne 0) { throw "契约门禁失败（exit $LASTEXITCODE）" }
}

Step 'QA 门禁脚本' {
    # ★ 2026-12-08（QA-ICM Phase 0）：links / quotes 的自测 + 夹具负控制。
    #   为什么必须在 CI 里跑：这两个脚本是"后面所有'已检查'的前提"，
    #   尤其 quotes.py 的 CJK 归一化 —— 原实现会把中文引文抹成空串而全部通过（假绿）。
    if ($SkipGates) { Write-Host '  跳过（-SkipGates）' -ForegroundColor DarkGray }
    else {
        $python = Get-Command python -ErrorAction SilentlyContinue
        if (-not $python) {
            # 显式降级：不静默通过，也不让本地开发机因为没装 Python 而红。
            Write-Warning 'QA 门禁脚本未执行：未找到 python（CI 的 windows-latest 自带，本地可装 Python 3.10+）'
        }
        else {
            $qaDir = Join-Path $repo 'src/ChatModule/tools/qa-gates'
            Push-Location $qaDir
            try {
                & python -m unittest discover -s tests -v 2>&1 | Tee-Object -FilePath (Join-Path $qaDir 'qa-gates-tests.log')
                if ($LASTEXITCODE -ne 0) { throw "QA 门禁脚本自测失败（exit $LASTEXITCODE）" }

                & python -I (Join-Path $qaDir 'links.py') (Join-Path $qaDir 'tests/fixtures/good')
                if ($LASTEXITCODE -ne 0) { throw 'QA links 在 golden fixture 上不通过（误报？）' }
            }
            finally { Pop-Location }
        }
    }
}

Step '发布' {
    # ★ 2026-12-03：删掉"发布前置 Release 构建"。dotnet publish 自己会完整编译并触发
    #   AfterTargets=Build 的资产 Copy Target（AGENTS/wwwroot/DefaultTemplates 等），
    #   publish-app.ps1 也已把资产检查移到 publish 之后。
    #   以前这里先 Release build 再 publish 又编一遍，WPF 双编译白烧 2~3 分钟。
    # -NoR2R：R2R 本机码预编译实测卡 crossgen2 10+ 分钟（143 / NETSDK1096）；
    #  CI 出包是给人验证/分发的，用快速档即可。要 R2R 正式包在 CI 里改成 -PublishR2R。
    $publishArgs = @{ NoR2R = $true }
    if ($OutDir) { $publishArgs['OutDir'] = $OutDir }
    & (Join-Path $repo 'src/TestStudio/publish-app.ps1') @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "发布失败（exit $LASTEXITCODE）" }
}

# ── 按开关过滤 ───────────────────────────────────────────────────────────
$plan = $steps | Where-Object {
    switch ($_.Name) {
        '构建' { -not $SkipBuild }
        '单测' { -not $SkipTests }
        '门禁' { -not $SkipGates }
        '发布' { [bool]$Publish }
        default { $true }
    }
}

Write-Host ''
Write-Host "===== TestStudio CI（$Configuration）=====" -ForegroundColor Cyan
Write-Host ("步骤: " + (($plan | ForEach-Object { $_.Name }) -join ' → ')) -ForegroundColor DarkGray

if ($DryRun) {
    Write-Host '（-DryRun：只列步骤，不执行）' -ForegroundColor Yellow
    exit 0
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$index = 0
foreach ($step in $plan) {
    $index++
    Write-Host ''
    Write-Host "[$index/$($plan.Count)] $($step.Name) …" -ForegroundColor Cyan
    $stepSw = [System.Diagnostics.Stopwatch]::StartNew()
    try {
        & $step.Body
    }
    catch {
        $stepSw.Stop()
        Write-Host ''
        Write-Host "✘ 失败于「$($step.Name)」（$([math]::Round($stepSw.Elapsed.TotalSeconds)) 秒）：$($_.Exception.Message)" -ForegroundColor Red
        exit 1
    }
    $stepSw.Stop()
    Write-Host "  ✔ $($step.Name) 用时 $([math]::Round($stepSw.Elapsed.TotalSeconds)) 秒" -ForegroundColor Green
}

$sw.Stop()
Write-Host ''
Write-Host "✔ 全部通过：$([math]::Round($sw.Elapsed.TotalMinutes, 1)) 分钟" -ForegroundColor Green
exit 0
