<div align="center">

<img src="assets/hangar-icon.png" width="128" height="128" alt="Hangar Icon" />

# Hangar

**Native Windows unified package manager, atomic portable software runtime, and declarative machine-state manager.**

<p>
  <strong>English</strong> · <a href="README.zh-CN.md">简体中文</a>
</p>

<p>
  <a href="https://github.com/amemiya02/hangar/releases/tag/v0.1.2">
    <img src="https://img.shields.io/badge/release-v0.1.2-0078D4?style=flat-square&logo=github" alt="Release v0.1.2" />
  </a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20(x64%20%7C%20ARM64)-0078D4?style=flat-square&logo=windows11" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/.NET-10%20LTS-512BD4?style=flat-square&logo=dotnet" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/UI-WinUI%203%20%2F%20Mica-00A4EF?style=flat-square" alt="WinUI 3" />
  <img src="https://img.shields.io/badge/shims-C%2B%2B23%20(8.5%E2%80%9310%20KB)-00599C?style=flat-square&logo=cplusplus" alt="C++23 Shims" />
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/license-MIT-2EA043?style=flat-square" alt="MIT License" />
  </a>
</p>

</div>

---

**Hangar** unifies **WinGet**, **Scoop**, and **arbitrary GitHub/GitLab Release archives** behind a single native Windows 11 desktop experience and headless CLI — engineered for atomic upgrades, instant millisecond rollbacks, supply-chain security, declarative `hangar.toml` workstation rehydration, and **zero `PATH` pollution**.

No fragile `winget.exe` text scraping. No slow PowerShell polling loops. No broken shortcuts or wiped user configs on upgrade.

## Screenshots

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/01-installed.png" alt="Unified Installed Inventory" />
      <br /><sub><b>Unified Installed Inventory</b> — Live WinGet COM enumeration, Scoop apps, and Portable retained version rollback</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/02-portable.png" alt="Portable Runtime and Heuristic Asset Scorer" />
      <br /><sub><b>Portable Runtime &amp; Heuristic Asset Scorer</b> — Inspect GitHub/GitLab releases, live asset scoring, and Regex/Glob overrides</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/03-rehydration.png" alt="Declarative Machine State" />
      <br /><sub><b>Declarative Machine State (<code>hangar.toml</code>)</b> — Export workstation state, preview <code>Desired − Actual</code> diff, and rehydrate concurrently</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/04-settings.png" alt="Settings, Auto-Update and Security Vault" />
      <br /><sub><b>Self-Update, Security &amp; Audit Trail</b> — One-click verified self-update with restart, Windows Credential Manager vault, and SQLite audit logs</sub>
    </td>
  </tr>
</table>

---

## Core Capabilities

### 1. Native Providers — Zero Fragile CLI Scraping
| Provider | Native Integration | Why It Matters |
| --- | --- | --- |
| **WinGet** | Official `Microsoft.Management.Deployment` COM API (OutOfProc `DllGetActivationFactory` + `.winmd` marshaling) | Never spawns `winget.exe` or parses localized stdout tables; structured install/upgrade progress and exact COM status codes. |
| **Scoop** | Direct C# JSON parsing of local Git buckets (`buckets/*/bucket/*.json`) and native `git pull --ff-only` | Instant browsing, search, and update detection with zero PowerShell startup overhead. |
| **Portable (GitHub / GitLab / Direct URLs)** | GitHub REST v3 & GitLab Releases v4 with persistent SQLite `ETag` (`If-None-Match` → `304 Not Modified`) | Update checks consume **zero API rate-limit quota** when unchanged; supports self-hosted GitLab and arbitrary archive URLs. |

### 2. Atomic Portable Runtime, Instant Rollback & Persist Safety
- **Immutable Version Layout:**
  ```text
  %LocalAppData%\Hangar\
  ├── hangar.db                   # SQLite (WAL mode, strict foreign keys)
  ├── shims\                      # ONLY directory added to user PATH
  │   ├── rg.exe                  # 10 KB native C++23 CLI shim
  │   └── rg.shim                 # UTF-8 manifest: path = ..\apps\ripgrep\current\rg.exe
  ├── apps\<app-id>\
  │   ├── 14.1.0\                 # Immutable retained version
  │   ├── 14.1.1\                 # Immutable retained version
  │   └── current -> 14.1.1       # NTFS Directory Junction (swapped in-place via FSCTL_SET_REPARSE_POINT)
  └── persist\<app-id>\           # Persistent user data linked via Junctions (dirs) or Hard Links (files)
  ```
- **Windows Restart Manager Lock Detection:** Before swapping `current`, Hangar queries `RmStartSession` / `RmRegisterResources` / `RmGetList` to detect running processes locking active binaries and lets you gracefully close them or defer the swap.
- **Reparse-Point-Safe Deletion:** Every upgrade and uninstall checks `FILE_ATTRIBUTE_REPARSE_POINT` and unlinks junctions directly (`FSCTL_DELETE_REPARSE_POINT`) without ever recursing into `persist\<app-id>\`.
- **Deterministic Archive Extraction:** Supports `.zip`, `.7z` (native `7z.dll` COM bindings + `SharpCompress` fallback), `.tar.gz`, `.tar.xz`, and standalone `.exe`, with automatic single-root folder stripping and strict Zip-Slip / ADS path-traversal protection.
- **Upgrade-Proof Start Menu Shortcuts:** Created and cleaned via native Win32 `IShellLinkW` pointing to `current\<exe>`.

### 3. Ultra-Lean C++23 Native Shims (8.5–10 KB)
- **`hangar-shim-cli.exe` (10.0 KB, Console Subsystem):** Inherits `stdin`/`stdout`/`stderr`, forwards exact child exit codes, binds child trees to a Windows **Job Object** (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) to prevent orphaned processes, and registers `SetConsoleCtrlHandler` for clean `Ctrl+C`/`Ctrl+Break` forwarding.
- **`hangar-shim-gui.exe` (8.5 KB, Windows GUI Subsystem):** Launches portable GUI apps with **zero flashing console window** and preserves the expected working directory.
- **Zero External Runtime Dependencies:** Imports only `kernel32.dll`.
- **Zero `PATH` Pollution:** Edits `HKCU\Environment\Path` at the token level (`REG_EXPAND_SZ`, preserving unexpanded `%VAR%` entries), adding **only** `%LocalAppData%\Hangar\shims` and broadcasting `WM_SETTINGCHANGE`.

### 4. Supply-Chain Security Pipeline
- **Automatic Checksum Verification:** Discovers `SHA256SUMS`, `checksums.txt`, `*.sha256`, and `*.sha256sum` assets and verifies SHA-256 in constant time prior to extraction — aborting immediately on mismatch.
- **Authenticode Inspection:** Calls native Win32 `WinVerifyTrust` + `WTHelper*` + `CertGetNameStringW` to surface signature trust status and publisher identity on extracted `.exe`/`.dll` binaries.
- **Optional Windows Defender Scan:** Invokes `MpCmdRun.exe -Scan -ScanType 3 -File <path> -DisableRemediation` on demand.
- **Mark of the Web (MOTW) Compliance:** Preserves `Zone.Identifier` ADS until verification passes **and** the user explicitly confirms installation.
- **Credential Safety:** Optional GitHub/GitLab PATs are stored exclusively in **Windows Credential Manager** (`CredWriteW` / `CredReadW` / `CredDeleteW`), never in plaintext config files.

### 5. Self-Update with Automatic Restart, On-Demand UAC Elevation & Bilingual i18n
- **Verified Self-Update:** Checks `amemiya02/hangar` GitHub Releases (with ETag `304 Not Modified` caching), verifies `SHA256SUMS`, stages the verified archive, launches a detached native swap worker (`hangar self-update-apply`), waits for the active Hangar process to exit cleanly, replaces the installation binaries with retry backoff, and **automatically relaunches Hangar**.
- **On-Demand Single-UAC Elevation (Zero Startup Prompts):** Runs as a standard user by default so daily browsing, Scoop, portable runtime upgrades, drag-and-drop, and startup workflows stay frictionless. When batch-updating WinGet system packages (or via the title bar / Updates page / system tray **Restart as Admin** action), Hangar prompts for UAC once, preserves your user `--root` directory and active page, and automatically resumes batch upgrades without repeated UAC prompts.
- **Built-in English & Simplified Chinese (`zh-CN`) i18n:** Automatically detects Windows UI language, supports instant runtime switching without restart in **Settings → Language / 语言**, and persists preferences in SQLite (`hangar lang auto|en-US|zh-CN` or `--lang`).

---

## Quick Start

### Install from GitHub Releases
1. Download `Hangar-0.1.2-win-x64.zip` (and `SHA256SUMS`) from [Releases](https://github.com/amemiya02/hangar/releases/tag/v0.1.2).
2. Extract to a clean tools directory (for example `E:\Tools\Hangar`).
3. Launch **`Hangar.App.exe`** for the Windows 11 Fluent desktop UI, or run **`hangar.exe`** from your terminal:

```powershell
# Verify SQLite WAL, WinGet COM, 7z.dll, and Windows Defender status
hangar doctor

# Register ONLY %LocalAppData%\Hangar\shims in your user PATH
hangar path ensure

# Preview Heuristic Asset Scorer rankings for any GitHub/GitLab repo
hangar inspect-release BurntSushi/ripgrep

# Install a portable GitHub release with shims, persistent config, checksum check & MOTW confirmation
hangar install BurntSushi/ripgrep --provider portable --shim rg=rg.exe --persist config --require-checksum --confirm-motw

# Instant rollback to a retained version
hangar rollback ripgrep 14.1.0

# Check for Hangar self-updates and restart automatically
hangar self-update
```

---

## Declarative Machine State (`hangar.toml`)

Export your current workstation setup into a deterministic, Git-friendly `hangar.toml` and rehydrate any new Windows machine idempotently:

```toml
schema_version = 1
machine_name = "DEV-WORKSTATION"

[settings]
max_concurrency = 4
run_defender_scan = false
require_checksum_verification = true
prune_unmanaged_packages = false

[[winget]]
id = "Git.Git"
source = "winget"
scope = "machine"

[[scoop]]
bucket = "extras"
name = "lazygit"

[[portable]]
id = "ripgrep"
repo = "BurntSushi/ripgrep"
source = "github"
version = "14.1.1"
asset_match = ".*x86_64-pc-windows-msvc\\.zip$"
asset_match_mode = "regex"
strip_root = true
persist = ["config"]

[[portable.shims]]
name = "rg"
target = "rg.exe"
args = "--smart-case"

[[dsc]]
name = "windows-dev-baseline"
configuration_file = "configs/windows-dev.dsc.yaml"
accept_agreements = true
```

```powershell
hangar export --output hangar.toml
hangar diff hangar.toml
hangar apply hangar.toml --confirm-motw
```

---

## CLI Command Reference

| Command | Description |
| --- | --- |
| `hangar search <query> [-p winget\|scoop\|portable]` | Unified search across WinGet COM, Scoop buckets, and GitHub |
| `hangar list [-p ...] [--json]` | List installed packages across all providers |
| `hangar updates [-p ...] [--json]` | Check available updates (ETag 304 cached for GitHub/GitLab) |
| `hangar install <id> [options]` | Install a WinGet, Scoop, or Portable package |
| `hangar upgrade <id> [--force-close]` | Atomic upgrade with Restart Manager lock handling |
| `hangar rollback <app-id> <version>` | Instant NTFS Junction rollback to a retained version |
| `hangar uninstall <id> [--purge-persist]` | Reparse-safe uninstall (preserves `persist\` by default) |
| `hangar export [-o hangar.toml]` | Export machine state to deterministic TOML |
| `hangar diff <hangar.toml>` | Compute `Desired − Actual` plan without making changes |
| `hangar apply <hangar.toml>` | Concurrent, idempotent rehydration with retries & DSC |
| `hangar inspect-release <repo> [--match ...]` | Inspect GitHub/GitLab assets with Heuristic Asset Scorer |
| `hangar scan [directory]` | Discover existing portable apps inside a local folder (e.g., `E:\Tools`) |
| `hangar adopt <folder> [--repo <owner/repo>]` | Adopt an existing portable folder into Hangar for unified tracking & safe in-place upgrades |
| `hangar portable-dir [directory\|--reset]` | View, set, or reset the custom default directory for portable apps |
| `hangar verify <file> [--sha256 ...] [--defender]` | Standalone SHA-256, `WinVerifyTrust`, MOTW & Defender check |
| `hangar token set\|status\|delete <provider>` | Manage GitHub/GitLab PATs in Windows Credential Manager |
| `hangar path ensure\|remove` | Token-level `HKCU\Environment` PATH management |
| `hangar lang [auto\|en-US\|zh-CN]` | View or persist display language (English / Simplified Chinese) |
| `hangar self-update [--check]` | Check & apply verified Hangar self-update with restart |
| `hangar doctor` | Run diagnostics across SQLite, WinGet COM, 7z.dll, and Defender |

---

## Building from Source

### Prerequisites
- Windows 10 (2004+) or Windows 11 (x64 / ARM64)
- [.NET 10 SDK](https://dotnet.microsoft.com/) (or newer)
- Visual Studio 2022+ Build Tools with C++23 (MSVC) & CMake (for building native shims)

### Build & Test
```powershell
# 1. Build native C++23 shims (hangar-shim-cli.exe & hangar-shim-gui.exe)
powershell -NoProfile -ExecutionPolicy Bypass -File src/Hangar.Shim/scripts/build-shims.ps1 -Configuration Release -Arch x64

# 2. Build the full .NET 10 solution (Core, Providers, CLI, WinUI 3 App)
dotnet build Hangar.sln -c Release -p:Platform=x64

# 3. Run all unit, provider, and integration tests
dotnet test Hangar.sln -c Release -p:Platform=x64 --no-build
```

For architectural deep dives and database schema documentation, see [docs/architecture.md](docs/architecture.md).

## License

Licensed under the [MIT License](LICENSE).
