$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force -Path $dist | Out-Null

Write-Host "=== [1/3] 编译原生 C++ x64 模拟泄漏 DLL (VdeStress.MockNative.dll) ==="
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vsPath = & $vswhere -latest -products * -property installationPath
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"
if (!(Test-Path $vcvars)) { throw "未找到 vcvars64.bat: $vcvars" }

$nativeDir = Join-Path $root "src\VdeStress.MockNative"
$nativeSrc = Join-Path $nativeDir "MockLeakNative.cpp"
$nativeOut = Join-Path $dist "VdeStress.MockNative.dll"
$nativePdb = Join-Path $dist "VdeStress.MockNative.pdb"
$nativeObj = Join-Path $nativeDir "MockLeakNative.obj"
$buildBat = Join-Path $nativeDir "build_native.cmd"

@"
@echo off
call "$vcvars"
if errorlevel 1 exit /b 1
cl /nologo /LD /O2 /Zi /EHsc /MD "$nativeSrc" /Fo:"$nativeObj" /Fe:"$nativeOut" /link /PDB:"$nativePdb" kernel32.lib user32.lib
exit /b %ERRORLEVEL%
"@ | Set-Content -Path $buildBat -Encoding ASCII

& cmd.exe /c $buildBat
if ($LASTEXITCODE -ne 0) { throw "原生 DLL 编译失败 (ExitCode=$LASTEXITCODE)" }

Write-Host "=== [2/3] 编译 .NET Framework 4.8 x64 全部工程 ==="
dotnet build (Join-Path $root "VdeStress.sln") -c Release
if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败 (ExitCode=$LASTEXITCODE)" }

Write-Host "=== [3/3] 汇总发布目录 dist/ ==="
$projects = @("VdeStress.Cli", "VdeStress.Gui", "VdeStress.Host", "VdeStress.Sampler", "VdeStress.MockUi", "VdeStress.EditorHost")
foreach ($p in $projects) {
    $binDir = Join-Path $root "src\$p\bin\Release\net48"
    Copy-Item -Path (Join-Path $binDir "*") -Destination $dist -Recurse -Force
}

Write-Host "=== 构建成功！输出目录: $dist ==="
Get-ChildItem -Path $dist -Filter "*.exe" | Select-Object Name, Length
Get-ChildItem -Path $dist -Filter "VdeStress.MockNative.*" | Select-Object Name, Length
