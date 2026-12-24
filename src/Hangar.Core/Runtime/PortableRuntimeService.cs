using System.ComponentModel;
using System.Globalization;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Runtime;

public sealed record PortableInstallPayload
{
    public required string AppId { get; init; }
    public required string DisplayName { get; init; }
    public required string Version { get; init; }
    public required string ArchiveFilePath { get; init; }
    public string Source { get; init; } = "github";
    public string? RepoUrl { get; init; }
    public string? AssetName { get; init; }
    public string? DownloadUrl { get; init; }
    public string? Sha256 { get; init; }
    public string? PinnedVersion { get; init; }
    public string? AssetMatchRule { get; init; }
    public AssetMatchMode AssetMatchMode { get; init; } = AssetMatchMode.Heuristic;
    public bool? StripRootOverride { get; init; }
    public PackageArchitecture Architecture { get; init; } = EnumDatabaseConversions.GetHostArchitecture();
    public IReadOnlyList<ShimDefinition> Shims { get; init; } = [];
    public IReadOnlyList<string> PersistPaths { get; init; } = [];
    public bool ReplacePersistPaths { get; init; }

    /// <summary>The shims come from a package manifest, not from the user, so a conflict is a warning instead of an error.</summary>
    public bool ShimsFromManifest { get; init; }
    public IReadOnlyList<ShortcutDefinition> Shortcuts { get; init; } = [];
    public AuthenticodeStatus AuthenticodeStatus { get; init; } = AuthenticodeStatus.NotApplicable;
    public string? AuthenticodePublisher { get; init; }
    public DefenderScanStatus DefenderScanStatus { get; init; } = DefenderScanStatus.Skipped;
    public bool MotwCleared { get; init; }
    public bool ForceCloseLockingProcesses { get; init; }
    public bool DeferSwapIfLocked { get; init; } = true;
    public string? ShortcutDirectoryOverride { get; init; }
    public string? ExternalInPlaceDirectory { get; init; }
}

/// <summary>
/// Manages the complete portable software lifecycle:
/// - Immutable version directories: apps\&lt;app-id&gt;\&lt;version&gt;\
/// - Active pointer: apps\&lt;app-id&gt;\current (NTFS Directory Junction)
/// - Persistent user data: persist\&lt;app-id&gt;\ mapped via Junctions (dirs) or Hard Links (files)
/// - Atomic upgrade with Restart Manager lock checks &amp; instant millisecond rollback
/// - Zero-traversing reparse point safety during upgrades and uninstalls
/// </summary>
public sealed class PortableRuntimeService(
    HangarPaths paths,
    HangarRepository repository,
    AuditLogger auditLogger,
    ArchiveExtractor extractor,
    ShimManager shimManager,
    ShellLinkService shellLinkService,
    RestartManagerService restartManager)
{
    private const string ReplacedSuffix = ".replaced";
    private const string RemovingSuffix = ".removing";
    private const string StagingSuffix = ".staging";
    private const string InPlaceBackupSuffix = ".__hangar_prev";

    /// <summary>
    /// Returns true if an installed portable package points to an external adopted flat directory
    /// (e.g., E:\Tools\pdf-x) rather than Hangar's managed multi-version + `current` junction layout.
    /// This only looks at the folder and is also true for a managed app that lost its `current` junction;
    /// the runtime itself decides from the recorded install path (see <see cref="IsInPlaceInstallAsync"/>).
    /// </summary>
    public static bool IsExternalInPlaceInstall(InstalledPackageRecord? pkg)
    {
        if (pkg is null || pkg.Provider != PackageProviderKind.Portable || string.IsNullOrWhiteSpace(pkg.InstallDir))
        {
            return false;
        }

        string? currentTarget = ReparsePointManager.GetJunctionTarget(Path.Combine(pkg.InstallDir, "current"));
        return Directory.Exists(pkg.InstallDir) && (currentTarget is null || !IsInside(currentTarget, pkg.InstallDir));
    }

    /// <summary>
    /// An adopted app is recorded with its own folder as install path, a managed version with a subfolder of the app root.
    /// </summary>
    private async Task<bool> IsInPlaceInstallAsync(InstalledPackageRecord pkg, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pkg.InstallDir))
        {
            return false;
        }

        var history = await repository.GetVersionHistoryAsync(pkg.Id, cancellationToken);
        var recorded = history.FirstOrDefault(v => v.IsActive) ?? (history.Count > 0 ? history[0] : null);
        return recorded is null ? IsExternalInPlaceInstall(pkg) : IsSamePath(recorded.InstallPath, pkg.InstallDir);
    }

    public async Task<PackageOperationResult> InstallOrUpgradeFromArchiveAsync(
        PortableInstallPayload payload,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        paths.EnsureDirectoriesExist();

        string sanitizedAppId = PackageKey.SanitizePortableAppId(payload.AppId);
        string canonicalId = PackageKey.Create(PackageProviderKind.Portable, sanitizedAppId, payload.Source);
        var existingPkg = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken);

        string? externalDir = !string.IsNullOrWhiteSpace(payload.ExternalInPlaceDirectory)
            ? NormalizePath(payload.ExternalInPlaceDirectory)
            : (existingPkg is not null && await IsInPlaceInstallAsync(existingPkg, cancellationToken) ? NormalizePath(existingPkg.InstallDir!) : null);

        if (!string.IsNullOrWhiteSpace(externalDir))
        {
            return await UpgradeExternalInPlaceAsync(payload, sanitizedAppId, canonicalId, existingPkg, externalDir, progress, cancellationToken);
        }

        string appRoot = paths.GetAppRoot(sanitizedAppId);
        if (await IsForeignAppRootAsync(appRoot, cancellationToken))
        {
            return new PackageOperationResult(
                Succeeded: false,
                PackageId: sanitizedAppId,
                Provider: PackageProviderKind.Portable,
                Version: payload.Version,
                Message: $"'{appRoot}' already contains files that Hangar did not install. Track that folder with `hangar adopt \"{appRoot}\"`, or move it away and install again.");
        }

        string versionDir = paths.GetAppVersionDir(sanitizedAppId, payload.Version);
        string currentJunction = paths.GetAppCurrentJunction(sanitizedAppId);
        string persistRoot = paths.GetAppPersistDir(sanitizedAppId);

        string? previousVersion = existingPkg?.CurrentVersion;
        bool isUpgrade = existingPkg is not null;

        // 1. Extract into a clean staging directory inside apps\<id>\<version>.staging, then atomically rename to <version>.
        string stagingDir = versionDir + StagingSuffix;
        string replacedDir = versionDir + ReplacedSuffix;
        ReparsePointManager.SafeDeleteDirectory(stagingDir);
        RecoverInterruptedReplacement(versionDir);

        ExtractionResult extractResult;
        List<PersistMappingRecord> persistMappings;
        bool deferredSwap = false;
        IReadOnlyList<string>? lockingProcessNames = null;
        bool versionDirPlaced = false;

        async Task DiscardNewVersionAsync()
        {
            try
            {
                if (versionDirPlaced)
                {
                    await MoveDirectoryAsync(versionDir, stagingDir);
                }

                if (Directory.Exists(replacedDir) && !Directory.Exists(versionDir))
                {
                    await MoveDirectoryAsync(replacedDir, versionDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: the next install of this version restores or sweeps what is left.
            }

            TryDeleteDirectory(stagingDir);
        }

        try
        {
            bool? effectiveStripOverride = payload.StripRootOverride ?? existingPkg?.StripRoot;
            extractResult = await extractor.ExtractAsync(
                payload.ArchiveFilePath,
                stagingDir,
                effectiveStripOverride,
                progress,
                cancellationToken);

            // Replace versionDir if re-installing the same version: rename it aside so that a failure can put it back unharmed.
            if (Directory.Exists(versionDir))
            {
                var versionLocks = FindLocks(versionDir, progress);
                if (versionLocks.Count > 0 && payload.ForceCloseLockingProcesses)
                {
                    versionLocks = await CloseLockingProcessesAsync(versionLocks, versionDir, progress, cancellationToken);
                }

                if (versionLocks.Count > 0)
                {
                    await DiscardNewVersionAsync();
                    var lockNames = DescribeLocks(versionLocks);
                    return new PackageOperationResult(
                        Succeeded: false,
                        PackageId: sanitizedAppId,
                        Provider: PackageProviderKind.Portable,
                        Version: payload.Version,
                        Message: $"Target version directory is locked by: {string.Join(", ", lockNames)}",
                        DeferredSwap: false,
                        LockingProcesses: lockNames);
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await MoveDirectoryAsync(versionDir, replacedDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await DiscardNewVersionAsync();
                    return new PackageOperationResult(
                        Succeeded: false,
                        PackageId: sanitizedAppId,
                        Provider: PackageProviderKind.Portable,
                        Version: payload.Version,
                        Message: $"Cannot replace '{versionDir}' because a file in it is in use. Nothing was changed. ({ex.Message})");
                }
            }

            await MoveDirectoryAsync(stagingDir, versionDir);
            versionDirPlaced = true;

            // 2. Wire persist mappings (NTFS Junction for directories, Hard Link for files) into the new version dir.
            persistMappings = WirePersistMappings(canonicalId, versionDir, persistRoot, payload.PersistPaths);

            // 3. Before swapping `current`, inspect active directory for locking processes via Windows Restart Manager.
            if (Directory.Exists(currentJunction))
            {
                string activeDir = ReparsePointManager.GetJunctionTarget(currentJunction) ?? currentJunction;
                var locks = FindLocks(activeDir, progress);
                if (locks.Count > 0)
                {
                    lockingProcessNames = DescribeLocks(locks);
                    progress?.Report(new OperationProgress(
                        "locks",
                        $"Detected locking processes: {string.Join(", ", lockingProcessNames)}"));

                    if (payload.ForceCloseLockingProcesses)
                    {
                        locks = await CloseLockingProcessesAsync(locks, activeDir, progress, cancellationToken);
                    }

                    if (locks.Count > 0)
                    {
                        lockingProcessNames = DescribeLocks(locks);
                        if (!payload.DeferSwapIfLocked)
                        {
                            await DiscardNewVersionAsync();
                            await auditLogger.RecordAsync(
                                isUpgrade ? "upgrade" : "install",
                                AuditOutcome.Aborted,
                                PackageProviderKind.Portable,
                                sanitizedAppId,
                                previousVersion,
                                payload.Version,
                                errorMessage: $"Locked by: {string.Join(", ", lockingProcessNames)}",
                                cancellationToken: cancellationToken);

                            return new PackageOperationResult(
                                Succeeded: false,
                                PackageId: sanitizedAppId,
                                Provider: PackageProviderKind.Portable,
                                Version: payload.Version,
                                Message: $"Files in current are locked by running processes: {string.Join(", ", lockingProcessNames)}",
                                DeferredSwap: false,
                                LockingProcesses: lockingProcessNames);
                        }

                        deferredSwap = true;
                    }
                }
            }

            // 4. Atomically swap `current` NTFS Junction unless deferred due to locks.
            // This is the point of no return: everything after it must be recorded even if the caller cancels.
            if (deferredSwap)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                progress?.Report(new OperationProgress("swap", $"Switching current junction -> {payload.Version}"));
                cancellationToken.ThrowIfCancellationRequested();
                ReparsePointManager.CreateOrSwapJunction(currentJunction, versionDir);
            }
        }
        catch
        {
            await DiscardNewVersionAsync();
            throw;
        }

        cancellationToken = CancellationToken.None;
        TryDeleteDirectory(replacedDir);

        // 5. Persist package record, version history, and persist mappings in SQLite.
        var now = DateTimeOffset.UtcNow;
        var pkgRecord = new InstalledPackageRecord
        {
            Id = canonicalId,
            Provider = PackageProviderKind.Portable,
            PackageId = sanitizedAppId,
            DisplayName = string.IsNullOrWhiteSpace(payload.DisplayName) ? sanitizedAppId : payload.DisplayName,
            Source = payload.Source,
            CurrentVersion = deferredSwap && previousVersion is not null ? previousVersion : payload.Version,
            PinnedVersion = payload.PinnedVersion ?? existingPkg?.PinnedVersion,
            Architecture = payload.Architecture,
            InstallScope = PackageInstallScope.User,
            InstallDir = appRoot,
            RepoUrl = payload.RepoUrl ?? existingPkg?.RepoUrl,
            AssetMatchRule = payload.AssetMatchRule ?? existingPkg?.AssetMatchRule,
            AssetMatchMode = payload.AssetMatchRule is not null ? payload.AssetMatchMode : (existingPkg?.AssetMatchMode ?? payload.AssetMatchMode),
            StripRoot = extractResult.StrippedRoot,
            Status = deferredSwap ? PackageInstallStatus.PendingSwap : PackageInstallStatus.Installed,
            InstalledAtUtc = existingPkg?.InstalledAtUtc ?? now,
            UpdatedAtUtc = now
        };

        await repository.UpsertInstalledPackageAsync(pkgRecord, cancellationToken);
        await repository.RecordVersionAsync(
            new PackageVersionRecord
            {
                InstalledPackageId = canonicalId,
                Version = payload.Version,
                InstallPath = versionDir,
                AssetName = payload.AssetName ?? Path.GetFileName(payload.ArchiveFilePath),
                DownloadUrl = payload.DownloadUrl,
                Sha256 = payload.Sha256,
                AuthenticodeStatus = payload.AuthenticodeStatus,
                AuthenticodePublisher = payload.AuthenticodePublisher,
                DefenderScanStatus = payload.DefenderScanStatus,
                MotwCleared = payload.MotwCleared,
                IsActive = !deferredSwap,
                Retained = true,
                InstalledAtUtc = now
            },
            markAsActive: !deferredSwap,
            cancellationToken);

        await repository.ReplacePersistMappingsAsync(canonicalId, persistMappings, cancellationToken);

        // 6. Sync C++23 shims (either explicitly declared or auto-inferred from extracted top-level .exe if fresh install).
        var effectiveShims = ResolveEffectiveShims(
            payload.Shims,
            versionDir,
            [.. extractResult.ExtractedExecutables.Select(exe => Path.GetRelativePath(stagingDir, exe))]);
        foreach (var shimDef in effectiveShims)
        {
            await shimManager.CreateOrUpdateShimAsync(canonicalId, sanitizedAppId, shimDef, cancellationToken);
        }

        // 7. Sync Start Menu .lnk shortcuts pointing to current\<exe> (so future upgrades never break shortcuts).
        foreach (var sc in payload.Shortcuts)
        {
            string targetExe = Path.Combine(currentJunction, sc.TargetRelativePath.Replace('/', '\\').TrimStart('\\'));
            string? iconFull = string.IsNullOrWhiteSpace(sc.IconRelativePath)
                ? null
                : Path.Combine(currentJunction, sc.IconRelativePath.Replace('/', '\\').TrimStart('\\'));

            string lnkPath = shellLinkService.CreateShortcut(
                sc.Name,
                targetExe,
                arguments: sc.Arguments,
                workingDirectory: currentJunction,
                iconPath: iconFull,
                description: $"{pkgRecord.DisplayName} (managed by Hangar)",
                targetDirectoryOverride: payload.ShortcutDirectoryOverride);

            await repository.UpsertShortcutAsync(new ShortcutRegistrationRecord
            {
                InstalledPackageId = canonicalId,
                ShortcutName = sc.Name,
                ShortcutPath = lnkPath,
                TargetRelativePath = sc.TargetRelativePath,
                Arguments = sc.Arguments,
                IconRelativePath = sc.IconRelativePath,
                CreatedAtUtc = now
            }, cancellationToken);
        }

        await auditLogger.RecordAsync(
            isUpgrade ? "upgrade" : "install",
            deferredSwap ? AuditOutcome.Deferred : AuditOutcome.Success,
            PackageProviderKind.Portable,
            sanitizedAppId,
            previousVersion,
            payload.Version,
            new Dictionary<string, string>
            {
                ["engine"] = extractResult.EngineUsed,
                ["strip_root"] = extractResult.StrippedRoot.ToString(),
                ["files"] = extractResult.ExtractedFilesCount.ToString(CultureInfo.InvariantCulture)
            },
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: true,
            PackageId: sanitizedAppId,
            Provider: PackageProviderKind.Portable,
            Version: payload.Version,
            Message: deferredSwap
                ? $"Extracted {payload.Version}, but swap deferred because processes are locking current: {string.Join(", ", lockingProcessNames ?? [])}"
                : $"Successfully activated {sanitizedAppId} {payload.Version}.",
            DeferredSwap: deferredSwap,
            LockingProcesses: lockingProcessNames);
    }

    /// <summary>
    /// Instant rollback: atomically re-points the `current` NTFS Junction to a previously retained version directory.
    /// </summary>
    public async Task<PackageOperationResult> RollbackAsync(
        string appId,
        string targetVersion,
        string source = "github",
        bool forceCloseLockingProcesses = false,
        CancellationToken cancellationToken = default)
    {
        string sanitizedAppId = PackageKey.SanitizePortableAppId(appId);
        string canonicalId = PackageKey.Create(PackageProviderKind.Portable, sanitizedAppId, source);
        var pkg = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken)
                  ?? (await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
                  .FirstOrDefault(p => string.Equals(p.PackageId, sanitizedAppId, StringComparison.OrdinalIgnoreCase));

        if (pkg is null)
        {
            return new PackageOperationResult(false, sanitizedAppId, PackageProviderKind.Portable, targetVersion, "Portable app is not installed.");
        }

        var history = await repository.GetVersionHistoryAsync(pkg.Id, cancellationToken);
        var targetRecord = history.FirstOrDefault(v =>
            string.Equals(v.Version, targetVersion, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(HangarPaths.SanitizeVersionSegment(v.Version), HangarPaths.SanitizeVersionSegment(targetVersion), StringComparison.OrdinalIgnoreCase));

        // Every version of an adopted app shares one folder, so there are no older files to activate.
        if (!string.IsNullOrWhiteSpace(pkg.InstallDir) &&
            history.Any(v => (v.IsActive || v == targetRecord) && IsSamePath(v.InstallPath, pkg.InstallDir)))
        {
            return new PackageOperationResult(
                false,
                sanitizedAppId,
                PackageProviderKind.Portable,
                targetVersion,
                $"'{sanitizedAppId}' is an adopted folder that is updated in place ({pkg.InstallDir}); earlier versions are not retained, so there is nothing to roll back to.");
        }

        if (targetRecord is not null)
        {
            RecoverInterruptedReplacement(targetRecord.InstallPath);
        }

        if (targetRecord is not { Retained: true } || !Directory.Exists(targetRecord.InstallPath))
        {
            return new PackageOperationResult(false, sanitizedAppId, PackageProviderKind.Portable, targetVersion, $"Retained version '{targetVersion}' was not found on disk.");
        }

        string currentJunction = paths.GetAppCurrentJunction(sanitizedAppId);
        if (Directory.Exists(currentJunction))
        {
            string activeDir = ReparsePointManager.GetJunctionTarget(currentJunction) ?? currentJunction;
            var locks = FindLocks(activeDir);
            if (locks.Count > 0 && forceCloseLockingProcesses)
            {
                locks = await CloseLockingProcessesAsync(locks, activeDir, progress: null, cancellationToken);
            }

            if (locks.Count > 0)
            {
                var names = DescribeLocks(locks);
                return new PackageOperationResult(false, sanitizedAppId, PackageProviderKind.Portable, targetVersion, $"Cannot rollback while locked by: {string.Join(", ", names)}", false, names);
            }
        }

        // Re-ensure persist links exist inside the rollback target version directory.
        var persistMappings = await repository.GetPersistMappingsAsync(pkg.Id, cancellationToken);
        if (persistMappings.Count > 0)
        {
            WirePersistMappings(pkg.Id, targetRecord.InstallPath, paths.GetAppPersistDir(sanitizedAppId), persistMappings.Select(m => m.RelativePath).ToList());
        }

        string oldVersion = pkg.CurrentVersion;
        cancellationToken.ThrowIfCancellationRequested();
        ReparsePointManager.CreateOrSwapJunction(currentJunction, targetRecord.InstallPath);
        cancellationToken = CancellationToken.None;
        await repository.SetActiveVersionAsync(pkg.Id, targetRecord.Version, cancellationToken);

        await auditLogger.RecordAsync(
            "rollback",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            sanitizedAppId,
            oldVersion,
            targetRecord.Version,
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: true,
            PackageId: sanitizedAppId,
            Provider: PackageProviderKind.Portable,
            Version: targetRecord.Version,
            Message: $"Rolled back {sanitizedAppId} from {oldVersion} to {targetRecord.Version}.");
    }

    /// <summary>
    /// Uninstalls a portable app safely: unlinks shims, shortcuts, `current`, and the version directories Hangar recorded,
    /// WITHOUT EVER deleting through any persist NTFS Junction or Symlink. Adopted folders are only untracked,
    /// anything else found in the app root stays, and nothing is changed while the app is running.
    /// </summary>
    public async Task<PackageOperationResult> UninstallAsync(
        string appId,
        string source = "github",
        bool purgePersistData = false,
        CancellationToken cancellationToken = default)
    {
        string sanitizedAppId = PackageKey.SanitizePortableAppId(appId);
        string canonicalId = PackageKey.Create(PackageProviderKind.Portable, sanitizedAppId, source);
        var pkg = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken)
                  ?? (await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
                  .FirstOrDefault(p => string.Equals(p.PackageId, sanitizedAppId, StringComparison.OrdinalIgnoreCase));

        if (pkg is null)
        {
            string leftoverPersistDir = paths.GetAppPersistDir(sanitizedAppId);
            if (!purgePersistData || !Directory.Exists(leftoverPersistDir))
            {
                return new PackageOperationResult(false, sanitizedAppId, PackageProviderKind.Portable, Message: $"Portable app '{sanitizedAppId}' is not installed.");
            }

            ReparsePointManager.SafeDeleteDirectory(leftoverPersistDir);
            await RecordUninstallAsync("uninstall", null);
            return new PackageOperationResult(true, sanitizedAppId, PackageProviderKind.Portable, Message: $"'{sanitizedAppId}' is not installed; purged its leftover persisted user data.");
        }

        if (await IsInPlaceInstallAsync(pkg, cancellationToken))
        {
            string externalDir = NormalizePath(pkg.InstallDir!);
            string? strandedBackup = await RecoverInterruptedInPlaceSwapAsync(externalDir, pkg, cancellationToken);
            await RemoveRegistrationAsync(pkg);
            await RecordUninstallAsync("untrack", pkg.CurrentVersion);
            return new PackageOperationResult(
                Succeeded: true,
                PackageId: sanitizedAppId,
                Provider: PackageProviderKind.Portable,
                Version: pkg.CurrentVersion,
                Message: $"Untracked adopted portable app '{sanitizedAppId}' (external directory preserved at {externalDir}).{DescribeStrandedBackup(strandedBackup)}");
        }

        string appRoot = NormalizePath(string.IsNullOrWhiteSpace(pkg.InstallDir) ? paths.GetAppRoot(sanitizedAppId) : pkg.InstallDir);
        string currentJunction = Path.Combine(appRoot, "current");
        var history = await repository.GetVersionHistoryAsync(pkg.Id, cancellationToken);
        var versionDirs = history.Select(v => v.InstallPath)
            .Append(ReparsePointManager.GetJunctionTarget(currentJunction) ?? string.Empty)
            .Where(dir => IsDirectChild(dir, appRoot) && Directory.Exists(dir) && !ReparsePointManager.IsReparsePoint(dir))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var locks = versionDirs.SelectMany(dir => FindLocks(dir)).DistinctBy(p => p.ProcessId).ToList();
        if (locks.Count > 0)
        {
            var names = DescribeLocks(locks);
            return new PackageOperationResult(
                false,
                sanitizedAppId,
                PackageProviderKind.Portable,
                pkg.CurrentVersion,
                $"Cannot uninstall {sanitizedAppId} while it is in use by: {string.Join(", ", names)}. Nothing was changed.",
                LockingProcesses: names);
        }

        // Renaming fails as a whole when any file is open, so either every version directory is released or the app stays intact.
        cancellationToken.ThrowIfCancellationRequested();
        var renamed = new List<string>();
        try
        {
            foreach (string dir in versionDirs)
            {
                TryDeleteDirectory(dir + RemovingSuffix);
                await MoveDirectoryAsync(dir, dir + RemovingSuffix);
                renamed.Add(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (string dir in renamed)
            {
                await MoveDirectoryAsync(dir + RemovingSuffix, dir);
            }

            return new PackageOperationResult(
                false,
                sanitizedAppId,
                PackageProviderKind.Portable,
                pkg.CurrentVersion,
                $"Cannot uninstall {sanitizedAppId} because a file in '{appRoot}' is in use. Nothing was changed. ({ex.Message})");
        }

        if (ReparsePointManager.IsReparsePoint(currentJunction))
        {
            ReparsePointManager.RemoveReparsePointOnly(currentJunction);
        }

        await RemoveRegistrationAsync(pkg);

        bool rootRemoved = true;
        if (Directory.Exists(appRoot))
        {
            foreach (string leftover in Directory.EnumerateDirectories(appRoot).Where(IsHangarTemporaryDirectory).ToList())
            {
                TryDeleteDirectory(leftover);
            }

            rootRemoved = !Directory.EnumerateFileSystemEntries(appRoot).Any();
            if (rootRemoved)
            {
                TryDeleteDirectory(appRoot);
            }
        }

        if (purgePersistData)
        {
            ReparsePointManager.SafeDeleteDirectory(paths.GetAppPersistDir(sanitizedAppId));
        }

        await RecordUninstallAsync("uninstall", pkg.CurrentVersion);

        string message = purgePersistData
            ? $"Uninstalled {sanitizedAppId} and purged persisted user data."
            : $"Uninstalled {sanitizedAppId} (persisted user data preserved in persist\\{sanitizedAppId}).";
        return new PackageOperationResult(
            Succeeded: true,
            PackageId: sanitizedAppId,
            Provider: PackageProviderKind.Portable,
            Version: pkg.CurrentVersion,
            Message: rootRemoved ? message : $"{message} Remaining files were left in {appRoot}.");

        Task RecordUninstallAsync(string operation, string? oldVersion) => auditLogger.RecordAsync(
            operation,
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            sanitizedAppId,
            oldVersion,
            null,
            new Dictionary<string, string>
            {
                ["purge_persist"] = purgePersistData.ToString(),
                ["external_preserved"] = (operation == "untrack").ToString()
            },
            cancellationToken: CancellationToken.None);
    }

    private async Task RemoveRegistrationAsync(InstalledPackageRecord pkg)
    {
        await shimManager.RemoveShimsForPackageAsync(pkg.Id);
        foreach (var sc in await repository.GetShortcutsAsync(pkg.Id))
        {
            shellLinkService.RemoveShortcut(sc.ShortcutPath);
        }

        await repository.DeleteInstalledPackageAsync(pkg.Id);
    }

    /// <summary>
    /// True when the app root already holds files but no version recorded by Hangar. Only a custom apps directory can contain
    /// user folders; the default one is private to Hangar, where such files are leftovers of an interrupted install.
    /// </summary>
    private async Task<bool> IsForeignAppRootAsync(string appRoot, CancellationToken cancellationToken)
    {
        if (!paths.HasCustomAppsDirectory ||
            !Directory.Exists(appRoot) ||
            Directory.EnumerateFileSystemEntries(appRoot).All(IsHangarTemporaryDirectory))
        {
            return false;
        }

        foreach (var pkg in await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
        {
            var history = await repository.GetVersionHistoryAsync(pkg.Id, cancellationToken);
            if (history.Any(v => IsDirectChild(v.InstallPath, appRoot) && (pkg.InstallDir is null || !IsSamePath(v.InstallPath, pkg.InstallDir))))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Safely upgrades an adopted external directory (e.g., E:\Tools\pdf-x) in place using a same-volume
    /// sibling staging directory, Restart Manager lock detection, and atomic directory swap with rollback on error.
    /// </summary>
    private async Task<PackageOperationResult> UpgradeExternalInPlaceAsync(
        PortableInstallPayload payload,
        string sanitizedAppId,
        string canonicalId,
        InstalledPackageRecord? existingPkg,
        string externalDir,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string? previousVersion = existingPkg?.CurrentVersion;
        string stagingDir = externalDir + ".__hangar_new";
        string backupDir = externalDir + InPlaceBackupSuffix;

        string? strandedBackup = await RecoverInterruptedInPlaceSwapAsync(externalDir, existingPkg, cancellationToken);
        ReparsePointManager.SafeDeleteDirectory(stagingDir);

        var persistPaths = payload.PersistPaths;
        if (persistPaths.Count == 0)
        {
            persistPaths = [.. (await repository.GetPersistMappingsAsync(canonicalId, cancellationToken)).Select(m => m.RelativePath)];
        }

        ExtractionResult extractResult;
        IReadOnlyList<PersistMappingRecord> persistMappings;
        var userFiles = new UserFileCarryOver(externalDir, cancellationToken);
        try
        {
            persistMappings = CreateInPlacePersistMappings(canonicalId, externalDir, persistPaths);
            bool? effectiveStripOverride = payload.StripRootOverride ?? existingPkg?.StripRoot;
            extractResult = await extractor.ExtractAsync(
                payload.ArchiveFilePath,
                stagingDir,
                effectiveStripOverride,
                progress,
                cancellationToken);

            if (Directory.Exists(externalDir))
            {
                // Check Windows Restart Manager locks before swapping the adopted external directory.
                var locks = FindLocks(externalDir, progress);
                if (locks.Count > 0)
                {
                    var lockNames = DescribeLocks(locks);
                    progress?.Report(new OperationProgress("locks", $"Detected locking processes: {string.Join(", ", lockNames)}"));

                    if (payload.ForceCloseLockingProcesses)
                    {
                        locks = await CloseLockingProcessesAsync(locks, externalDir, progress, cancellationToken);
                    }
                }

                if (locks.Count > 0)
                {
                    var lockNames = DescribeLocks(locks);
                    TryDeleteDirectory(stagingDir);
                    return new PackageOperationResult(
                        Succeeded: false,
                        PackageId: sanitizedAppId,
                        Provider: PackageProviderKind.Portable,
                        Version: payload.Version,
                        Message: payload.ForceCloseLockingProcesses
                            ? $"Target directory is still locked by: {string.Join(", ", lockNames)}"
                            : $"Files in {externalDir} are locked by running processes: {string.Join(", ", lockNames)}",
                        DeferredSwap: payload.DeferSwapIfLocked,
                        LockingProcesses: lockNames);
                }

                userFiles.CopyTo(stagingDir, persistMappings.Select(m => m.RelativePath));
            }

            // Atomic same-volume sibling swap with rollback if moving new directory into place fails.
            progress?.Report(new OperationProgress("swap", $"Atomically updating {externalDir} -> {payload.Version}"));
            cancellationToken.ThrowIfCancellationRequested();
            bool movedOld = false;
            try
            {
                if (Directory.Exists(externalDir))
                {
                    await MoveDirectoryAsync(externalDir, backupDir);
                    movedOld = true;
                }

                await MoveDirectoryAsync(stagingDir, externalDir);
            }
            catch when (movedOld && !Directory.Exists(externalDir))
            {
                try
                {
                    await MoveDirectoryAsync(backupDir, externalDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best effort: the next upgrade or uninstall restores the backup.
                }

                throw;
            }
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }

        // The new version is live: record it even if the caller cancels now.
        cancellationToken = CancellationToken.None;

        var now = DateTimeOffset.UtcNow;
        var pkgRecord = new InstalledPackageRecord
        {
            Id = canonicalId,
            Provider = PackageProviderKind.Portable,
            PackageId = sanitizedAppId,
            DisplayName = string.IsNullOrWhiteSpace(payload.DisplayName) ? sanitizedAppId : payload.DisplayName,
            Source = payload.Source,
            CurrentVersion = payload.Version,
            PinnedVersion = payload.PinnedVersion ?? existingPkg?.PinnedVersion,
            Architecture = payload.Architecture,
            InstallScope = PackageInstallScope.User,
            InstallDir = externalDir,
            RepoUrl = payload.RepoUrl ?? existingPkg?.RepoUrl,
            AssetMatchRule = payload.AssetMatchRule ?? existingPkg?.AssetMatchRule,
            AssetMatchMode = payload.AssetMatchRule is not null ? payload.AssetMatchMode : (existingPkg?.AssetMatchMode ?? payload.AssetMatchMode),
            StripRoot = extractResult.StrippedRoot,
            Status = PackageInstallStatus.Installed,
            InstalledAtUtc = existingPkg?.InstalledAtUtc ?? now,
            UpdatedAtUtc = now
        };

        await repository.UpsertInstalledPackageAsync(pkgRecord, cancellationToken);
        await repository.RecordVersionAsync(
            new PackageVersionRecord
            {
                InstalledPackageId = canonicalId,
                Version = payload.Version,
                InstallPath = externalDir,
                AssetName = payload.AssetName ?? Path.GetFileName(payload.ArchiveFilePath),
                DownloadUrl = payload.DownloadUrl,
                Sha256 = payload.Sha256,
                AuthenticodeStatus = payload.AuthenticodeStatus,
                AuthenticodePublisher = payload.AuthenticodePublisher,
                DefenderScanStatus = payload.DefenderScanStatus,
                MotwCleared = payload.MotwCleared,
                IsActive = true,
                Retained = true,
                InstalledAtUtc = now
            },
            markAsActive: true,
            cancellationToken: cancellationToken);

        foreach (var superseded in await repository.GetVersionHistoryAsync(canonicalId, cancellationToken))
        {
            if (!superseded.IsActive && superseded.Retained && IsSamePath(superseded.InstallPath, externalDir))
            {
                await repository.RecordVersionAsync(superseded with { Retained = false }, markAsActive: false, cancellationToken);
            }
        }

        await repository.ReplacePersistMappingsAsync(canonicalId, persistMappings, cancellationToken);

        foreach (var shimDef in payload.Shims)
        {
            await shimManager.CreateOrUpdateShimAsync(
                canonicalId,
                sanitizedAppId,
                shimDef,
                targetBaseDirectoryOverride: externalDir,
                cancellationToken: cancellationToken);
        }

        string? keptDir = null;
        if (userFiles.LeftBehind)
        {
            keptDir = KeepInPlaceBackup(externalDir);
        }
        else
        {
            TryDeleteDirectory(backupDir);
        }

        var details = new Dictionary<string, string>
        {
            ["mode"] = "in_place_external",
            ["install_dir"] = externalDir,
            ["engine"] = extractResult.EngineUsed,
            ["carried_over"] = userFiles.CarriedOver.ToString(CultureInfo.InvariantCulture)
        };
        if (keptDir is not null)
        {
            details["previous_folder"] = keptDir;
        }

        await auditLogger.RecordAsync(
            "upgrade",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            sanitizedAppId,
            previousVersion,
            payload.Version,
            details,
            cancellationToken: cancellationToken);

        string message = $"Updated {sanitizedAppId} in place at {externalDir} ({previousVersion ?? "?"} -> {payload.Version}).";
        if (userFiles.CarriedOver > 0)
        {
            message += $" Carried over {userFiles.CarriedOver} file(s) from the previous folder.";
        }

        if (keptDir is not null)
        {
            message += $" Not everything was carried over (changed files that the new version also ships, extra programs and libraries), so the previous folder is kept at {keptDir}.";
        }

        return new PackageOperationResult(
            Succeeded: true,
            PackageId: sanitizedAppId,
            Provider: PackageProviderKind.Portable,
            Version: payload.Version,
            Message: message + DescribeStrandedBackup(strandedBackup));
    }

    private static string DescribeStrandedBackup(string? strandedBackup) => strandedBackup is null
        ? string.Empty
        : $" An earlier update had been interrupted; its previous folder is kept at {strandedBackup}.";

    /// <summary>
    /// Finishes or undoes a same-version reinstall that died between its two renames. A version directory only ever appears
    /// through a rename, so an existing one is complete and the replaced copy is obsolete.
    /// </summary>
    private static void RecoverInterruptedReplacement(string versionDir)
    {
        string replacedDir = versionDir + ReplacedSuffix;
        if (Directory.Exists(versionDir))
        {
            TryDeleteDirectory(replacedDir);
        }
        else if (Directory.Exists(replacedDir))
        {
            Directory.Move(replacedDir, versionDir);
        }
    }

    /// <summary>
    /// Undoes an in-place upgrade that died between its two renames. When the app folder exists as well, it is unknown
    /// which copy holds the user's data, so the backup is moved aside for good and its new path is returned.
    /// </summary>
    private async Task<string?> RecoverInterruptedInPlaceSwapAsync(
        string externalDir,
        InstalledPackageRecord? pkg,
        CancellationToken cancellationToken)
    {
        string backupDir = externalDir + InPlaceBackupSuffix;
        if (!Directory.Exists(backupDir))
        {
            return null;
        }

        string? keptDir = null;
        if (Directory.Exists(externalDir))
        {
            keptDir = KeepInPlaceBackup(externalDir);
        }
        else
        {
            await MoveDirectoryAsync(backupDir, externalDir);
        }

        await auditLogger.RecordAsync(
            "recovered",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            pkg?.PackageId,
            pkg?.CurrentVersion,
            null,
            new Dictionary<string, string>
            {
                ["install_dir"] = externalDir,
                ["restored_from"] = keptDir is null ? backupDir : string.Empty,
                ["previous_folder"] = keptDir ?? string.Empty
            },
            cancellationToken: cancellationToken);
        return keptDir;
    }

    /// <summary>Renames the in-place backup so that no later upgrade treats it as disposable, and returns where it is.</summary>
    private static string KeepInPlaceBackup(string externalDir)
    {
        string backupDir = externalDir + InPlaceBackupSuffix;
        string keptDir = $"{externalDir}.__hangar_kept-{DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}";
        try
        {
            Directory.Move(backupDir, keptDir);
            return keptDir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return backupDir;
        }
    }

    internal static IReadOnlyList<PersistMappingRecord> CreateInPlacePersistMappings(
        string installedPackageId,
        string externalDir,
        IEnumerable<string> persistRelativePaths) =>
        persistRelativePaths
            .Where(rel => !string.IsNullOrWhiteSpace(rel))
            .Select(rel => Path.GetRelativePath(
                externalDir,
                Discovery.SingleRootPathStripper.ResolveSafeDestinationPath(externalDir, rel.Trim().Replace('/', '\\').Trim('\\'))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(rel => new PersistMappingRecord
            {
                InstalledPackageId = installedPackageId,
                RelativePath = rel,
                PersistTarget = rel,
                // Nominal: an adopted app keeps its data in its own folder and is never linked into persist\.
                LinkKind = PersistLinkKind.Junction
            })
            .ToList();

    /// <summary>
    /// Copies what the user added to an adopted folder into the freshly extracted version. Declared persist paths win over
    /// shipped files. Undeclared files are added only where the new version ships nothing, and undeclared binaries never,
    /// because stale plugins and libraries can break the new version. LeftBehind tells that something was not carried over.
    /// </summary>
    private sealed class UserFileCarryOver(string externalDir, CancellationToken cancellationToken)
    {
        private static readonly string[] BinaryExtensions = [".exe", ".dll", ".ocx", ".pyd", ".node"];
        private static readonly EnumerationOptions EveryEntry = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

        private HashSet<string> _persistPaths = [];

        public int CarriedOver { get; private set; }
        public bool LeftBehind { get; private set; }

        public void CopyTo(string stagingDir, IEnumerable<string> persistRelativePaths)
        {
            _persistPaths = persistRelativePaths.Select(rel => Path.Combine(externalDir, rel)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            CopyDirectory(new DirectoryInfo(externalDir), stagingDir, insidePersistPath: false);
        }

        private void CopyDirectory(DirectoryInfo oldDir, string newDir, bool insidePersistPath)
        {
            Directory.CreateDirectory(newDir);
            foreach (var entry in oldDir.EnumerateFileSystemInfos("*", EveryEntry))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string newPath = Path.Combine(newDir, entry.Name);
                bool persist = insidePersistPath || _persistPaths.Contains(entry.FullName);
                bool shipped = Path.Exists(newPath);

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    CopyJunction(entry.FullName, newPath, replaceShipped: persist, shipped);
                }
                else if (shipped && File.Exists(newPath) != (entry is FileInfo))
                {
                    // A file on one side and a directory on the other.
                    if (!persist)
                    {
                        LeftBehind = true;
                        continue;
                    }

                    ReparsePointManager.SafeDeleteDirectory(newPath);
                    CopyEntry(entry, newPath, persist);
                }
                else if (entry is FileInfo file && !persist && (shipped || IsBinary(file)))
                {
                    LeftBehind = LeftBehind || !shipped || (!IsBinary(file) && !HasSameContent(file, new FileInfo(newPath)));
                }
                else
                {
                    CopyEntry(entry, newPath, persist);
                }
            }
        }

        private void CopyEntry(FileSystemInfo entry, string newPath, bool persist)
        {
            if (entry is DirectoryInfo directory)
            {
                CopyDirectory(directory, newPath, persist);
                return;
            }

            File.Copy(entry.FullName, newPath, overwrite: true);
            CarriedOver++;
        }

        private void CopyJunction(string oldPath, string newPath, bool replaceShipped, bool shipped)
        {
            // A junction into the adopted folder itself describes the previous layout, so only links to data elsewhere are recreated.
            string? target = ReparsePointManager.GetJunctionTarget(oldPath);
            if (target is null || !Directory.Exists(target) || IsSamePath(target, externalDir) || IsInside(target, externalDir) ||
                (shipped && !replaceShipped))
            {
                LeftBehind = true;
                return;
            }

            ReparsePointManager.SafeDeleteDirectory(newPath);
            ReparsePointManager.CreateOrSwapJunction(newPath, target);
            CarriedOver++;
        }

        private static bool IsBinary(FileInfo file) => BinaryExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase);

        private static bool HasSameContent(FileInfo left, FileInfo right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }

            using var leftStream = left.OpenRead();
            using var rightStream = right.OpenRead();
            byte[] leftBuffer = new byte[64 * 1024];
            byte[] rightBuffer = new byte[64 * 1024];
            int read;
            while ((read = leftStream.ReadAtLeast(leftBuffer, leftBuffer.Length, throwOnEndOfStream: false)) > 0)
            {
                if (rightStream.ReadAtLeast(rightBuffer, rightBuffer.Length, throwOnEndOfStream: false) != read ||
                    !leftBuffer.AsSpan(0, read).SequenceEqual(rightBuffer.AsSpan(0, read)))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private IReadOnlyList<LockingProcessInfo> FindLocks(string directory, IProgress<OperationProgress>? progress = null) =>
        restartManager.FindLockingProcessesInDirectory(directory, note => progress?.Report(new OperationProgress("locks", note)));

    /// <summary>
    /// Closes the given processes and returns whatever still locks the directory: a process that refused, or a sibling that remains.
    /// </summary>
    private async Task<IReadOnlyList<LockingProcessInfo>> CloseLockingProcessesAsync(
        IReadOnlyList<LockingProcessInfo> locks,
        string directory,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        await restartManager.TryGracefullyCloseAsync(locks, TimeSpan.FromSeconds(5), forceKillFallback: true, cancellationToken);
        return FindLocks(directory, progress);
    }

    private static List<string> DescribeLocks(IReadOnlyList<LockingProcessInfo> locks) =>
        locks.Select(p => $"{p.ApplicationName} (PID {p.ProcessId})").ToList();

    /// <summary>
    /// Renames a directory, retrying briefly because antivirus scanners hold just-written files open for a moment.
    /// </summary>
    private static async Task MoveDirectoryAsync(string source, string destination)
    {
        for (int delayMs = 50; ; delayMs *= 2)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && delayMs <= 800)
            {
                await Task.Delay(delayMs);
            }
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            ReparsePointManager.SafeDeleteDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Swept by the next operation on this app.
        }
    }

    private static bool IsHangarTemporaryDirectory(string path) =>
        Directory.Exists(path) &&
        (path.EndsWith(StagingSuffix, StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(ReplacedSuffix, StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(RemovingSuffix, StringComparison.OrdinalIgnoreCase));

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsSamePath(string left, string right) =>
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string path, string directory) =>
        NormalizePath(path).StartsWith(NormalizePath(directory) + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectChild(string path, string directory) =>
        !string.IsNullOrWhiteSpace(path) &&
        Path.GetDirectoryName(NormalizePath(path)) is { } parent &&
        IsSamePath(parent, directory);

    private static List<PersistMappingRecord> WirePersistMappings(
        string installedPackageId,
        string versionDir,
        string persistRoot,
        IReadOnlyList<string> persistRelativePaths)
    {
        var mappings = new List<PersistMappingRecord>();
        if (persistRelativePaths.Count == 0)
        {
            return mappings;
        }

        Directory.CreateDirectory(persistRoot);

        foreach (string rawRel in persistRelativePaths)
        {
            if (string.IsNullOrWhiteSpace(rawRel))
            {
                continue;
            }

            string rel = rawRel.Trim().Replace('/', '\\').Trim('\\');
            string inVersionPath = Discovery.SingleRootPathStripper.ResolveSafeDestinationPath(versionDir, rel);
            string inPersistPath = Discovery.SingleRootPathStripper.ResolveSafeDestinationPath(persistRoot, rel);

            bool existsAsFileInVersion = File.Exists(inVersionPath) && !ReparsePointManager.IsDirectory(inVersionPath);
            bool existsAsFileInPersist = File.Exists(inPersistPath) && !ReparsePointManager.IsDirectory(inPersistPath);
            bool looksLikeFile = existsAsFileInVersion || existsAsFileInPersist || !string.IsNullOrEmpty(Path.GetExtension(rel));

            if (looksLikeFile && !Directory.Exists(inVersionPath) && !Directory.Exists(inPersistPath))
            {
                // Persist single file via NTFS Hard Link.
                string? persistParent = Path.GetDirectoryName(inPersistPath);
                if (!string.IsNullOrEmpty(persistParent))
                {
                    Directory.CreateDirectory(persistParent);
                }

                if (!File.Exists(inPersistPath))
                {
                    if (File.Exists(inVersionPath))
                    {
                        File.Move(inVersionPath, inPersistPath);
                    }
                    else
                    {
                        File.WriteAllBytes(inPersistPath, []);
                    }
                }
                else if (File.Exists(inVersionPath))
                {
                    File.Delete(inVersionPath);
                }

                ReparsePointManager.CreateHardLink(inVersionPath, inPersistPath);
                mappings.Add(new PersistMappingRecord
                {
                    InstalledPackageId = installedPackageId,
                    RelativePath = rel,
                    PersistTarget = rel,
                    LinkKind = PersistLinkKind.HardLink
                });
            }
            else
            {
                // Persist directory via NTFS Directory Junction.
                if (!Directory.Exists(inPersistPath))
                {
                    if (Directory.Exists(inVersionPath) && !ReparsePointManager.IsReparsePoint(inVersionPath))
                    {
                        string? persistParent = Path.GetDirectoryName(inPersistPath);
                        if (!string.IsNullOrEmpty(persistParent))
                        {
                            Directory.CreateDirectory(persistParent);
                        }

                        Directory.Move(inVersionPath, inPersistPath);
                    }
                    else
                    {
                        Directory.CreateDirectory(inPersistPath);
                    }
                }
                else if (Directory.Exists(inVersionPath))
                {
                    // Existing user data in persist takes precedence; safely remove shipped default folder.
                    ReparsePointManager.SafeDeleteDirectory(inVersionPath);
                }

                ReparsePointManager.CreateOrSwapJunction(inVersionPath, inPersistPath);
                mappings.Add(new PersistMappingRecord
                {
                    InstalledPackageId = installedPackageId,
                    RelativePath = rel,
                    PersistTarget = rel,
                    LinkKind = PersistLinkKind.Junction
                });
            }
        }

        return mappings;
    }

    private static IReadOnlyList<ShimDefinition> ResolveEffectiveShims(
        IReadOnlyList<ShimDefinition> requestedShims,
        string versionDir,
        IReadOnlyList<string> executableRelativePaths)
    {
        if (executableRelativePaths.Count != 1)
        {
            return requestedShims;
        }

        string onlyExecutable = executableRelativePaths[0];
        if (requestedShims.Count == 0)
        {
            // If no explicit shims were requested and there is a single obvious .exe, auto-shim it.
            return [new ShimDefinition(Path.GetFileNameWithoutExtension(onlyExecutable), onlyExecutable, null, ShimSubsystem.Cli)];
        }

        // Retarget shims whose file is not part of this version (0.1.2 and earlier recorded auto-inferred shims with a staging path).
        return requestedShims
            .Select(shim => IsFileInside(shim.TargetRelativePath, versionDir) ? shim : shim with { TargetRelativePath = onlyExecutable })
            .ToList();
    }

    private static bool IsFileInside(string relativePath, string directory)
    {
        string fullPath = Path.Combine(directory, relativePath.Trim().Replace('/', '\\').TrimStart('\\'));
        return File.Exists(fullPath) && IsInside(fullPath, directory);
    }
}
