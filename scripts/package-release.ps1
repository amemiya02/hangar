param(
    [string]$Version = "0.1.3",
    [ValidateSet("x64", "ARM64")]
    [string]$Arch = "x64",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$rid = if ($Arch -eq "ARM64") { "win-arm64" } else { "win-x64" }
if (-not $OutputDir) {
    $OutputDir = Join-Path $repoRoot "artifacts\release"
}

$stageName = "Hangar-$Version-$rid"
$stageDir = Join-Path $OutputDir $stageName
$zipPath = Join-Path $OutputDir "$stageName.zip"
$checksumsPath = Join-Path $OutputDir "SHA256SUMS"

Write-Host "=== 1/4 Building Native C++23 Shims ($Arch) ==="
powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot "src\Hangar.Shim\scripts\build-shims.ps1") -Configuration Release -Arch $Arch
if ($LASTEXITCODE -ne 0) { throw "Shim build failed." }

Write-Host "=== 2/4 Building Hangar.App & Hangar.Cli (Release | $Arch) ==="
dotnet build (Join-Path $repoRoot "src\Hangar.App\Hangar.App.csproj") -c Release -p:Platform=$Arch -p:RuntimeIdentifier=$rid -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "Hangar.App build failed." }

dotnet build (Join-Path $repoRoot "src\Hangar.Cli\Hangar.Cli.csproj") -c Release -p:Platform=$Arch -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "Hangar.Cli build failed." }

Write-Host "=== 3/4 Assembling Unified Portable Distribution ($stageDir) ==="
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

$appBin = Join-Path $repoRoot "src\Hangar.App\bin\$Arch\Release\net10.0-windows10.0.26100.0\$rid"
$cliBin = Join-Path $repoRoot "src\Hangar.Cli\bin\$Arch\Release\net10.0-windows10.0.26100.0"

# Copy WinUI 3 app output (excluding PDBs to keep release archive lean)
Get-ChildItem -Path $appBin | Where-Object { $_.Extension -ne ".pdb" } | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination $stageDir -Recurse -Force
}

# Merge CLI executables & CLI-specific dependencies cleanly alongside Hangar.App.exe
foreach ($cliFile in @("hangar.exe", "hangar.dll", "hangar.deps.json", "hangar.runtimeconfig.json", "System.CommandLine.dll")) {
    $srcFile = Join-Path $cliBin $cliFile
    if (Test-Path $srcFile) {
        Copy-Item -Path $srcFile -Destination $stageDir -Force
    }
}

# Self-update compares this version with the release tag, so a wrong one would offer the same update forever.
foreach ($binary in @("hangar.exe", "hangar.dll", "Hangar.App.exe", "Hangar.App.dll", "Hangar.Core.dll")) {
    $productVersion = (Get-Item (Join-Path $stageDir $binary)).VersionInfo.ProductVersion
    if (($productVersion -split '\+')[0] -ne $Version) {
        throw "$binary has version '$productVersion' instead of '$Version'."
    }
}

# Include LICENSE & READMEs
foreach ($doc in @("LICENSE", "README.md", "README.zh-CN.md")) {
    $docPath = Join-Path $repoRoot $doc
    if (Test-Path $docPath) {
        Copy-Item -Path $docPath -Destination $stageDir -Force
    }
}

Write-Host "=== 4/4 Creating Release Archive & SHA256SUMS ==="
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipFileName = [System.IO.Path]::GetFileName($zipPath)
Set-Content -Path $checksumsPath -Value "$hash  $zipFileName" -Encoding Ascii -NoNewline
Add-Content -Path $checksumsPath -Value "`n" -NoNewline

$sizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)
Write-Host "Packaged $zipPath ($sizeMb MB)"
Write-Host "SHA256:   $hash"
