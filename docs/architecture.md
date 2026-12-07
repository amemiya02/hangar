# Hangar Architecture & Safety Invariants

## 1. Subsystem Overview

| Layer | Project | Responsibilities |
| --- | --- | --- |
| **Core Engine** | `src/Hangar.Core` | Domain contracts, SQLite WAL persistence & migrations (`001_initial.sql`), deterministic `hangar.toml` serializer & diff engine, Heuristic Asset Scorer, Single-Root Path Stripper, Resumable HTTP Range downloader, Archive Extractor (`7z.dll` COM + `System.IO.Compression` + `System.Formats.Tar` + SharpCompress fallback), NTFS Reparse Point / Junction / HardLink manager, Windows Restart Manager lock detector, `IShellLinkW` shortcuts, Token-level `HKCU\Environment` PATH editor, Supply-Chain Security Pipeline (`WinVerifyTrust`, `CredReadW`/`CredWriteW`, `MpCmdRun`, MOTW `Zone.Identifier`), and Concurrent Rehydration Orchestrator. |
| **Native Providers** | `src/Hangar.Providers` | WinGet COM API (`Microsoft.Management.Deployment` via out-of-proc `CoCreateInstance`), Native Scoop local bucket JSON/Git reader, GitHub REST API v3 & GitLab Releases API v4 clients with SQLite `ETag` (`If-None-Match` -> `304 Not Modified`) caching. |
| **Native Shims** | `src/Hangar.Shim` | Ultra-lean C++23 MSVC binaries (~8.5–10 KB, zero external CRT DLL dependencies): `hangar-shim-cli.exe` (CUI, Job Object `KILL_ON_JOB_CLOSE`, `SetConsoleCtrlHandler`) and `hangar-shim-gui.exe` (GUI, zero console flash). |
| **Headless CLI** | `src/Hangar.Cli` | `System.CommandLine` CLI (`hangar.exe`) exposing every workflow for power users, scripting, and automated E2E verification. |
| **Desktop App** | `src/Hangar.App` | Native Windows 11 WinUI 3 (Windows App SDK) app with Mica backdrop, `NavigationView`, CommunityToolkit.Mvvm ViewModels, MOTW/Restart Manager `ContentDialog`s, and Win32 `Shell_NotifyIconW` system tray background update monitor. |

## 2. Portable Filesystem Layout

```text
%LocalAppData%\Hangar\
├── hangar.db                 # SQLite WAL database (strict foreign keys)
├── hangar.toml               # Default declarative machine-state manifest
├── logs\hangar-YYYYMMDD.jsonl # Rotating structured compact-JSON Serilog logs
├── cache\downloads\          # Resumable .part + verified archive cache
├── shims\                    # ONLY directory ever added to user PATH
│   ├── rg.exe                # Native 10 KB C++23 CLI shim
│   └── rg.shim               # UTF-8 manifest: path = ..\apps\ripgrep\current\rg.exe
├── apps\
│   └── <app-id>\
│       ├── 14.1.0\           # Immutable version directory
│       ├── 14.1.1\           # Immutable version directory
│       └── current -> 14.1.1 # NTFS Directory Junction (swapped in-place via FSCTL_SET_REPARSE_POINT)
└── persist\
    └── <app-id>\             # Persistent user data (linked into current via Junction / HardLink)
```

## 3. Non-Negotiable Safety Invariants

1. **Zero CLI Text Scraping:** `WinGetPackageProvider` calls `Microsoft.Management.Deployment` COM directly; `ScoopPackageProvider` parses local JSON manifests directly in C#.
2. **Supply-Chain Gate Before Extraction:** Checksum assets (`SHA256SUMS`, `checksums.txt`, `*.sha256`, `*.sha256sum`) are auto-discovered and verified in constant time; any mismatch aborts before extraction. Extracted binaries are inspected via `WinVerifyTrust`. `Zone.Identifier` ADS is cleared ONLY when verification succeeds AND `ConfirmedMotwRemoval == true`.
3. **Reparse Point Safety:** `ReparsePointManager.SafeDeleteDirectory` checks `FILE_ATTRIBUTE_REPARSE_POINT` on every node before descending and calls `FSCTL_DELETE_REPARSE_POINT` + `RemoveDirectoryW` on junctions/symlinks without traversing into `persist\<app-id>\`.
4. **GitHub/GitLab API Resilience & Credential Safety:** `ETag` headers are stored in SQLite `etag_cache` and re-sent as `If-None-Match` (`304 Not Modified`). Personal tokens are stored strictly in Windows Credential Manager (`CredWriteW` / `CredReadW` / `CredDeleteW`).
5. **Zero PATH Pollution:** `UserPathManager` edits `HKCU\Environment\Path` at the token level using `RegistryValueKind.ExpandString` without expanding existing `%VAR%` entries, adding ONLY `%LocalAppData%\Hangar\shims` and broadcasting `WM_SETTINGCHANGE`.
