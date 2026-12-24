<#
.SYNOPSIS
  Drives a real Hangar.App.exe through every page and records screenshots, UI Automation trees and timings.
.DESCRIPTION
  - Never touches real user data: -Root is mandatory and must not be %LocalAppData%\Hangar.
  - Navigates with UI Automation patterns (no mouse/keyboard injection) and captures with PrintWindow.
  - Fails (exit 1) if a page cannot be reached or the app writes logs\ui-unhandled.log.
  - Only ever stops the process it started.
#>
param(
    [Parameter(Mandatory)] [string]$AppExe,
    [Parameter(Mandatory)] [string]$Root,
    [Parameter(Mandatory)] [string]$OutDir,
    [string]$Lang = "en-US",
    [string[]]$Pages = @("catalog", "installed", "updates", "portable", "rehydration", "settings"),
    [int]$Width = 0,
    [int]$Height = 0,
    [int]$SettleSeconds = 12,
    [string]$SearchQuery = "",
    [string[]]$ExtraArgs = @()
)

$ErrorActionPreference = "Stop"
$realRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "Hangar")).TrimEnd('\')
$Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
if ($Root -ieq $realRoot -or $Root.StartsWith("$realRoot\", [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to run UI smoke test against the real user data directory '$realRoot'."
}
New-Item -ItemType Directory -Force -Path $Root, $OutDir | Out-Null
$crashLog = Join-Path $Root "logs\ui-unhandled.log"
if (Test-Path $crashLog) { Remove-Item -Force $crashLog }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if (-not ("HangarSmoke.Native" -as [type])) {
    Add-Type -Namespace HangarSmoke -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
[DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
[DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr v);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
'@
}
[void][HangarSmoke.Native]::SetProcessDpiAwarenessContext([IntPtr](-4))

function Save-Window([IntPtr]$Hwnd, [string]$Path) {
    $r = New-Object HangarSmoke.Native+RECT
    [void][HangarSmoke.Native]::GetWindowRect($Hwnd, [ref]$r)
    $bmp = New-Object System.Drawing.Bitmap(($r.R - $r.L), ($r.B - $r.T))
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    [void][HangarSmoke.Native]::PrintWindow($Hwnd, $hdc, 2)
    $g.ReleaseHdc($hdc); $g.Dispose()
    $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}

$auto = [System.Windows.Automation.AutomationElement]
$tree = [System.Windows.Automation.TreeScope]
function Find-All($El, $Property, $Value) {
    $El.FindAll($tree::Descendants, (New-Object System.Windows.Automation.PropertyCondition($Property, $Value)))
}
function Save-Tree($El, [string]$Path) {
    $El.FindAll($tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object {
        $c = $_.Current
        $b = $c.BoundingRectangle
        "{0}|name={1}|id={2}|focusable={3}|enabled={4}|offscreen={5}|rect={6:N0},{7:N0},{8:N0},{9:N0}" -f `
            $c.ControlType.ProgrammaticName.Replace("ControlType.", ""), $c.Name, $c.AutomationId, $c.IsKeyboardFocusable, $c.IsEnabled, $c.IsOffscreen, $b.X, $b.Y, $b.Width, $b.Height
    } | Set-Content -Path $Path -Encoding utf8
}
function Wait-Idle($Win, [int]$Seconds) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Milliseconds 700
    while ($limit.Elapsed.TotalSeconds -lt $Seconds) {
        # An active ProgressRing is exposed as a ProgressBar control; it leaves the tree when idle.
        $busy = @(Find-All $Win $auto::ControlTypeProperty ([System.Windows.Automation.ControlType]::ProgressBar) | Where-Object { -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Width -lt 60 })
        if ($busy.Count -eq 0) { break }
        Start-Sleep -Milliseconds 250
    }
    Start-Sleep -Milliseconds 400
    [math]::Round($limit.Elapsed.TotalMilliseconds)
}

$argList = @("--root", "`"$Root`"", "--lang", $Lang, "--page", $Pages[0]) + $ExtraArgs
$env:HANGAR_ROOT = $Root
$sw = [Diagnostics.Stopwatch]::StartNew()
$proc = Start-Process -FilePath $AppExe -ArgumentList $argList -PassThru
$failures = @()
$timings = [ordered]@{ lang = $Lang; pages = [ordered]@{} }
try {
    while ($proc.MainWindowHandle -eq [IntPtr]::Zero -and -not $proc.HasExited -and $sw.Elapsed.TotalSeconds -lt 40) {
        Start-Sleep -Milliseconds 25; $proc.Refresh()
    }
    if ($proc.HasExited -or $proc.MainWindowHandle -eq [IntPtr]::Zero) { throw "App did not open a main window (exited=$($proc.HasExited))." }
    $timings.window_ms = [math]::Round($sw.Elapsed.TotalMilliseconds)
    $hwnd = $proc.MainWindowHandle
    $win = $auto::FromHandle($hwnd)
    while (@(Find-All $win $auto::AutomationIdProperty "NavView").Count -eq 0 -and $sw.Elapsed.TotalSeconds -lt 40) { Start-Sleep -Milliseconds 25 }
    $timings.interactive_ms = [math]::Round($sw.Elapsed.TotalMilliseconds)
    if ($Width -gt 0 -and $Height -gt 0) { [void][HangarSmoke.Native]::SetWindowPos($hwnd, [IntPtr]::Zero, 40, 40, $Width, $Height, 0x0014) }
    $timings.dpi = [HangarSmoke.Native]::GetDpiForWindow($hwnd)

    $order = @("catalog", "installed", "updates", "portable", "rehydration", "settings")
    foreach ($page in $Pages) {
        $items = @(Find-All $win $auto::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem) |
            Where-Object { $_.Current.ClassName -eq "Microsoft.UI.Xaml.Controls.NavigationViewItem" })
        $idx = [array]::IndexOf($order, $page)
        if ($items.Count -le $idx) { $failures += "$page`: navigation item not found ($($items.Count) items)"; continue }
        $pageSw = [Diagnostics.Stopwatch]::StartNew()
        $items[$idx].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        if ($page -eq "catalog" -and $SearchQuery) {
            Start-Sleep -Milliseconds 500
            $edit = @(Find-All $win $auto::ControlTypeProperty ([System.Windows.Automation.ControlType]::Edit))[0]
            $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($SearchQuery)
            Start-Sleep -Milliseconds 300
            $btn = @(Find-All $win $auto::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button) | Where-Object { $_.Current.Name -in @("Search", "搜索") -and $_.Current.IsEnabled })
            if ($btn.Count -eq 0) { $failures += "catalog: search button not found" }
            else { $btn[-1].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
        }
        [void](Wait-Idle $win $SettleSeconds)
        $timings.pages[$page] = [math]::Round($pageSw.Elapsed.TotalMilliseconds)
        Save-Window $hwnd (Join-Path $OutDir "$page-$Lang.png")
        Save-Tree $win (Join-Path $OutDir "$page-$Lang.uia.txt")
        if ($proc.HasExited) { throw "App exited while showing '$page'." }
    }
    $proc.Refresh()
    $timings.working_set_mb = [math]::Round($proc.WorkingSet64 / 1MB, 1)
    $timings.private_mb = [math]::Round($proc.PrivateMemorySize64 / 1MB, 1)
}
catch { $failures += $_.Exception.Message }
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
}
if (Test-Path $crashLog) { $failures += "Unhandled UI exception logged:`n$(Get-Content -Raw $crashLog)" }
$timings.failures = $failures
$timings | ConvertTo-Json -Depth 5 | Tee-Object -FilePath (Join-Path $OutDir "ui-smoke-$Lang.json")
if ($failures.Count -gt 0) { exit 1 }
