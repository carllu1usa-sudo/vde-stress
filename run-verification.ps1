$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $root "dist\vde-stress.exe"
if (!(Test-Path $exe)) { throw "未找到 $exe，请先运行 build.ps1" }

$runsDir = Join-Path $root "runs"
New-Item -ItemType Directory -Force -Path $runsDir | Out-Null

Write-Host "======================================================================"
Write-Host "  阶段 1：运行 Mock SUT 确定性验收套件（SRS 8.1 7 项场景 + 结果比对）"
Write-Host "======================================================================"
& $exe verify-mock --out (Join-Path $runsDir "mock-verify")
$mockRc = $LASTEXITCODE
Write-Host "Mock SUT 套件退出码: $mockRc"
if ($mockRc -ne 0) { throw "Mock SUT 验证未全部通过 (ExitCode=$mockRc)" }

Write-Host ""
Write-Host "======================================================================"
Write-Host "  阶段 2：运行真实 InsWorks VDE Examples\ToolBlocks 端到端实测"
Write-Host "======================================================================"
$vdeRoot = $env:INSWORKS_VDEROOT
$sampleTolb = Join-Path $vdeRoot "Examples\ToolBlocks\2D_BlobInspection_Demo.tolb"
if (!(Test-Path $sampleTolb)) { throw "未找到 VDE 示例工程: $sampleTolb" }

Write-Host "--- [2.1] 真实工程只读预检 (preflight) ---"
& $exe preflight --project $sampleTolb --vde-root $vdeRoot
Write-Host "Preflight ExitCode: $LASTEXITCODE"

Write-Host "--- [2.2] 模式 A：真实 VDE 连续压测 + 结束无缝六维拆账 ---"
& $exe run --project $sampleTolb --vde-root $vdeRoot --label "vde_blob_formal" --duration 25 --warmup 5 --window 5 --sample-ms 500 --out (Join-Path $runsDir "vde-formal") --allow-concurrent
Write-Host "Mode A Formal ExitCode: $LASTEXITCODE"

Write-Host "--- [2.3] 模式 B：真实 VDE 深度归因（ClrMD + VM区域 + 句柄 + 逐工具时间线）---"
& $exe diagnose --project $sampleTolb --vde-root $vdeRoot --label "vde_blob_diag" --duration 15 --warmup 4 --sample-ms 500 --out (Join-Path $runsDir "vde-diag") --allow-concurrent
Write-Host "Mode B Diagnose ExitCode: $LASTEXITCODE"

Write-Host "=== 全部验证流程执行完毕 ==="
