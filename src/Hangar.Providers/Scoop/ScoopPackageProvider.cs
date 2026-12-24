using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Providers.Scoop;

/// <summary>
/// Native Scoop provider: directly parses local Scoop Git buckets and JSON manifests in C#.
/// Zero PowerShell process polling for browsing, searching, listing, or update checks.
/// Installs/upgrades leverage Hangar's resumable downloader, hash verification, and portable runtime.
/// </summary>
public sealed class ScoopPackageProvider(
    ScoopBucketReader bucketReader,
    HangarPaths paths,
    HangarRepository repository,
    ResumableDownloader downloader,
    PortableRuntimeService portableRuntime,
    ISupplyChainVerifier? supplyChainVerifier = null) : IPackageProvider
{
    public PackageProviderKind Kind => PackageProviderKind.Scoop;
    public string Name => "Scoop (Native JSON/Git)";

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(bucketReader.IsScoopPresent());

    public async Task<IReadOnlyList<PackageSearchResult>> SearchAsync(
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        var entries = await bucketReader.SearchManifestsAsync(query, limit, cancellationToken);
        return entries.Select(e => new PackageSearchResult(
            Provider: PackageProviderKind.Scoop,
            PackageId: e.Name,
            DisplayName: e.Name,
            Source: e.Bucket,
            LatestVersion: e.Manifest.Version,
            Description: e.Manifest.Description,
            HomepageUrl: e.Manifest.Homepage)).ToList();
    }

    public async Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(
        CancellationToken cancellationToken = default)
    {
        var byId = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);

        // 1. Native Scoop installs discovered directly on disk (<scoop>\apps\<app>\current\manifest.json)
        var nativeApps = await bucketReader.GetInstalledScoopAppsAsync(cancellationToken);
        foreach (var app in nativeApps)
        {
            string key = PackageKey.Create(PackageProviderKind.Scoop, app.Name, app.Bucket);
            byId[key] = new InstalledPackageRecord
            {
                Id = key,
                Provider = PackageProviderKind.Scoop,
                PackageId = app.Name,
                DisplayName = app.Name,
                Source = app.Bucket,
                CurrentVersion = app.InstalledVersion,
                PinnedVersion = app.IsHeld ? app.InstalledVersion : null,
                Architecture = app.Architecture,
                InstallScope = PackageInstallScope.User,
                InstallDir = app.CurrentDirectory
            };
        }

        // 2. Scoop manifests installed & managed inside Hangar's portable runtime (recorded in SQLite)
        var managed = await repository.GetInstalledPackagesAsync(PackageProviderKind.Scoop, cancellationToken);
        foreach (var m in managed)
        {
            byId[m.Id] = m;
        }

        return byId.Values.OrderBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(
        CancellationToken cancellationToken = default)
    {
        var installed = await GetInstalledAsync(cancellationToken);
        var updates = new List<PackageUpdateInfo>();

        foreach (var pkg in installed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestEntry = await bucketReader.FindManifestAsync(pkg.PackageId, pkg.Source, cancellationToken)
                                ?? await bucketReader.FindManifestAsync(pkg.PackageId, null, cancellationToken);
            if (manifestEntry?.Manifest.Version is not { Length: > 0 } latestVersion)
            {
                continue;
            }

            if (ReleaseVersionComparer.IsUpdate(pkg.CurrentVersion, latestVersion))
            {
                updates.Add(new PackageUpdateInfo(
                    Provider: PackageProviderKind.Scoop,
                    PackageId: pkg.PackageId,
                    DisplayName: pkg.DisplayName,
                    Source: manifestEntry.Bucket,
                    InstalledVersion: pkg.CurrentVersion,
                    AvailableVersion: latestVersion,
                    IsPinned: !string.IsNullOrWhiteSpace(pkg.PinnedVersion),
                    ReleaseNotesUrl: manifestEntry.Manifest.Homepage));
            }
        }

        return updates.OrderBy(u => u.PackageId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Synchronizes local Scoop Git bucket repositories directly via git pull --ff-only (no PowerShell).
    /// The result maps every bucket to whether it is up to date now; false means that the pull failed or it is not a Git clone.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, bool>> SyncBucketsViaGitAsync(
        CancellationToken cancellationToken = default)
    {
        var outcomes = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (string bucket in bucketReader.GetBucketNames())
        {
            string dir = Path.Combine(bucketReader.BucketsDirectory, bucket);
            if (!Directory.Exists(Path.Combine(dir, ".git")))
            {
                outcomes[bucket] = false;
                continue;
            }

            outcomes[bucket] = await PullAsync(dir, cancellationToken);
        }

        return outcomes;
    }

    private static async Task<bool> PullAsync(string repositoryDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                ArgumentList = { "-C", repositoryDirectory, "pull", "--ff-only", "--quiet" },
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        // A bucket that asks for credentials has to fail instead of waiting for an answer nobody can give.
        proc.StartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        proc.StartInfo.Environment["GCM_INTERACTIVE"] = "never";

        try
        {
            proc.Start();
        }
        catch (Win32Exception)
        {
            return false;
        }

        proc.StandardInput.Close();
        try
        {
            Task stdout = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            Task stderr = proc.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr, proc.WaitForExitAsync(cancellationToken));
            return proc.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is Win32Exception or AggregateException or InvalidOperationException)
            {
                // Already exiting.
            }

            throw;
        }
    }

    public async Task<PackageOperationResult> InstallAsync(
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var existing = await FindRowsAsync(request.PackageId, request.Source, cancellationToken);
        var entry = await bucketReader.FindManifestAsync(
            request.PackageId,
            string.IsNullOrWhiteSpace(request.Source) ? existing.FirstOrDefault()?.Source : request.Source,
            cancellationToken);
        if (entry is null)
        {
            return Failure(request.PackageId, null, $"Scoop manifest '{request.PackageId}' was not found in local buckets.", isPermanent: true);
        }

        string version = entry.Manifest.Version ?? "unknown";
        if (!string.IsNullOrWhiteSpace(request.Version) && !MachineStateDiffEngine.VersionsEqual(request.Version, version))
        {
            return Failure(
                entry.Name,
                version,
                $"Version {request.Version} of Scoop package '{entry.Name}' is not available: bucket '{entry.Bucket}' has {version}, and Scoop buckets keep only one version.",
                isPermanent: true);
        }

        var payload = ScoopBucketReader.ResolveManifestPayload(entry.Manifest, request.Architecture);
        if (string.IsNullOrWhiteSpace(payload.Url))
        {
            return Failure(entry.Name, version, "Scoop manifest does not define a downloadable URL for this architecture.", isPermanent: true);
        }

        if (payload.UnsupportedReason is not null)
        {
            return Failure(
                entry.Name,
                version,
                $"Hangar cannot install Scoop package '{entry.Name}': {payload.UnsupportedReason}. Install it with `scoop install {entry.Bucket}/{entry.Name}`.",
                isPermanent: true);
        }

        paths.EnsureDirectoriesExist();
        string fileName = payload.FileName ?? $"{entry.Name}-{version}.zip";
        string downloadPath = paths.GetDownloadPath($"scoop-{entry.Name}-{version}-{fileName}");

        var dl = await downloader.DownloadAsync(payload.Url, downloadPath, progress, cancellationToken);

        // Enforce the hash the manifest declares before extraction. The pipeline below knows SHA-256 only.
        bool verifiedBySha512 = false;
        if (payload.Hash is { } declared && payload.Sha256 is null)
        {
            progress?.Report(new OperationProgress("security", $"Verifying {declared.Algorithm.Name} checksum for {fileName}..."));
            byte[] actual;
            await using (var stream = File.OpenRead(dl.FilePath))
            {
                actual = await CryptographicOperations.HashDataAsync(declared.Algorithm, stream, cancellationToken);
            }

            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(declared.Hex)))
            {
                return Failure(
                    entry.Name,
                    version,
                    $"{declared.Algorithm.Name} MISMATCH for Scoop package '{entry.Name}': expected {declared.Hex}, actual {Convert.ToHexStringLower(actual)}.",
                    isPermanent: true);
            }

            // MD5 and SHA-1 catch a damaged download but are too weak to vouch for its origin.
            verifiedBySha512 = declared.Algorithm == HashAlgorithmName.SHA512;
        }

        DefenderScanStatus defenderStatus = DefenderScanStatus.Skipped;
        bool motwCleared = false;
        if (supplyChainVerifier is not null)
        {
            var verify = await supplyChainVerifier.VerifyArchiveAsync(new SupplyChainVerificationRequest
            {
                DownloadedFilePath = dl.FilePath,
                AssetName = fileName,
                ComputedSha256Hex = dl.Sha256Hex,
                ExpectedSha256Hex = payload.Sha256,
                RequireChecksum = (request.RequireChecksumVerification && !verifiedBySha512) || payload.Sha256 is not null,
                RunDefenderScan = request.RunDefenderScan,
                ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
            }, progress, cancellationToken);

            if (!verify.Passed)
            {
                return Failure(entry.Name, version, verify.FailureReason ?? "Supply-chain verification failed.", isPermanent: true);
            }

            defenderStatus = verify.DefenderStatus;
            motwCleared = verify.MotwCleared;
        }
        else if (payload.Sha256 is not null &&
                 !string.Equals(payload.Sha256, dl.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            return Failure(
                entry.Name,
                version,
                $"SHA-256 mismatch for Scoop package '{entry.Name}': expected {payload.Sha256}, actual {dl.Sha256Hex}.",
                isPermanent: true);
        }

        string appId = GetAppId(entry.Name);
        var runtimeRow = await FindRuntimeRowAsync(appId, cancellationToken);
        PackageOperationResult deployResult;
        string? repackedArchive = null;
        try
        {
            var archive = await ApplyExtractDirAsync(dl.FilePath, payload.ExtractDir, progress, cancellationToken);
            if (archive is null)
            {
                return Failure(
                    entry.Name,
                    version,
                    $"Scoop package '{entry.Name}' expects the folder '{payload.ExtractDir}' in its archive, but '{fileName}' does not contain it.",
                    isPermanent: true);
            }

            repackedArchive = archive.Value.IsRepacked ? archive.Value.FilePath : null;
            deployResult = await portableRuntime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
            {
                AppId = appId,
                DisplayName = entry.Name,
                Version = version,
                ArchiveFilePath = archive.Value.FilePath,
                Source = runtimeRow?.Source ?? entry.Bucket,
                AssetName = fileName,
                DownloadUrl = payload.Url,
                Sha256 = dl.Sha256Hex,
                StripRootOverride = archive.Value.StripRoot,
                Architecture = request.Architecture,
                Shims = request.Shims.Count > 0 ? request.Shims : payload.Shims,
                ShimsFromManifest = request.Shims.Count == 0,
                PersistPaths = request.PersistPaths.Count > 0 ? request.PersistPaths : payload.Persist,
                ReplacePersistPaths = request.ReplacePersistPaths,
                Shortcuts = request.Shortcuts.Count > 0 ? request.Shortcuts : payload.Shortcuts,
                DefenderScanStatus = defenderStatus,
                MotwCleared = motwCleared,
                ForceCloseLockingProcesses = request.ForceCloseLockingProcesses,
                DeferSwapIfLocked = request.DeferSwapIfLocked
            }, progress, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !HasSignatureOfItsExtension(dl.FilePath, fileName))
        {
            return Failure(
                entry.Name,
                version,
                $"Scoop package '{entry.Name}' has an unsupported installer format: '{Path.GetFileName(new Uri(payload.Url).AbsolutePath)}' is not an archive Hangar can extract ({ex.Message}).",
                isPermanent: true);
        }
        finally
        {
            if (repackedArchive is not null)
            {
                File.Delete(repackedArchive);
            }
        }

        if (!deployResult.Succeeded)
        {
            return deployResult with { PackageId = entry.Name, Provider = PackageProviderKind.Scoop };
        }

        // The files are in place: record them even if the caller cancels now.
        cancellationToken = CancellationToken.None;

        // Also record under canonical Scoop provider key for declarative hangar.toml matching. The runtime's row knows
        // where the app is and which version is active, which is still the previous one after a deferred swap.
        var deployed = await FindRuntimeRowAsync(appId, cancellationToken);
        string scoopKey = PackageKey.Create(PackageProviderKind.Scoop, entry.Name, entry.Bucket);
        string? currentPin = existing.FirstOrDefault()?.PinnedVersion;
        await repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = scoopKey,
            Provider = PackageProviderKind.Scoop,
            PackageId = entry.Name,
            DisplayName = entry.Name,
            Source = entry.Bucket,
            CurrentVersion = deployed?.CurrentVersion ?? version,
            PinnedVersion = deployResult.DeferredSwap ? currentPin : request.Version ?? (currentPin is null ? null : version),
            Architecture = request.Architecture,
            InstallDir = deployed?.InstallDir,
            Status = deployed?.Status ?? PackageInstallStatus.Installed,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);

        foreach (var otherBucket in existing.Where(row => !string.Equals(row.Id, scoopKey, StringComparison.OrdinalIgnoreCase)))
        {
            await repository.DeleteInstalledPackageAsync(otherBucket.Id, cancellationToken);
        }

        return deployResult with
        {
            PackageId = entry.Name,
            Provider = PackageProviderKind.Scoop,
            Message = deployResult.Message + await DescribeLimitationsAsync(deployed, version, payload.SkippedScripts)
        };
    }

    public Task<PackageOperationResult> UpgradeAsync(
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return InstallAsync(new PackageInstallRequest
        {
            PackageId = request.PackageId,
            Source = request.Source,
            Version = request.TargetVersion,
            RunDefenderScan = request.RunDefenderScan,
            RequireChecksumVerification = request.RequireChecksumVerification,
            ConfirmedMotwRemoval = request.ConfirmedMotwRemoval,
            ForceCloseLockingProcesses = request.ForceCloseLockingProcesses,
            DeferSwapIfLocked = request.DeferSwapIfLocked
        }, progress, cancellationToken);
    }

    public async Task<PackageOperationResult> UninstallAsync(
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string appId = GetAppId(request.PackageId);
        var rows = await FindRowsAsync(request.PackageId, request.Source, cancellationToken);
        var runtimeRow = await FindRuntimeRowAsync(appId, cancellationToken);

        var result = await portableRuntime.UninstallAsync(
            appId,
            runtimeRow?.Source ?? request.Source ?? "main",
            request.PurgePersistData,
            cancellationToken);

        // A running app is still installed, so its row has to stay.
        if (result.Succeeded || runtimeRow is null)
        {
            foreach (var row in rows)
            {
                await repository.DeleteInstalledPackageAsync(row.Id, CancellationToken.None);
            }
        }

        if (runtimeRow is null && bucketReader.IsInstalledByScoop(request.PackageId))
        {
            return Failure(
                request.PackageId,
                null,
                $"'{request.PackageId}' was installed by Scoop, not by Hangar. Remove it with `scoop uninstall {request.PackageId}`.",
                isPermanent: true);
        }

        if (runtimeRow is null && rows.Count > 0)
        {
            result = new PackageOperationResult(
                true,
                request.PackageId,
                PackageProviderKind.Scoop,
                rows[0].CurrentVersion,
                $"'{request.PackageId}' was no longer installed; removed its record.");
        }

        return result with { PackageId = request.PackageId, Provider = PackageProviderKind.Scoop };
    }

    private static PackageOperationResult Failure(string packageId, string? version, string message, bool isPermanent) =>
        new(false, packageId, PackageProviderKind.Scoop, version, message, IsPermanentFailure: isPermanent);

    private static string GetAppId(string packageName) => PackageKey.SanitizePortableAppId($"scoop-{packageName}");

    /// <summary>Hangar's rows for a Scoop app in any bucket, the requested bucket first.</summary>
    private async Task<List<InstalledPackageRecord>> FindRowsAsync(string name, string? bucket, CancellationToken cancellationToken) =>
        (await repository.GetInstalledPackagesAsync(PackageProviderKind.Scoop, cancellationToken))
            .Where(p => string.Equals(p.PackageId, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => string.Equals(p.Source, bucket, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>The portable row that holds the files of a Scoop app installed by Hangar.</summary>
    private async Task<InstalledPackageRecord?> FindRuntimeRowAsync(string appId, CancellationToken cancellationToken) =>
        (await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
            .FirstOrDefault(p => string.Equals(p.PackageId, appId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Makes the manifest's extract_dir the root of the archive. The runtime can strip a single root folder itself;
    /// for any other layout the folder is repacked. Returns null when the archive does not contain the folder.
    /// </summary>
    private static async Task<(string FilePath, bool StripRoot, bool IsRepacked)?> ApplyExtractDirAsync(
        string archivePath,
        string? extractDir,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string folder = (extractDir ?? string.Empty).Trim().Replace('/', '\\').Trim('\\');
        if (folder.Length == 0 || archivePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (archivePath, false, false);
        }

        if (TryListEntries(archivePath) is { } entries &&
            string.Equals(SingleRootPathStripper.BuildExtractionPlan(entries).DetectedRootDirectory, folder, StringComparison.OrdinalIgnoreCase))
        {
            return (archivePath, true, false);
        }

        string workDir = archivePath + ".extract";
        string repacked = archivePath + ".extract.zip";
        ReparsePointManager.SafeDeleteDirectory(workDir);
        File.Delete(repacked);
        try
        {
            await new ArchiveExtractor().ExtractAsync(archivePath, workDir, stripRootOverride: false, progress, cancellationToken);
            string source = SingleRootPathStripper.ResolveSafeDestinationPath(workDir, folder);
            if (!Directory.Exists(source))
            {
                return null;
            }

            await ZipFile.CreateFromDirectoryAsync(source, repacked, CompressionLevel.NoCompression, includeBaseDirectory: false, cancellationToken);
            return (repacked, false, true);
        }
        catch
        {
            File.Delete(repacked);
            throw;
        }
        finally
        {
            ReparsePointManager.SafeDeleteDirectory(workDir);
        }
    }

    /// <summary>Entry names of an archive whose table of contents can be read without unpacking it, else null.</summary>
    private static List<string>? TryListEntries(string archivePath)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            return zip.Entries.Select(e => e.FullName).ToList();
        }

        if (!archivePath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
            !SevenZipNativeBindings.TryGetFormatClsid(archivePath, out Guid format))
        {
            return null;
        }

        using var native7z = SevenZipNativeBindings.TryLoad();
        try
        {
            return native7z?.ListEntries(archivePath, format).Select(e => e.IsDirectory ? e.Path + "/" : e.Path).ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or COMException)
        {
            return null;
        }
    }

    /// <summary>False when a download that should be an archive is something else, typically an installer behind "#/dl.7z".</summary>
    private static bool HasSignatureOfItsExtension(string filePath, string fileName)
    {
        ReadOnlySpan<byte> expected = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".zip" => "PK"u8,
            ".7z" => "7z"u8,
            ".gz" or ".tgz" => [0x1F, 0x8B],
            ".xz" or ".txz" => [0xFD, (byte)'7'],
            _ => []
        };

        Span<byte> actual = stackalloc byte[expected.Length];
        using var stream = File.OpenRead(filePath);
        return stream.ReadAtLeast(actual, actual.Length, throwOnEndOfStream: false) == expected.Length && actual.SequenceEqual(expected);
    }

    private async Task<string> DescribeLimitationsAsync(InstalledPackageRecord? deployed, string version, IReadOnlyList<string> skippedScripts)
    {
        string text = string.Empty;
        if (deployed is not null)
        {
            string? versionDir = (await repository.GetVersionHistoryAsync(deployed.Id)).FirstOrDefault(v => v.Version == version)?.InstallPath;
            var missing = (await repository.GetShimsAsync(deployed.Id))
                .Where(shim => versionDir is not null && !File.Exists(Path.Combine(versionDir, shim.TargetRelativePath)))
                .Select(shim => shim.TargetRelativePath)
                .ToList();
            if (missing.Count > 0)
            {
                text += $" Warning: these commands do not work because their program is missing: {string.Join(", ", missing)}.";
            }
        }

        return skippedScripts.Count == 0
            ? text
            : $"{text} Warning: Hangar did not run the manifest's {string.Join(" and ", skippedScripts)} script, so the app may need manual setup.";
    }
}
