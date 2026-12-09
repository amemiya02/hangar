param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [ValidateSet("x64", "ARM64")]
    [string]$Arch = "x64"
)

$ErrorActionPreference = "Stop"

$shimDir = Split-Path -Parent $PSScriptRoot
$buildDir = Join-Path $shimDir "build\$Arch-$Configuration"
$outDir = Join-Path $shimDir "out\$Arch"

# Locate Visual Studio / BuildTools with MSVC and bundled CMake
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vsInstalls = @()
if (Test-Path $vswhere) {
    $vsInstalls += & $vswhere -all -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
}
$vsInstalls += @(
    "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools",
    "C:\Program Files\Microsoft Visual Studio\2022\Enterprise",
    "C:\Program Files\Microsoft Visual Studio\2022\Community",
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools"
)

$vcvars = $null
$cmake = (Get-Command cmake -ErrorAction SilentlyContinue).Source

foreach ($root in ($vsInstalls | Select-Object -Unique)) {
    if (-not $root) { continue }
    $candVc = Join-Path $root "VC\Auxiliary\Build\vcvars64.bat"
    if ($Arch -eq "ARM64") {
        $candArm = Join-Path $root "VC\Auxiliary\Build\vcvarsamd64_arm64.bat"
        if (Test-Path $candArm) { $candVc = $candArm }
    }
    if (-not $vcvars -and (Test-Path $candVc)) {
        $vcvars = $candVc
    }
    if (-not $cmake) {
        $candCmake = Join-Path $root "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
        if (Test-Path $candCmake) { $cmake = $candCmake }
    }
}

if (-not $vcvars) { throw "Could not locate MSVC vcvars64.bat via vswhere." }
if (-not $cmake) { throw "Could not locate cmake.exe." }

$ninja = (Get-Command ninja -ErrorAction SilentlyContinue).Source
$selectedGenerator = if ($ninja) { "Ninja" } else { "NMake Makefiles" }
$generatorArgs = if ($ninja) {
    "-G Ninja `"-DCMAKE_MAKE_PROGRAM=$ninja`""
} else {
    "-G `"NMake Makefiles`""
}

$cacheFile = Join-Path $buildDir "CMakeCache.txt"
if (Test-Path $cacheFile) {
    $genLine = Select-String -Path $cacheFile -Pattern '^CMAKE_GENERATOR:INTERNAL=(.+)$' | Select-Object -First 1
    if ($genLine -and $genLine.Matches[0].Groups[1].Value.Trim() -ne $selectedGenerator) {
        Remove-Item -Recurse -Force $buildDir
    }
}

New-Item -ItemType Directory -Force -Path $buildDir, $outDir | Out-Null

$cmd = "`"$vcvars`" && `"$cmake`" -S `"$shimDir`" -B `"$buildDir`" $generatorArgs -DCMAKE_BUILD_TYPE=$Configuration && `"$cmake`" --build `"$buildDir`" --config $Configuration"
Write-Host "Building C++23 shims ($Arch / $Configuration)..."
cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0) {
    throw "CMake/MSVC shim build failed with exit code $LASTEXITCODE"
}

foreach ($bin in @("hangar-shim-cli.exe", "hangar-shim-gui.exe")) {
    $srcBin = Join-Path $buildDir $bin
    if (-not (Test-Path $srcBin)) {
        $srcBin = Join-Path $buildDir "$Configuration\$bin"
    }
    if (-not (Test-Path $srcBin)) {
        throw "Expected shim binary not found: $bin"
    }
    $dstBin = Join-Path $outDir $bin
    Copy-Item -Force $srcBin $dstBin
    $sizeKb = [Math]::Round((Get-Item $dstBin).Length / 1KB, 2)
    Write-Host "Built $dstBin ($sizeKb KB)"
}
