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
    public IReadOnlyList<ShortcutDefinition> Shortcuts { get; init; } = [];
    public AuthenticodeStatus AuthenticodeStatus { get; init; } = AuthenticodeStatus.NotApplicable;
    public string? AuthenticodePublisher { get; init; }
    public DefenderScanStatus DefenderScanStatus { get; init; } = DefenderScanStatus.Skipped;
    public bool MotwCleared { get; init; }
    public bool ForceCloseLockingProcesses { get; init; }
    public bool DeferSwapIfLocked { get; init; } = true;
    public string? ShortcutDirectoryOverride { get; init; }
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
    public async Task<PackageOperationResult> InstallOrUpgradeFromArchiveAsync(
        PortableInstallPayload payload,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        paths.EnsureDirectoriesExist();

        string sanitizedAppId = PackageKey.SanitizePortableAppId(payload.AppId);
        string canonicalId = PackageKey.Create(PackageProviderKind.Portable, sanitizedAppId, payload.Source);
        string versionDir = paths.GetAppVersionDir(sanitizedAppId, payload.Version);
        string currentJunction = paths.GetAppCurrentJunction(sanitizedAppId);
        string persistRoot = paths.GetAppPersistDir(sanitizedAppId);

        var existingPkg = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken);
        string? previousVersion = existingPkg?.CurrentVersion;
        bool isUpgrade = existingPkg is not null;

        // 1. Extract into a clean staging directory inside apps\<id>\<version>.staging, then atomically rename to <version>.
        string stagingDir = versionDir + ".staging";
        if (Directory.Exists(stagingDir))
        {
            ReparsePointManager.SafeDeleteDirectory(stagingDir);
        }

        ExtractionResult extractResult;
        try
        {
            bool? effectiveStripOverride = payload.StripRootOverride ?? existingPkg?.StripRoot;
            extractResult = await extractor.ExtractAsync(
                payload.ArchiveFilePath,
                stagingDir,
                effectiveStripOverride,
                progress,
                cancellationToken);

            // Replace versionDir if re-installing the same version cleanly (never traversing reparse points).
            if (Directory.Exists(versionDir))
            {
                var versionLocks = restartManager.FindLockingProcessesInDirectory(versionDir);
                if (versionLocks.Count > 0)
                {
                    if (payload.ForceCloseLockingProcesses)
                    {
                        await restartManager.TryGracefullyCloseAsync(versionLocks, TimeSpan.FromSeconds(5), forceKillFallback: true, cancellationToken);
                    }
                    else
                    {
                        ReparsePointManager.SafeDeleteDirectory(stagingDir);
                        var lockNames = versionLocks.Select(p => $"{p.ApplicationName} (PID {p.ProcessId})").ToList();
                        return new PackageOperationResult(
                            Succeeded: false,
                            PackageId: sanitizedAppId,
                            Provider: PackageProviderKind.Portable,
                            Version: payload.Version,
                            Message: $"Target version directory is locked by: {string.Join(", ", lockNames)}",
                            DeferredSwap: false,
                            LockingProcesses: lockNames);
                    }
                }

                ReparsePointManager.SafeDeleteDirectory(versionDir);
            }

            Directory.Move(stagingDir, versionDir);
        }
        catch
        {
            if (Directory.Exists(stagingDir))
            {
                ReparsePointManager.SafeDeleteDirectory(stagingDir);
            }

            throw;
        }

        // 2. Wire persist mappings (NTFS Junction for directories, Hard Link for files) into the new version dir.
        var persistMappings = WirePersistMappings(canonicalId, versionDir, persistRoot, payload.PersistPaths);

        // 3. Before swapping `current`, inspect active directory for locking processes via Windows Restart Manager.
        bool deferredSwap = false;
        IReadOnlyList<string>? lockingProcessNames = null;

        if (Directory.Exists(currentJunction))
        {
            string activeDir = ReparsePointManager.GetJunctionTarget(currentJunction) ?? currentJunction;
            var locks = restartManager.FindLockingProcessesInDirectory(activeDir);
            if (locks.Count > 0)
            {
                lockingProcessNames = locks.Select(p => $"{p.ApplicationName} (PID {p.ProcessId})").ToList();
                progress?.Report(new OperationProgress(
                    "locks",
                    $"Detected locking processes: {string.Join(", ", lockingProcessNames)}"));

                if (payload.ForceCloseLockingProcesses)
                {
                    bool closed = await restartManager.TryGracefullyCloseAsync(
                        locks,
                        TimeSpan.FromSeconds(5),
                        forceKillFallback: true,
                        cancellationToken);
                    if (!closed && payload.DeferSwapIfLocked)
                    {
                        deferredSwap = true;
                    }
                }
                else if (payload.DeferSwapIfLocked)
                {
                    deferredSwap = true;
                }
                else
                {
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
            }
        }

        // 4. Atomically swap `current` NTFS Junction unless deferred due to locks.
        if (!deferredSwap)
        {
            progress?.Report(new OperationProgress("swap", $"Switching current junction -> {payload.Version}"));
            ReparsePointManager.CreateOrSwapJunction(currentJunction, versionDir);
        }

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
            InstallDir = paths.GetAppRoot(sanitizedAppId),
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
        var effectiveShims = ResolveEffectiveShims(payload.Shims, versionDir, extractResult.ExtractedExecutables);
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
                ["files"] = extractResult.ExtractedFilesCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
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

        if (targetRecord is null || !Directory.Exists(targetRecord.InstallPath))
        {
            return new PackageOperationResult(false, sanitizedAppId, PackageProviderKind.Portable, targetVersion, $"Retained version '{targetVersion}' was not found on disk.");
        }

        string currentJunction = paths.GetAppCurrentJunction(sanitizedAppId);
        if (Directory.Exists(currentJunction))
        {
            string activeDir = ReparsePointManager.GetJunctionTarget(currentJunction) ?? currentJunction;
            var locks = restartManager.FindLockingProcessesInDirectory(activeDir);
            if (locks.Count > 0)
            {
                if (forceCloseLockingProcesses)
                {
                    await restartManager.TryGracefullyCloseAsync(locks, TimeSpan.FromSeconds(5), forceKillFallback: true, cancellationToken);
                }
                else
                {
                    var names = locks.Select(p => $"{p.ApplicationName} (PID {p.ProcessId})").ToList();
                    return new PackageOperationResult(false, sanitizedAppId, PackageProviderKind.Portable, targetVersion, $"Cannot rollback while locked by: {string.Join(", ", names)}", false, names);
                }
            }
        }

        // Re-ensure persist links exist inside the rollback target version directory.
        var persistMappings = await repository.GetPersistMappingsAsync(pkg.Id, cancellationToken);
        if (persistMappings.Count > 0)
        {
            WirePersistMappings(pkg.Id, targetRecord.InstallPath, paths.GetAppPersistDir(sanitizedAppId), persistMappings.Select(m => m.RelativePath).ToList());
        }

        string oldVersion = pkg.CurrentVersion;
        ReparsePointManager.CreateOrSwapJunction(currentJunction, targetRecord.InstallPath);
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
    /// Uninstalls a portable app safely: unlinks shims, shortcuts, `current`, and version directories
    /// WITHOUT EVER deleting through any persist NTFS Junction or Symlink.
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

        string resolvedId = pkg?.Id ?? canonicalId;
        string? oldVersion = pkg?.CurrentVersion;

        await shimManager.RemoveShimsForPackageAsync(resolvedId, cancellationToken);

        var shortcuts = await repository.GetShortcutsAsync(resolvedId, cancellationToken);
        foreach (var sc in shortcuts)
        {
            shellLinkService.RemoveShortcut(sc.ShortcutPath);
        }

        string appRoot = paths.GetAppRoot(sanitizedAppId);
        if (Directory.Exists(appRoot))
        {
            // SafeDeleteDirectory checks FILE_ATTRIBUTE_REPARSE_POINT on every node (including `current` and persist junctions)
            // so persist\<app-id>\ user data is NEVER touched!
            ReparsePointManager.SafeDeleteDirectory(appRoot);
        }

        if (purgePersistData)
        {
            string persistDir = paths.GetAppPersistDir(sanitizedAppId);
            if (Directory.Exists(persistDir))
            {
                ReparsePointManager.SafeDeleteDirectory(persistDir);
            }
        }

        if (pkg is not null)
        {
            await repository.DeleteInstalledPackageAsync(pkg.Id, cancellationToken);
        }

        await auditLogger.RecordAsync(
            "uninstall",
            AuditOutcome.Success,
            PackageProviderKind.Portable,
            sanitizedAppId,
            oldVersion,
            null,
            new Dictionary<string, string> { ["purge_persist"] = purgePersistData.ToString() },
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: true,
            PackageId: sanitizedAppId,
            Provider: PackageProviderKind.Portable,
            Version: oldVersion,
            Message: purgePersistData
                ? $"Uninstalled {sanitizedAppId} and purged persisted user data."
                : $"Uninstalled {sanitizedAppId} (persisted user data preserved in persist\\{sanitizedAppId}).");
    }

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
        IReadOnlyList<string> extractedExecutables)
    {
        if (requestedShims.Count > 0)
        {
            return requestedShims;
        }

        // If no explicit shims were requested and there is a single obvious .exe, auto-shim it.
        if (extractedExecutables.Count == 1)
        {
            string exeFull = extractedExecutables[0];
            string rel = Path.GetRelativePath(versionDir, exeFull);
            string name = Path.GetFileNameWithoutExtension(exeFull);
            return [new ShimDefinition(name, rel, null, ShimSubsystem.Cli)];
        }

        return [];
    }
}
