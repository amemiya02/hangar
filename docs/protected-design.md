# Protected design

Code that can look redundant but prevents a known failure or keeps a documented promise.
Read this before deleting or simplifying anything listed here; strengthening is welcome, weakening needs an owner decision.
Line numbers in the first list refer to v0.1.2 (`f1de251`); entries that the overhaul changed say so.
What the overhaul added is in its own list below.

## Do not remove

- **SafeDeleteDirectory / RemoveReparsePointOnly: attribute check on every node, FSCTL_DELETE_REPARSE_POINT then RemoveDirectoryW, tolerance of not-found, read-only attribute clearing**
  - Where: src/Hangar.Core/Runtime/ReparsePointManager.cs:207-337, 411-429 (introduced in dcdd7ce)
  - Why: Documented invariant 3: deletion must never traverse a junction into persist\<app-id>. Do not replace it with Directory.Delete(path, true) or a shorter enumeration. Every caller (staging, version dir, uninstall, self-update staging) relies on it.
- **CreateOrSwapJunction in-place FSCTL_SET_REPARSE_POINT swap, refusal to overwrite a non-empty real directory or a file, BACKUP_SEMANTICS + OPEN_REPARSE_POINT handle flags, DangerousAddRef/Release around DeviceIoControl**
  - Where: src/Hangar.Core/Runtime/ReparsePointManager.cs:41-125, 360-405 (introduced in dcdd7ce)
  - Why: README and architecture promise that `current` is switched atomically in place. Delete-then-create leaves a window with no `current`; dropping the refusal checks can destroy real user directories.
- **Extract to `<version>.staging`, lock check before replacing the same version directory, Directory.Move into place, cleanup in catch**
  - Where: src/Hangar.Core/Runtime/PortableRuntimeService.cs:95-151 (introduced in dcdd7ce)
  - Why: An interrupted or malicious archive must never leave a half-populated immutable version directory. The second lock check looks duplicated with the one before the swap but covers a different directory (reinstall of the same version).
- **Restart Manager check before swap and deferred swap: CurrentVersion stays old, status PendingSwap, version row not active**
  - Where: src/Hangar.Core/Runtime/PortableRuntimeService.cs:156-260; src/Hangar.Providers/Portable/PortableReleaseProvider.cs:277-279 (introduced in dcdd7ce)
  - Why: Documented lock promise. The `deferredSwap && previousVersion is not null` and `!deployResult.DeferredSwap` conditions keep the DB equal to what `current` really points to. The integration test RestartManagerDetectsLockingProcessAndDefersAtomicSwap covers it.
- **Rollback and uninstall fall back to a lookup by PackageId when the canonical id (built from source) is missing; rollback re-wires persist links before swapping**
  - Where: src/Hangar.Core/Runtime/PortableRuntimeService.cs:337-385, 415-422 (introduced in dcdd7ce)
  - Why: The CLI rollback command never passes a source, so it defaults to 'github'. Without the fallback, gitlab/direct/scoop/local apps cannot be rolled back. Persist links must exist in the old version dir or user data appears lost after rollback.
- **Persist wiring: existing data in persist wins over shipped defaults; junction for directories, hard link for files; path resolved through ResolveSafeDestinationPath**
  - Where: src/Hangar.Core/Runtime/PortableRuntimeService.cs:743-850 (introduced in dcdd7ce)
  - Why: README promise of no wiped user configuration on upgrade, plus path-escape protection for user or manifest supplied persist entries.
- **External adopted folder handling: IsExternalInPlaceInstall, 'untrack' instead of delete on uninstall, Trim/GetFullPath normalisation**
  - Where: src/Hangar.Core/Runtime/PortableRuntimeService.cs:52-86, 432-484 (introduced in b7cc949)
  - Why: An adopted folder (E:\Tools\x) belongs to the user, so uninstall must only remove tracking. Covered by ScanAdoptInPlaceUpgradeAndUntrack_PreservesExternalFolderSafely. Any refactor may only strengthen the detection (see hazards in boundaries).
- **In-place external upgrade with sibling `.__hangar_new` / `.__hangar_prev`, rollback move, reparse-skipping CopyPersistEntrySafely**
  - Where: src/Hangar.Core/Runtime/PortableRuntimeService.cs:487-741 (introduced in b7cc949)
  - Why: Siblings guarantee same-volume renames; staging in %LocalAppData% or temp would turn the swap into a cross-volume copy or failure. The rollback restores the original folder if the second move fails.
- **Scanner skips Hangar's own directory, any folder with Hangar.App.exe, `.__hangar_` leftovers, data/cache/persist-type names; helper/uninstaller exe filter; PE version normalisation (4th '.0' trimmed, 0.0.0 rejected)**
  - Where: src/Hangar.Core/Runtime/PortableAdoptionService.cs (IgnoredFolderNames, ScanDirectory, DetectExecutableAndVersion, NormalizeVersionString) (introduced in b7cc949)
  - Why: Hangar must not adopt and then upgrade itself (SelfUpdateService owns that). Version trimming stops false 'update available' for 0.1.2.0 against 0.1.2.
- **HangarPaths.DefaultAppsDirectory kept separate from the mutable AppsDirectory; custom dir re-applied from the DB at startup in both hosts**
  - Where: src/Hangar.Core/Domain/HangarPaths.cs:9-60; src/Hangar.App/App.xaml.cs:52-55; src/Hangar.Cli/Program.cs:820-840 (introduced in b7cc949)
  - Why: HasCustomAppsDirectory and reset depend on both. Removing the startup re-apply silently sends installs back to the default directory.
- **Shim files written to `.tmp` then moved, UTF-8 without BOM, manifest target relative to shims dir and absolute across volumes, template search on disk then embedded resource**
  - Where: src/Hangar.Core/Runtime/ShimManager.cs:50-170 (introduced in dcdd7ce, b7cc949)
  - Why: A half-written shim breaks a command on PATH. Relative targets keep the root relocatable; GetRelativePath returns an absolute path when apps are on another drive, which the native shim accepts.
- **PATH editing: DoNotExpandEnvironmentNames read, ExpandString write, comparison of both raw and expanded tokens, SMTO_ABORTIFHUNG broadcast**
  - Where: src/Hangar.Core/Runtime/UserPathManager.cs:17-125 (introduced in dcdd7ce)
  - Why: Documented invariant 5. The simpler Environment.SetEnvironmentVariable('Path') would expand %VAR% entries permanently. Token logic is tested by UserPathManagerEditsTokensIdempotentlyWithoutExpandingExistingVariables.
- **Hand-written QuoteWindowsArgument, `--root`/`--page`/`--lang` passed to the elevated process, error 1223 mapped to CancelledByUser, cached elevation check**
  - Where: src/Hangar.Core/Runtime/PrivilegeService.cs:30-190; src/Hangar.App/MainWindow.xaml.cs:88-113 (introduced in 140d4fa)
  - Why: UseShellExecute + runas needs a single argument string, so trailing backslashes in --root must be escaped. Passing --root keeps the initiating user's data when UAC uses another account. Cancelling UAC is not an error.
- **_postElevationResumeHandled guard plus IsElevated plus flag check before RunPostElevationUpgradeAllAsync**
  - Where: src/Hangar.App/MainWindow.xaml.cs:70-85 (introduced in 140d4fa)
  - Why: ContentFrame.Loaded can fire more than once; without the guard the batch upgrade could start twice. Without the elevation check a failed elevation would run it as a standard user.
- **Title bar elevate button lives outside the AppTitleBar drag grid, with a 148 px right margin**
  - Where: src/Hangar.App/MainWindow.xaml:19-65 (introduced in 140d4fa)
  - Why: SetTitleBar(AppTitleBar) turns that element into the drag region, so a button inside it would not get normal clicks; the margin keeps clear of the caption buttons. The commit restructured the grid for this button. Reason inferred from the diff.
- **UpdatesViewModel.UpdateCountChanged raised from CollectionChanged and marshalled to the badge, in addition to SystemTrayService.UpdatesDiscovered**
  - Where: src/Hangar.App/ViewModels/ViewModels.cs:315-322; src/Hangar.App/MainWindow.xaml.cs:46-61, 300-308 (introduced in 135238e)
  - Why: Looks like two duplicate badge channels, but this fixed the stale badge after manual checks and upgrades. The tray channel covers background checks. Keep both, and keep the unsubscribe on exit.
- **FormatWinGetInstallFailure (status + InstallerExitCode + HRESULT) and the Interactive install mode with a one-time retry dialog**
  - Where: src/Hangar.Providers/WinGet/WinGetPackageProvider.cs:236-237, 297, 353, 393, 413-429; src/Hangar.App/ViewModels/ViewModels.cs:398-413 (introduced in 135238e)
  - Why: Fix for opaque 'InstallError' messages and for installers that fail in silent mode. Do not collapse it back to result.Status.
- **GitHub direct lookup: TryParseOwnerRepo, `/releases/download/` exclusion, explicit URL never falls back to search, slug does, prerelease fallback with swallowed 'no releases'**
  - Where: src/Hangar.Providers/Portable/GitHubReleaseClient.cs:20-265 (introduced in 0063997)
  - Why: Code comment: /search/repositories rejects raw URLs and may omit new or private repositories. A release-asset URL must be handled as a direct archive. Tested by GitHubSearchResolvesDirectRepositoryUrlAndOwnerRepoSlug.
- **PortableReleaseProvider search branch order (GitLab, direct archive, GitHub) and TrimEnd('/') in DeriveAppId; per-repo catch in CheckUpdates; v-prefix tag retry**
  - Where: src/Hangar.Providers/Portable/PortableReleaseProvider.cs:32-150, 420-500 (introduced in 0063997, dcdd7ce)
  - Why: The order decides which provider owns a URL. A trailing slash previously yielded an empty app id. One unreachable repo must not hide other updates.
- **Second RecordVersionAsync after deployment**
  - Where: src/Hangar.Providers/Portable/PortableReleaseProvider.cs:253-280 (introduced in dcdd7ce)
  - Why: Looks like a duplicate write, but Authenticode status, publisher and MOTW state are only known after extraction. The Installed page shows them.
- **EnrichSearchResultsWithInstalledState exclusions for 'direct'/'unknown' versions and repo-aware leaf matching**
  - Where: src/Hangar.Core/Orchestration/PackageOrchestrator.cs:66-160 (introduced in b7cc949)
  - Why: Prevents false update badges for direct archives and false 'installed' badges for a different repo that has the same leaf name.
- **Per-provider exception isolation in search, installed and updates aggregation**
  - Where: src/Hangar.Core/Orchestration/PackageOrchestrator.cs (introduced in dcdd7ce)
  - Why: WinGet COM or Scoop being absent must not break the other providers. Better error reporting may be added, but the isolation must remain.
- **Zip-Slip defence on every entry, tar symlink/hardlink refusal, ADS/UNC/drive/NUL/'..' rejection, separator-suffixed prefix check, strip only when a single root really exists**
  - Where: src/Hangar.Core/Runtime/ArchiveExtractor.cs:44, 115, 198-209, 273, 327; src/Hangar.Core/Discovery/SingleRootPathStripper.cs:47-170 (introduced in dcdd7ce)
  - Why: Documented security promise. Comment at 47-49: an explicit strip on a flat archive must never corrupt filenames. Checks repeat per format on purpose.
- **Native 7z.dll attempt with SharpCompress fallback, COM object release and per-file failure capture**
  - Where: src/Hangar.Core/Runtime/ArchiveExtractor.cs:245-350; src/Hangar.Core/Runtime/SevenZipNativeBindings.cs (introduced in dcdd7ce)
  - Why: 7z.dll is not guaranteed on the machine; documented as native with automatic fallback, and `doctor` reports it.
- **Restart Manager: batches of 64, ERROR_MORE_DATA two-call with +4 headroom, own PID excluded, reparse points skipped**
  - Where: src/Hangar.Core/Runtime/RestartManagerService.cs:23-195 (introduced in dcdd7ce)
  - Why: The process list can grow between calls; reporting Hangar itself would make it close itself; following persist junctions would scan user data. The former cap of 256 files was removed on purpose: it missed locks deep in large trees. The price is a slower check for trees with thousands of DLLs.
- **Checksum rules: constant-time compare, ordered asset candidates, bare hash accepted only for the exact sidecar, mismatch distinct from not found**
  - Where: src/Hangar.Core/Security/ChecksumVerifier.cs:45-200 (introduced in dcdd7ce)
  - Why: Invariant 2. Accepting a bare hash from any file could verify the wrong asset. Merging mismatch and not-found would either block unsigned releases or let tampering through.
- **MOTW applied when missing after download, cleared only after pass AND user confirmation; separate clear for the extracted dir**
  - Where: src/Hangar.Core/Security/SupplyChainPipeline.cs:28-160; src/Hangar.Core/Security/MotwManager.cs (introduced in dcdd7ce)
  - Why: Invariant 2. HttpClient downloads carry no Zone.Identifier, so adding then removing it looks pointless but keeps SmartScreen protection on aborted installs.
- **WinVerifyTrust always followed by STATEACTION_CLOSE; WTD_REVOKE_NONE + CACHE_ONLY_URL_RETRIEVAL; worst status wins for a directory**
  - Where: src/Hangar.Core/Security/AuthenticodeInspector.cs:45-240 (introduced in dcdd7ce)
  - Why: Avoids leaking trust state and avoids network stalls per binary. The offline policy is a product choice: do not switch to online revocation without a human decision.
- **Defender stdout and stderr read concurrently; -DisableRemediation**
  - Where: src/Hangar.Core/Security/DefenderScanner.cs:70-100 (introduced in dcdd7ce)
  - Why: Prevents a full-pipe deadlock, and README promises a scan that does not delete files. Use this pattern for the other process launches.
- **Tokens stored only in Windows Credential Manager**
  - Where: src/Hangar.Core/Security/CredentialVaultService.cs (introduced in dcdd7ce)
  - Why: Invariant 4: never in SQLite, TOML or logs.
- **Resumable download: .part + .part.meta ETag, If-Range, 416 restart, 200-vs-206 handling, hash over the whole file, final Move**
  - Where: src/Hangar.Core/Networking/ResumableDownloader.cs:38-200 (introduced in dcdd7ce)
  - Why: Without If-Range and the 200 check, a changed remote file would be stitched onto old bytes. The hash must include resumed bytes.
- **ApplyMirror touches only github.com, githubusercontent.com and gitlab.com, and skips loopback, non-HTTP and already-mirrored URLs**
  - Where: src/Hangar.Core/Networking/NetworkOptions.cs:29-57 (introduced in dcdd7ce)
  - Why: Prevents double prefixing and broken local tests; other hosts are not served by such mirrors. Checksum files never go through the mirror, because a mirror must not be able to vouch for its own download. Covered by NetworkOptionsAppliesMirrorOnlyToRemoteUrls and AlreadyMirroredUrlsAreNotMirroredAgain.
- **ETag cache in SQLite with 304 replay**
  - Where: src/Hangar.Providers/Portable/GitHubReleaseClient.cs; src/Hangar.Providers/Portable/GitLabReleaseClient.cs (introduced in dcdd7ce)
  - Why: Invariant 4: unchanged checks should cost no API quota. Tests assert it for both clients.
- **WinGet activation: DllGetActivationFactory first, CoCreateInstance fallback, module never freed; csproj FactoryLinkage=none and Content copy of the dll/winmd**
  - Where: src/Hangar.Providers/WinGet/WinGetComFactory.cs; src/Hangar.Providers/Hangar.Providers.csproj:8-30 (introduced in dcdd7ce)
  - Why: The unpackaged process has no package identity, so ordinary WinRT activation does not work. The native files must reach the CLI, App and test outputs transitively.
- **Self-update worker protocol: hidden `self-update-apply --pid --source --target --relaunch`, run from staging, 30 s wait, 350 ms settle, copy retries, no self-deletion**
  - Where: src/Hangar.Core/Orchestration/SelfUpdateService.cs:128-275; src/Hangar.Cli/Program.cs:643-673 (introduced in dcdd7ce)
  - Why: The OLD version launches the NEW hangar.exe with these arguments, so renaming or removing them breaks updates from every shipped version. Delays exist for file handles and Defender locks (code comment).
- **Version string trimming at '+', prerelease ordering**
  - Where: src/Hangar.Core/Orchestration/SelfUpdateService.cs:46-59, 277-330 (introduced in dcdd7ce)
  - Why: The SDK appends +<git sha> to InformationalVersion. Without trimming, the version text and comparisons are wrong.
- **Database: migration gate, per-connection foreign_keys/busy_timeout, ClearAllPools on dispose; upsert leaves installed_at_utc untouched; SetActiveVersion clears then sets in one transaction**
  - Where: src/Hangar.Core/Persistence/HangarDatabase.cs:45-205; src/Hangar.Core/Persistence/HangarRepository.cs:20-60, 130-250 (introduced in dcdd7ce)
  - Why: foreign_keys and busy_timeout are per-connection in SQLite, so the repeated PRAGMA is required. App and CLI can use one DB at the same time. ClearAllPools releases the file for tests and self-update.
- **TOML: bare CR normalisation, deterministic hand-written output, no BOM, MaxConcurrency clamped on read and write, `custom_args`/`args` alias**
  - Where: src/Hangar.Core/Declarative/HangarTomlSerializer.cs:15-25, 60-215, 226 (introduced in dcdd7ce)
  - Why: The WinUI multiline TextBox returns bare \r, which would break parsing of the editor text. Determinism is a documented Git-friendly promise and is tested. The aliases are file-format compatibility.
- **Diff engine: fallback lookups, pins only compared when declared, v-prefix tolerant version equality, export of PinnedVersion rather than CurrentVersion**
  - Where: src/Hangar.Core/Declarative/MachineStateDiffEngine.cs; src/Hangar.Core/Orchestration/PackageOrchestrator.cs:225-330 (introduced in dcdd7ce)
  - Why: These keep export followed by diff converged. Exporting CurrentVersion would pin every package.
- **Rehydration: DSC after packages and sequential, bounded concurrency, Remove never purges persist, cancellation rethrown**
  - Where: src/Hangar.Core/Orchestration/RehydrationEngine.cs (introduced in dcdd7ce)
  - Why: Keeps user data on prune and avoids parallel system configuration runs.
- **Asset scorer: Contains checks beside token checks, Windows marker overriding non-Windows markers, ARM32 rejection, 1 s regex timeout**
  - Where: src/Hangar.Core/Discovery/HeuristicAssetScorer.cs:20-31, 160-240, 385-405 (introduced in dcdd7ce)
  - Why: 'darwin' contains 'win', and tokenising splits x86_64 and gnu-linux, so both methods are needed. The timeout protects against catastrophic user regexes.
- **ScoopBucketReader strips the `#/` fragment, skips the 'scoop' app; provider uses AppId `scoop-<name>`**
  - Where: src/Hangar.Providers/Scoop/ScoopBucketReader.cs:171, 255; src/Hangar.Providers/Scoop/ScoopPackageProvider.cs:181-280 (introduced in dcdd7ce)
  - Why: `#/dl.7z` is Scoop rename syntax and not part of the URL. The prefix prevents a clash with a portable app of the same name.
- **ShellLinkService tolerates RPC_E_CHANGED_MODE and uninitialises COM only if its own init succeeded**
  - Where: src/Hangar.Core/Runtime/ShellLinkService.cs:40-95, 104-155 (introduced in dcdd7ce)
  - Why: Called from both STA (UI) and MTA (thread pool, CLI) threads. An unbalanced CoUninitialize would tear down COM for the host.
- **Localizer: CurrentUICulture (the user's display language) captured at start, priority explicit > HANGAR_LANG > DB > system; CLI pre-parses --lang before building commands**
  - Where: src/Hangar.Core/Localization/HangarLocalizer.cs:24, 113-130; src/Hangar.Cli/Program.cs (start) (introduced in 23708b4)
  - Why: SetLanguage changes the process culture, so 'auto' could not find the original later. Command descriptions are evaluated while commands are built, before normal parsing.
- **_suppressLanguageChange flag, and rebuilding option lists while keeping the selected Value**
  - Where: src/Hangar.App/ViewModels/ViewModels.cs:37-46, 639-662, 995-1032 (introduced in 23708b4)
  - Why: Refilling the ComboBox changes SelectedLanguage, which would save and re-raise LanguageChanged in a loop.
- **Resources["Loc"] assigned before MainWindow is created; ApplyShellLocalization called again in ContentFrame.Loaded; {Binding Source={StaticResource Loc}} in DataTemplates**
  - Where: src/Hangar.App/App.xaml.cs:46; src/Hangar.App/MainWindow.xaml.cs:40, 70-74, 140-147; src/Hangar.App/Views/*.xaml (introduced in 23708b4)
  - Why: Templates resolve Loc as a static resource at load time. NavView.SettingsItem is null until the template is applied, so the first call cannot set its text. Reason inferred from the null check.
- **All view models registered as singletons**
  - Where: src/Hangar.App/Services/AppHost.cs:81-86 (introduced in dcdd7ce, 23708b4, 135238e)
  - Why: They subscribe to the static LanguageChanged event with lambdas and never unsubscribe, and they hold page state across navigation. Transient registration would leak and lose the badge link.
- **Close button hides the window; _allowClose; tray disposed before Close/Exit**
  - Where: src/Hangar.App/MainWindow.xaml.cs:284-313 (introduced in dcdd7ce)
  - Why: Background monitoring is intended (code comment). ExitApplication must really end the process, or the elevated relaunch and self-update worker would wait for it.
- **Tray: _subclassProc stored in a field, SetForegroundWindow before and PostMessage(0) after TrackPopupMenu, icon handle destroyed on dispose**
  - Where: src/Hangar.App/Services/SystemTrayService.cs:30, 48-50, 225-235, 258-287 (introduced in dcdd7ce)
  - Why: The field stops the GC collecting a native callback. The two window calls are the known Win32 workaround for a tray menu that does not close.
- **Dialogs return false/Cancel-like values when XamlRoot is null**
  - Where: src/Hangar.App/Services/DialogService.cs:18-125 (introduced in dcdd7ce)
  - Why: Security confirmations must fail closed (no MOTW removal, no process kill).
- **CLI shim: CREATE_SUSPENDED, assign to KILL_ON_JOB_CLOSE job, then resume; Ctrl handler returning TRUE for Ctrl+C/Break; raw caller argument passthrough; exact exit code**
  - Where: src/Hangar.Shim/src/shim_cli.cpp:5-105; src/Hangar.Shim/src/shim_common.cpp:258-306 (introduced in dcdd7ce)
  - Why: Resuming before assignment lets grandchildren escape the job. The shim must outlive Ctrl+C to return the child's code. Re-parsing arguments would change quoting.
- **Shim custom memset, WideView/WideBuffer instead of STL, /NODEFAULTLIB, custom entry points, kernel32 only; GUI shim uses DETACHED_PROCESS and forwards wShowWindow**
  - Where: src/Hangar.Shim/src/shim_common.cpp:3-13; shim_common.hpp; shim_gui.cpp:24-46; src/Hangar.Shim/CMakeLists.txt (introduced in dcdd7ce)
  - Why: Documented 8.5-10 KB size and kernel32-only imports. memset is needed because no CRT is linked.
- **build-shims.ps1 deletes the build directory when the cached CMake generator differs from the selected one**
  - Where: src/Hangar.Shim/scripts/build-shims.ps1:49-63 (introduced in f1de251)
  - Why: CMake fails if the generator changes (Ninja present or absent) in an existing cache. Added inside the 'version bump' commit, so it is easy to miss.
- **package-release.ps1: explicit CLI file merge into the App output, SHA256SUMS written ASCII with a single LF, PDB exclusion**
  - Where: scripts/package-release.ps1:36-67 (introduced in dcdd7ce)
  - Why: Self-update needs hangar.exe beside Hangar.App.exe and parses SHA256SUMS. If the CLI gains a new dependency it must be added to this list.
- **CI excludes WinGetComProviderTests**
  - Where: .github/workflows/ci.yml (introduced in dcdd7ce)
  - Why: That test needs a live WinGet COM server with at least one installed package. Keep the filter; it is not a disabled broken test.

## Added by the overhaul (December 2026)

- **Rename-aside suffixes `.replaced` and `.removing`, and `<folder>.__hangar_kept-<timestamp>` for adopted folders**
  - Where: PortableRuntimeService
  - Why: The live version is renamed, never deleted, before the new one is in place, so a locked file or a crash leaves something to restore. Kept folders are never deleted automatically: the older copy can be the only one with the user's edited files.
- **"Adopted" is decided by the recorded InstallPath, not by the folder's shape**
  - Where: PortableRuntimeService
  - Why: An adopted folder can contain its own `current` subfolder. Guessing from the shape made uninstall delete user folders.
- **Restart Manager errors count as "locked", shell and service processes are never closed, only the locking process itself is ended**
  - Where: RestartManagerService
  - Why: An unknown state must not lead to a swap, and force-close must not take down Explorer or a service.
- **Self-update fails closed without a verified hash, swaps all files or none through `.__hangar_prev`, stops when the old process is still alive after 30 s, passes --root and --lang on**
  - Where: SelfUpdateService
  - Why: Running an unverified archive or leaving a mix of two versions is worse than no update.
- **Download resume: `.part.meta` stores URL, size, ETag and Last-Modified; If-Range uses a strong ETag, then Last-Modified, then a weak ETag; the ETag of a 206 reply is compared**
  - Where: ResumableDownloader
  - Why: Without a validator, two different files of the same size can be joined.
- **Search order: direct archive, GitLab, GitHub; the stored source decides for installed packages**
  - Where: PortableReleaseProvider
  - Why: Routing by the text "gitlab" in an address sent requests, and once the token, to the wrong service.
- **Tokens go only over https to the host they are stored for**
  - Where: GitLabReleaseClient
- **A damaged .7z read by 7z.dll is an error; there is no fallback to SharpCompress then**
  - Where: ArchiveExtractor
  - Why: The fallback does not check checksums and installed the damaged files. The fallback stays for computers without 7-Zip.
- **Export and prune ignore ARP\ and MSIX\ ids, Scoop companion entries and local-only apps; prune removes no WinGet package while such ids are declared**
  - Where: MachineStateDiffEngine, PackageOrchestrator
  - Why: They cannot be matched to a catalog id, so pruning them would uninstall unrelated programs.
- **A provider failure is reported as a failure, never as an empty list; export, diff and apply stop when a needed provider cannot be read**
  - Where: PackageOrchestrator, RehydrationEngine
  - Why: An empty list used to be shown as "up to date", and export then wrote a manifest without those packages.
- **One package operation at a time in the app; exit and elevation are refused while one runs**
  - Where: PageViewModel, ExitCommands
  - Why: Ending the process in the middle of a swap or an installer leaves half-installed software.
- **One instance per root; `--replaces-pid` waits up to 30 s for the elevated relaunch; the claim is released in ExitApplication**
  - Where: SingleInstance, App, MainWindow
  - Why: Two instances used two tray icons and the same database, and a hidden window could not be reached.
- **TaskbarCreated is handled, with ChangeWindowMessageFilterEx for an elevated window**
  - Where: SystemTrayService
  - Why: The tray icon is lost when Explorer restarts.
- **The tray hands over its whole result and the badge follows the list**
  - Where: PackageUpdateMonitor, UpdatesViewModel
  - Why: Otherwise the badge shows updates that the page does not list.

## Feature map

| Entry | Key path | Expected result |
| --- | --- | --- |
| GUI start (Hangar.App.exe [--root dir] [--page tag] [--lang x]) | App ctor -> AppHost.BuildServices -> OnLaunched: DB InitializeAsync, custom apps dir, language -> MainWindow -> NavigateToTag -> CheckForAppUpdateAsync | Window opens on the requested page (default catalog), tray icon added, self-update check runs silently; background package check first runs after 1 hour. A second start for the same root shows the running window instead. A start-up failure shows a message with the reason and the log file, exit code 1 |
| GUI Catalog: search box / Enter | CatalogViewModel.SearchAsync -> PackageOrchestrator.SearchAllAsync + GetAllInstalledAsync -> EnrichSearchResultsWithInstalledState | Merged results from WinGet, Scoop and GitHub/GitLab/direct URL with installed/update badges |
| GUI Catalog: Install button | ConfirmMotwRemovalAsync -> PackageOrchestrator.InstallAsync -> provider | Declining does nothing; success flips the row badge to installed |
| GUI Installed | RefreshAsync -> GetAllInstalledAsync; selection -> GetVersionHistoryAsync; Uninstall -> orchestrator (PurgePersistData=false); Activate -> PortableRuntimeService.RollbackAsync | All packages with filter; portable versions can be reactivated; uninstall asks first and keeps persist data |
| GUI Updates: Check / Upgrade / Upgrade all | CheckAllUpdatesAsync -> list + badge; UpgradeSingleAsync -> lock dialog -> WinGet interactive retry; UpgradeAllAsync -> elevation choice -> relaunch with auto-upgrade flag -> RunPostElevationUpgradeAllAsync | Pinned packages skipped in batch; one UAC prompt; the elevated instance checks again and upgrades all unpinned packages (not only WinGet) |
| GUI Portable: Inspect / Test rule / Install | IPortableReleaseProvider.GetLatestReleaseAsync -> HeuristicAssetScorer.ScoreAssets; InstallPortableAsync -> PortableReleaseProvider.InstallAsync | Ranked assets with reasons; install with shims, persist, checksum and Defender options |
| GUI Portable: Scan / Adopt | PortableAdoptionService.ScanDirectory -> AdoptExistingDirectoryAsync | Existing folder tracked in SQLite without moving files |
| GUI Rehydration: Export / Diff / Apply | ExportManifestAsync -> HangarTomlSerializer; RehydrationEngine.PlanAsync; ApplyAsync after confirmation | TOML in editor and file, plan list, progress bar and execution log |
| GUI Settings | SettingsViewModel: language, self-update, PATH, portable dir, tokens, network, audit log | Settings persisted in SQLite, tokens in Credential Manager. Proxy and mirror values take effect after a restart; invalid ones are refused |
| Tray menu | SystemTrayService: open, check packages, check app, restart as admin, exit; hourly PeriodicTimer | Balloon with up to 3 names and badge count; closing the window keeps the tray alive |
| hangar search <query> [-p] | SearchAllAsync -> enrich with DB state only (no live query) | Table with STATE column |
| hangar list / updates [-p] [--json] | GetAllInstalledAsync / CheckAllUpdatesAsync -> HangarJsonContext | Table or JSON array; `list --db-only` avoids live providers |
| hangar install <id> | PackageOrchestrator.InstallAsync -> resolve release -> score -> download -> SupplyChainPipeline -> PortableRuntimeService -> Authenticode/MOTW -> second version record | Exit 0 and `current` junction, shims and DB rows present; exit 1 on checksum mismatch, before extraction |
| hangar upgrade <id> [--version] [--force-close] [--confirm-motw] | Orchestrator.UpgradeAsync -> PortableReleaseProvider.UpgradeAsync (rebuilds the install request from DB shims/persist/shortcuts) or WinGet COM | New version active, persist kept; when locked, the swap is deferred |
| hangar rollback <app-id> <version> | PortableRuntimeService.RollbackAsync | Junction points to the retained version, active flag moved; exit 1 if the version is missing or locked |
| hangar uninstall <id> [--source] [--purge-persist] | UninstallAsync -> shims, shortcuts, SafeDeleteDirectory | persist kept by default; adopted external folder only untracked |
| hangar export / diff / apply | ExportManifestAsync / RehydrationEngine.PlanAsync / ApplyAsync | Deterministic TOML; diff exits 0 and prints 'converged' when equal; apply exits 1 if any action failed |
| hangar inspect-release <repo> [--tag] [--match] [--match-mode] | IPortableReleaseProvider -> HeuristicAssetScorer | SCORE/REJECT per asset. Default match-mode is heuristic even when --match is given |
| hangar scan / adopt / portable-dir | PortableAdoptionService / HangarPaths.SetCustomAppsDirectory + provider_settings | Folder table; adopted record; directory shown, set or reset |
| hangar verify <file> [--sha256] [--defender] | SHA-256, AuthenticodeInspector, MotwManager, DefenderScanner | 0 match, 2 mismatch, 3 threat |
| hangar token set\|status\|delete, path ensure\|remove, lang, doctor | CredentialVaultService / UserPathManager / HangarLocalizer / diagnostics | 0 on success; `lang` with an unknown value exits 1 |
| hangar self-update [--check] [--repo] [--relaunch] [--require-checksum] | CheckForUpdateAsync -> DownloadStageAndLaunchUpdaterAsync -> hidden self-update-apply worker | Files replaced after exit, app relaunched; mismatch aborts with an audit record |
| Shim on PATH (rg.exe + rg.shim) | load_shim_config -> resolve_path -> CreateProcessW | Same stdout, cwd, arguments and exit code as the target; 126/127 for shim errors |
