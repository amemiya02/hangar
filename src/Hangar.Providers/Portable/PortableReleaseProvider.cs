using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Providers.Portable;

/// <summary>
/// First-class Portable Software Provider for arbitrary GitHub Releases, GitLab Releases,
/// and direct archive URLs with heuristic asset scoring, saved regex/glob match overrides,
/// ETag-cached update checks, supply-chain verification, and atomic portable runtime deployment.
/// </summary>
public sealed class PortableReleaseProvider(
    HangarPaths paths,
    HangarRepository repository,
    GitHubReleaseClient gitHubClient,
    GitLabReleaseClient gitLabClient,
    HeuristicAssetScorer assetScorer,
    ResumableDownloader downloader,
    PortableRuntimeService portableRuntime,
    ISupplyChainVerifier? supplyChainVerifier = null) : IPortableReleaseProvider
{
    public PackageProviderKind Kind => PackageProviderKind.Portable;
    public string Name => "Portable (GitHub / GitLab / Direct Archives)";

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public async Task<IReadOnlyList<PackageSearchResult>> SearchAsync(
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        string trimmed = query.Trim();

        if (IsGitLab(trimmed) &&
            (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            var release = await gitLabClient.GetLatestReleaseAsync(trimmed, cancellationToken);
            string appId = DeriveAppId(trimmed, trimmed);
            return
            [
                new PackageSearchResult(
                    Provider: PackageProviderKind.Portable,
                    PackageId: trimmed,
                    DisplayName: appId,
                    Source: "gitlab",
                    LatestVersion: release.Version,
                    Description: release.Name,
                    HomepageUrl: release.HtmlUrl ?? trimmed)
            ];
        }

        if (IsDirectArchiveUrl(trimmed))
        {
            string appId = DeriveAppId(trimmed, trimmed);
            return
            [
                new PackageSearchResult(
                    Provider: PackageProviderKind.Portable,
                    PackageId: trimmed,
                    DisplayName: appId,
                    Source: "direct",
                    LatestVersion: "direct",
                    Description: trimmed,
                    HomepageUrl: trimmed)
            ];
        }

        return await gitHubClient.SearchRepositoriesAsync(trimmed, limit, cancellationToken);
    }

    public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(
        CancellationToken cancellationToken = default) =>
        repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken);

    public async Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default)
    {
        if (IsGitLab(repositoryOrUrl))
        {
            return await gitLabClient.GetLatestReleaseAsync(repositoryOrUrl, cancellationToken);
        }

        return await gitHubClient.GetLatestReleaseAsync(repositoryOrUrl, includePrerelease, cancellationToken);
    }

    public async Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        CancellationToken cancellationToken = default)
    {
        if (IsGitLab(repositoryOrUrl))
        {
            return await gitLabClient.GetReleaseByTagAsync(repositoryOrUrl, tag, cancellationToken);
        }

        return await gitHubClient.GetReleaseByTagAsync(repositoryOrUrl, tag, cancellationToken);
    }

    public async Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(
        CancellationToken cancellationToken = default)
    {
        var installed = await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken);
        var updates = new List<PackageUpdateInfo>();

        foreach (var pkg in installed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(pkg.RepoUrl) ||
                string.Equals(pkg.Source, "direct", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var latest = await GetLatestReleaseAsync(pkg.RepoUrl, includePrerelease: false, cancellationToken);
                if (!MachineStateDiffEngine.VersionsEqual(pkg.CurrentVersion, latest.Version))
                {
                    updates.Add(new PackageUpdateInfo(
                        Provider: PackageProviderKind.Portable,
                        PackageId: pkg.PackageId,
                        DisplayName: pkg.DisplayName,
                        Source: pkg.Source,
                        InstalledVersion: pkg.CurrentVersion,
                        AvailableVersion: latest.Version,
                        IsPinned: !string.IsNullOrWhiteSpace(pkg.PinnedVersion),
                        ReleaseNotesUrl: latest.HtmlUrl));
                }
            }
            catch
            {
                // Keep checking remaining repositories if one repo fails or is temporarily unreachable.
            }
        }

        return updates.OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<PackageOperationResult> InstallAsync(
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        paths.EnsureDirectoriesExist();

        string repoOrUrl = !string.IsNullOrWhiteSpace(request.RepoUrl) ? request.RepoUrl : request.PackageId;
        string source = ResolveSource(request.Source, repoOrUrl);
        string appId = DeriveAppId(request.PackageId, repoOrUrl);

        if (string.Equals(source, "direct", StringComparison.OrdinalIgnoreCase))
        {
            return await InstallDirectUrlAsync(request, appId, repoOrUrl, progress, cancellationToken);
        }

        progress?.Report(new OperationProgress("resolve", $"Fetching release metadata for {repoOrUrl}..."));
        ReleaseDescriptor release = string.IsNullOrWhiteSpace(request.Version)
            ? await GetLatestReleaseAsync(repoOrUrl, includePrerelease: false, cancellationToken)
            : await TryGetReleaseByTagOrPrefixAsync(repoOrUrl, request.Version, cancellationToken);

        var best = assetScorer.SelectBestAsset(
            release.Assets,
            request.Architecture,
            request.AssetMatchRule,
            request.AssetMatchMode);

        if (best is null)
        {
            return new PackageOperationResult(
                Succeeded: false,
                PackageId: appId,
                Provider: PackageProviderKind.Portable,
                Version: release.Version,
                Message: $"No compatible Windows portable asset found in release {release.TagName} ({release.Assets.Count} assets evaluated).");
        }

        progress?.Report(new OperationProgress("select", $"Selected asset '{best.Asset.Name}' (score {best.Score})"));

        string downloadPath = Path.Combine(paths.DownloadsDirectory, $"{appId}-{HangarPaths.SanitizeVersionSegment(release.Version)}-{best.Asset.Name}");
        var dl = await downloader.DownloadAsync(best.Asset.DownloadUrl, downloadPath, progress, cancellationToken);

        // Extract inline GitHub asset digest if present ("sha256:<hex>").
        string? inlineDigestSha256 = ExtractSha256Digest(best.Asset.Digest);

        // Supply-Chain Verification Pipeline: checksum auto-discovery & SHA-256 verification + optional Defender scan.
        DefenderScanStatus defenderStatus = DefenderScanStatus.Skipped;
        bool motwCleared = false;
        if (supplyChainVerifier is not null)
        {
            var verify = await supplyChainVerifier.VerifyArchiveAsync(new SupplyChainVerificationRequest
            {
                DownloadedFilePath = dl.FilePath,
                AssetName = best.Asset.Name,
                ComputedSha256Hex = dl.Sha256Hex,
                ExpectedSha256Hex = inlineDigestSha256,
                SiblingReleaseAssets = release.Assets,
                RequireChecksum = request.RequireChecksumVerification,
                RunDefenderScan = request.RunDefenderScan,
                ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
            }, progress, cancellationToken);

            if (!verify.Passed)
            {
                return new PackageOperationResult(
                    Succeeded: false,
                    PackageId: appId,
                    Provider: PackageProviderKind.Portable,
                    Version: release.Version,
                    Message: verify.FailureReason ?? "Supply-chain verification aborted installation.");
            }

            defenderStatus = verify.DefenderStatus;
            motwCleared = verify.MotwCleared;
        }

        // Deploy via PortableRuntimeService.
        var deployResult = await portableRuntime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = appId,
            DisplayName = request.PackageId,
            Version = release.Version,
            ArchiveFilePath = dl.FilePath,
            Source = source,
            RepoUrl = repoOrUrl,
            AssetName = best.Asset.Name,
            DownloadUrl = best.Asset.DownloadUrl,
            Sha256 = dl.Sha256Hex,
            PinnedVersion = request.Version,
            AssetMatchRule = request.AssetMatchRule,
            AssetMatchMode = request.AssetMatchMode,
            StripRootOverride = request.StripRoot,
            Architecture = request.Architecture,
            Shims = request.Shims,
            PersistPaths = request.PersistPaths,
            Shortcuts = request.Shortcuts,
            DefenderScanStatus = defenderStatus,
            MotwCleared = motwCleared
        }, progress, cancellationToken);

        // Post-extraction Authenticode WinVerifyTrust inspection & confirmed MOTW clearing.
        if (deployResult.Succeeded && supplyChainVerifier is not null)
        {
            string canonicalId = PackageKey.Create(PackageProviderKind.Portable, appId, source);
            var deployedPkg = await repository.GetInstalledPackageAsync(canonicalId, cancellationToken);
            string inspectedDir = PortableRuntimeService.IsExternalInPlaceInstall(deployedPkg)
                ? deployedPkg!.InstallDir!
                : paths.GetAppVersionDir(appId, release.Version);

            var binInfo = supplyChainVerifier.InspectExtractedBinaries(inspectedDir);
            bool cleared = supplyChainVerifier.ClearMotwIfConfirmed(inspectedDir, request.ConfirmedMotwRemoval);

            await repository.RecordVersionAsync(new PackageVersionRecord
            {
                InstalledPackageId = canonicalId,
                Version = release.Version,
                InstallPath = inspectedDir,
                AssetName = best.Asset.Name,
                DownloadUrl = best.Asset.DownloadUrl,
                Sha256 = dl.Sha256Hex,
                AuthenticodeStatus = binInfo.Status,
                AuthenticodePublisher = binInfo.PublisherName,
                DefenderScanStatus = defenderStatus,
                MotwCleared = cleared || motwCleared,
                IsActive = !deployResult.DeferredSwap,
                Retained = true
            }, markAsActive: !deployResult.DeferredSwap, cancellationToken);
        }

        return deployResult;
    }

    public async Task<PackageOperationResult> UpgradeAsync(
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string sanitizedId = PackageKey.SanitizePortableAppId(request.PackageId);
        var installed = (await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
            .FirstOrDefault(p =>
                string.Equals(p.PackageId, sanitizedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.PackageId, request.PackageId, StringComparison.OrdinalIgnoreCase));

        if (installed is null || string.IsNullOrWhiteSpace(installed.RepoUrl))
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.Portable, Message: $"Installed portable app '{request.PackageId}' with repository URL not found.");
        }

        var existingShims = (await repository.GetShimsAsync(installed.Id, cancellationToken))
            .Select(s => new ShimDefinition(s.ShimName, s.TargetRelativePath, s.DefaultArgs, s.Subsystem))
            .ToList();
        var existingPersist = (await repository.GetPersistMappingsAsync(installed.Id, cancellationToken))
            .Select(p => p.RelativePath)
            .ToList();
        var existingShortcuts = (await repository.GetShortcutsAsync(installed.Id, cancellationToken))
            .Select(sc => new ShortcutDefinition(sc.ShortcutName, sc.TargetRelativePath, sc.Arguments, sc.IconRelativePath))
            .ToList();

        return await InstallAsync(new PackageInstallRequest
        {
            PackageId = installed.PackageId,
            Source = installed.Source,
            RepoUrl = installed.RepoUrl,
            Version = request.TargetVersion,
            Architecture = installed.Architecture,
            AssetMatchRule = installed.AssetMatchRule,
            AssetMatchMode = installed.AssetMatchMode,
            StripRoot = installed.StripRoot,
            Shims = existingShims,
            PersistPaths = existingPersist,
            Shortcuts = existingShortcuts,
            RunDefenderScan = request.RunDefenderScan,
            ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
        }, progress, cancellationToken);
    }

    public Task<PackageOperationResult> RollbackAsync(
        string appId,
        string targetVersion,
        CancellationToken cancellationToken = default) =>
        portableRuntime.RollbackAsync(appId, targetVersion, cancellationToken: cancellationToken);

    public Task<PackageOperationResult> UninstallAsync(
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        portableRuntime.UninstallAsync(
            request.PackageId,
            request.Source ?? "github",
            request.PurgePersistData,
            cancellationToken);

    private async Task<PackageOperationResult> InstallDirectUrlAsync(
        PackageInstallRequest request,
        string appId,
        string url,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string version = string.IsNullOrWhiteSpace(request.Version) ? "direct" : request.Version;
        string fileName = Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? Path.GetFileName(uri.AbsolutePath)
            : $"{appId}.zip";
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = $"{appId}.zip";
        }

        string downloadPath = Path.Combine(paths.DownloadsDirectory, $"{appId}-{HangarPaths.SanitizeVersionSegment(version)}-{fileName}");
        var dl = await downloader.DownloadAsync(url, downloadPath, progress, cancellationToken);

        DefenderScanStatus defenderStatus = DefenderScanStatus.Skipped;
        bool motwCleared = false;
        if (supplyChainVerifier is not null)
        {
            var verify = await supplyChainVerifier.VerifyArchiveAsync(new SupplyChainVerificationRequest
            {
                DownloadedFilePath = dl.FilePath,
                AssetName = fileName,
                ComputedSha256Hex = dl.Sha256Hex,
                RequireChecksum = request.RequireChecksumVerification,
                RunDefenderScan = request.RunDefenderScan,
                ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
            }, progress, cancellationToken);

            if (!verify.Passed)
            {
                return new PackageOperationResult(false, appId, PackageProviderKind.Portable, version, verify.FailureReason);
            }

            defenderStatus = verify.DefenderStatus;
            motwCleared = verify.MotwCleared;
        }

        return await portableRuntime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = appId,
            DisplayName = request.PackageId,
            Version = version,
            ArchiveFilePath = dl.FilePath,
            Source = "direct",
            RepoUrl = url,
            AssetName = fileName,
            DownloadUrl = url,
            Sha256 = dl.Sha256Hex,
            PinnedVersion = request.Version,
            StripRootOverride = request.StripRoot,
            Architecture = request.Architecture,
            Shims = request.Shims,
            PersistPaths = request.PersistPaths,
            Shortcuts = request.Shortcuts,
            DefenderScanStatus = defenderStatus,
            MotwCleared = motwCleared
        }, progress, cancellationToken);
    }

    private async Task<ReleaseDescriptor> TryGetReleaseByTagOrPrefixAsync(
        string repoOrUrl,
        string version,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GetReleaseByTagAsync(repoOrUrl, version, cancellationToken);
        }
        catch (HttpRequestException) when (!version.StartsWith('v'))
        {
            return await GetReleaseByTagAsync(repoOrUrl, "v" + version, cancellationToken);
        }
    }

    private static bool IsGitLab(string repoOrUrl) =>
        repoOrUrl.Contains("gitlab", StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectArchiveUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        string path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        return path.EndsWith(".zip", StringComparison.Ordinal) ||
               path.EndsWith(".7z", StringComparison.Ordinal) ||
               path.EndsWith(".tar.gz", StringComparison.Ordinal) ||
               path.EndsWith(".tgz", StringComparison.Ordinal) ||
               path.EndsWith(".tar.xz", StringComparison.Ordinal) ||
               path.EndsWith(".exe", StringComparison.Ordinal);
    }

    private static string ResolveSource(string? explicitSource, string repoOrUrl)
    {
        if (!string.IsNullOrWhiteSpace(explicitSource))
        {
            return explicitSource.Trim().ToLowerInvariant();
        }

        if (IsGitLab(repoOrUrl))
        {
            return "gitlab";
        }

        if (repoOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            repoOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (repoOrUrl.Contains("github.com/", StringComparison.OrdinalIgnoreCase) &&
                !repoOrUrl.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase))
            {
                return "github";
            }

            return "direct";
        }

        return "github";
    }

    private static string DeriveAppId(string packageId, string repoOrUrl)
    {
        if (!packageId.Contains("://", StringComparison.Ordinal))
        {
            string cleaned = packageId.TrimEnd('/');
            int slash = cleaned.LastIndexOf('/');
            string leaf = slash >= 0 ? cleaned[(slash + 1)..] : cleaned;
            return PackageKey.SanitizePortableAppId(leaf);
        }

        string absPath = new Uri(repoOrUrl, UriKind.Absolute).AbsolutePath.TrimEnd('/');
        string fallback = Path.GetFileNameWithoutExtension(absPath);
        return PackageKey.SanitizePortableAppId(string.IsNullOrWhiteSpace(fallback) ? "portable-app" : fallback);
    }

    private static string? ExtractSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        return digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? digest[prefix.Length..].Trim().ToLowerInvariant()
            : null;
    }
}
