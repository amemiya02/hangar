using System.Diagnostics;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Providers.Scoop;

/// <summary>
/// Native Scoop provider: directly parses local Scoop Git buckets and JSON manifests in C#.
/// Zero PowerShell process polling for browsing, searching, listing, or update checks.
/// Installs/upgrades leverage Hangar's resumable downloader, SHA-256 verification, and portable runtime.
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

            if (!string.Equals(pkg.CurrentVersion, latestVersion, StringComparison.OrdinalIgnoreCase))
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

            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "git",
                    ArgumentList = { "-C", dir, "pull", "--ff-only", "--quiet" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                if (proc is null)
                {
                    outcomes[bucket] = false;
                    continue;
                }

                await proc.WaitForExitAsync(cancellationToken);
                outcomes[bucket] = proc.ExitCode == 0;
            }
            catch
            {
                outcomes[bucket] = false;
            }
        }

        return outcomes;
    }

    public async Task<PackageOperationResult> InstallAsync(
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entry = await bucketReader.FindManifestAsync(request.PackageId, request.Source, cancellationToken);
        if (entry is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.Scoop, Message: $"Scoop manifest '{request.PackageId}' was not found in local buckets.");
        }

        string version = entry.Manifest.Version ?? "unknown";
        var (url, expectedSha256, shims, persist, shortcuts) = ScoopBucketReader.ResolveManifestPayload(entry.Manifest, request.Architecture);
        if (string.IsNullOrWhiteSpace(url))
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.Scoop, version, "Scoop manifest does not define a downloadable URL for this architecture.");
        }

        paths.EnsureDirectoriesExist();
        string fileName = DeriveFileNameFromUrl(url, $"{entry.Name}-{version}.zip");
        string downloadPath = Path.Combine(paths.DownloadsDirectory, $"scoop-{entry.Name}-{version}-{fileName}");

        var dl = await downloader.DownloadAsync(url, downloadPath, progress, cancellationToken);

        // Enforce SHA-256 verification before extraction (Scoop manifests declare exact SHA-256 hashes!).
        DefenderScanStatus defenderStatus = DefenderScanStatus.Skipped;
        bool motwCleared = false;
        if (supplyChainVerifier is not null)
        {
            var verify = await supplyChainVerifier.VerifyArchiveAsync(new SupplyChainVerificationRequest
            {
                DownloadedFilePath = dl.FilePath,
                AssetName = fileName,
                ComputedSha256Hex = dl.Sha256Hex,
                ExpectedSha256Hex = expectedSha256,
                RequireChecksum = request.RequireChecksumVerification || expectedSha256 is not null,
                RunDefenderScan = request.RunDefenderScan,
                ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
            }, progress, cancellationToken);

            if (!verify.Passed)
            {
                return new PackageOperationResult(false, entry.Name, PackageProviderKind.Scoop, version, verify.FailureReason ?? "Supply-chain verification failed.");
            }

            defenderStatus = verify.DefenderStatus;
            motwCleared = verify.MotwCleared;
        }
        else if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                 !string.Equals(expectedSha256, dl.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            return new PackageOperationResult(false, entry.Name, PackageProviderKind.Scoop, version, $"SHA-256 mismatch for Scoop package '{entry.Name}': expected {expectedSha256}, actual {dl.Sha256Hex}.");
        }

        var deployResult = await portableRuntime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = $"scoop-{entry.Name}",
            DisplayName = entry.Name,
            Version = version,
            ArchiveFilePath = dl.FilePath,
            Source = entry.Bucket,
            DownloadUrl = url,
            Sha256 = dl.Sha256Hex,
            Architecture = request.Architecture,
            Shims = request.Shims.Count > 0 ? request.Shims : shims,
            PersistPaths = request.PersistPaths.Count > 0 ? request.PersistPaths : persist,
            Shortcuts = request.Shortcuts.Count > 0 ? request.Shortcuts : shortcuts,
            DefenderScanStatus = defenderStatus,
            MotwCleared = motwCleared
        }, progress, cancellationToken);

        if (deployResult.Succeeded)
        {
            // Also record under canonical Scoop provider key for declarative hangar.toml matching.
            await repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
            {
                Id = PackageKey.Create(PackageProviderKind.Scoop, entry.Name, entry.Bucket),
                Provider = PackageProviderKind.Scoop,
                PackageId = entry.Name,
                DisplayName = entry.Name,
                Source = entry.Bucket,
                CurrentVersion = version,
                PinnedVersion = request.Version,
                Architecture = request.Architecture,
                InstallDir = paths.GetAppRoot($"scoop-{entry.Name}"),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, cancellationToken);
        }

        return deployResult with { PackageId = entry.Name, Provider = PackageProviderKind.Scoop };
    }

    public Task<PackageOperationResult> UpgradeAsync(
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return InstallAsync(new PackageInstallRequest
        {
            PackageId = request.PackageId,
            Source = request.Source,
            Version = request.TargetVersion,
            RunDefenderScan = request.RunDefenderScan,
            ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
        }, progress, cancellationToken);
    }

    public async Task<PackageOperationResult> UninstallAsync(
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = await portableRuntime.UninstallAsync(
            $"scoop-{request.PackageId}",
            request.Source ?? "main",
            request.PurgePersistData,
            cancellationToken);

        string scoopKey = PackageKey.Create(PackageProviderKind.Scoop, request.PackageId, request.Source ?? "main");
        await repository.DeleteInstalledPackageAsync(scoopKey, cancellationToken);

        return result with { PackageId = request.PackageId, Provider = PackageProviderKind.Scoop };
    }

    private static string DeriveFileNameFromUrl(string url, string fallback)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string leaf = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(leaf) && leaf.Contains('.', StringComparison.Ordinal))
            {
                return leaf;
            }
        }

        return fallback;
    }
}
