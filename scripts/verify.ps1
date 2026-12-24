<#
.SYNOPSIS
  One-command quality gate: native shims, warnings-as-errors build, all tests, and (optionally) the UI smoke run.
.EXAMPLE
  ./scripts/verify.ps1              # build + tests
  ./scripts/verify.ps1 -Ui          # also drive the real app through every page in a sandbox
#>
param(
    [ValidateSet("Release", "Debug")] [string]$Configuration = "Release",
    [int]$MaxCpu = [Math]::Max(1, [Environment]::ProcessorCount / 2),
    [string]$Filter = "",
    [switch]$SkipBuild,
    [switch]$Ui
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$sandbox = Join-Path ([IO.Path]::GetTempPath()) "hangar-verify-$PID"
$previousRoot = $env:HANGAR_ROOT
$env:HANGAR_ROOT = $sandbox   # nothing below may ever touch %LocalAppData%\Hangar

try {
    if (-not $SkipBuild) {
        if (-not (Test-Path (Join-Path $repo "src/Hangar.Shim/out/x64/hangar-shim-cli.exe"))) {
            & (Join-Path $repo "src/Hangar.Shim/scripts/build-shims.ps1") -Configuration Release -Arch x64
        }
        dotnet build (Join-Path $repo "Hangar.sln") -c $Configuration -p:Platform=x64 "-m:$MaxCpu" -v minimal
        if ($LASTEXITCODE -ne 0) { throw "Build failed." }
    }

    $failed = @()
    foreach ($project in @("Hangar.Core.Tests", "Hangar.Providers.Tests", "Hangar.Integration.Tests", "Hangar.App.Tests")) {
        $testArgs = @("test", (Join-Path $repo "tests/$project/$project.csproj"), "-c", $Configuration, "-p:Platform=x64", "--no-build")
        if ($Filter) { $testArgs += @("--filter", $Filter) }
        dotnet @testArgs
        if ($LASTEXITCODE -ne 0) { $failed += $project }
    }
    if ($failed) { throw "Tests failed: $($failed -join ', ')" }

    if ($Ui) {
        $app = Join-Path $repo "src/Hangar.App/bin/x64/$Configuration/net10.0-windows10.0.26100.0/win-x64/Hangar.App.exe"
        foreach ($lang in @("en-US", "zh-CN")) {
            & (Join-Path $PSScriptRoot "ui-smoke.ps1") -AppExe $app -Root $sandbox -OutDir (Join-Path $repo "artifacts/ui-smoke") -Lang $lang
            if ($LASTEXITCODE -ne 0) { throw "UI smoke failed ($lang)." }
        }
    }
    Write-Host "VERIFY OK"
}
finally {
    $env:HANGAR_ROOT = $previousRoot
    if (Test-Path $sandbox) { Remove-Item -Recurse -Force $sandbox -ErrorAction SilentlyContinue }
}
