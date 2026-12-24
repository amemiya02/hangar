<#
.SYNOPSIS
  Times real hangar.exe invocations against a sandbox root and prints median/min/max per scenario as JSON.
  Compare two builds by passing both: runs are interleaved so background load hits them equally.
#>
param(
    [Parameter(Mandatory)] [string[]]$CliExe,
    [Parameter(Mandatory)] [string]$Root,
    [int]$Iterations = 10,
    [string]$OutFile = "",
    [switch]$IncludeLive
)

$ErrorActionPreference = "Stop"
$realRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "Hangar")).TrimEnd('\')
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
if ($Root -ieq $realRoot -or $Root.StartsWith("$realRoot\", [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to benchmark against the real user data directory '$realRoot'."
}
New-Item -ItemType Directory -Force -Path $Root | Out-Null
$env:HANGAR_ROOT = $Root

$scenarios = [ordered]@{
    "help"           = @("--help")
    "list-db-only"   = @("list", "--db-only")
    "export-db-only" = @("export", "--db-only")
}
if ($IncludeLive) {
    # Read-only queries against the installed WinGet/Scoop providers.
    $scenarios["list-live"] = @("list")
    $scenarios["search-winget"] = @("search", "ripgrep", "-p", "winget")
}

$samples = @{}
foreach ($exe in $CliExe) { & $exe list --db-only --root $Root *> $null }   # warm-up: creates the sandbox DB
foreach ($i in 1..$Iterations) {
    foreach ($name in $scenarios.Keys) {
        foreach ($exe in $CliExe) {
            $argList = $scenarios[$name] + @("--root", $Root, "--lang", "en-US")
            $sw = [Diagnostics.Stopwatch]::StartNew()
            & $exe @argList *> $null
            $sw.Stop()
            if ($LASTEXITCODE -ne 0) { throw "$exe $name exited with $LASTEXITCODE" }
            $key = "$exe|$name"
            if (-not $samples.ContainsKey($key)) { $samples[$key] = [System.Collections.Generic.List[double]]::new() }
            $samples[$key].Add($sw.Elapsed.TotalMilliseconds)
        }
    }
}

$result = foreach ($exe in $CliExe) {
    foreach ($name in $scenarios.Keys) {
        $s = @($samples["$exe|$name"] | Sort-Object)
        [pscustomobject]@{
            exe = $exe; scenario = $name; n = $s.Count
            median_ms = [math]::Round($s[[int][math]::Floor($s.Count / 2)], 1)
            min_ms = [math]::Round($s[0], 1); max_ms = [math]::Round($s[-1], 1)
        }
    }
}
$json = $result | ConvertTo-Json -Depth 4
if ($OutFile) { Set-Content -Path $OutFile -Value $json -Encoding utf8 }
$result | Format-Table scenario, n, median_ms, min_ms, max_ms, exe -AutoSize | Out-String -Width 220
