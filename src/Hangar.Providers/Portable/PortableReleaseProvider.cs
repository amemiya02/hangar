using System.Globalization;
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
    private const int MaxConcurrentUpdateChecks = 6;

    /// <summary>How long one repository may take during an update check before it is skipped.</summary>
    public TimeSpan UpdateCheckTimeout { get; init; } = TimeSpan.FromSeconds(30);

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

        if (PortableSourceResolver.Resolve(trimmed) == PortableSourceResolver.GitLab &&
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

        if (PortableSourceResolver.IsDirectArchiveUrl(trimmed))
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

    public Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default) =>
        GetLatestReleaseAsync(repositoryOrUrl, source: null, includePrerelease, cancellationToken);

    public async Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        string? source,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default)
    {
        if (IsHostedOnGitLab(repositoryOrUrl, source))
        {
            return await gitLabClient.GetLatestReleaseAsync(repositoryOrUrl, cancellationToken);
        }

        return await gitHubClient.GetLatestReleaseAsync(repositoryOrUrl, includePrerelease, cancellationToken);
    }

    public Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        CancellationToken cancellationToken = default) =>
        GetReleaseByTagAsync(repositoryOrUrl, tag, source: null, cancellationToken);

    public async Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        string? source,
        CancellationToken cancellationToken = default)
    {
        if (IsHostedOnGitLab(repositoryOrUrl, source))
        {
            return await gitLabClient.GetReleaseByTagAsync(repositoryOrUrl, tag, cancellationToken);
        }

        return await gitHubClient.GetReleaseByTagAsync(repositoryOrUrl, tag, cancellationToken);
    }

    public async Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(
        CancellationToken cancellationToken = default) =>
        (await CheckUpdatesDetailedAsync(cancellationToken)).Updates;

    public async Task<ProviderUpdateCheck> CheckUpdatesDetailedAsync(CancellationToken cancellationToken = default)
    {
        var installed = await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken);
        var tracked = installed
            .Where(pkg => !string.IsNullOrWhiteSpace(pkg.RepoUrl) &&
                          !string.Equals(pkg.Source, PortableSourceResolver.Direct, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var updates = new PackageUpdateInfo?[tracked.Count];
        var failures = new ProviderFailure?[tracked.Count];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, tracked.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentUpdateChecks, CancellationToken = cancellationToken },
            async (index, ct) =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(UpdateCheckTimeout);
                try
                {
                    updates[index] = await FindUpdateAsync(tracked[index], timeout.Token);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Keep checking remaining repositories if one repo fails, times out or is temporarily unreachable.
                    string reason = timeout.IsCancellationRequested
                        ? $"no answer within {UpdateCheckTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s"
                        : ex.Message;
                    failures[index] = new ProviderFailure(Kind, $"{tracked[index].RepoUrl}: {reason}", tracked[index].PackageId);
                }
            });

        return new ProviderUpdateCheck(
            updates.OfType<PackageUpdateInfo>().OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
            failures.OfType<ProviderFailure>().ToList());
    }

    private async Task<PackageUpdateInfo?> FindUpdateAsync(InstalledPackageRecord pkg, CancellationToken cancellationToken)
    {
        var latest = await GetLatestReleaseAsync(pkg.RepoUrl!, pkg.Source, includePrerelease: false, cancellationToken);
        return ReleaseVersionComparer.IsUpdate(pkg.CurrentVersion, latest.Version)
            ? new PackageUpdateInfo(
                Provider: PackageProviderKind.Portable,
                PackageId: pkg.PackageId,
                DisplayName: pkg.DisplayName,
                Source: pkg.Source,
                InstalledVersion: pkg.CurrentVersion,
                AvailableVersion: latest.Version,
                IsPinned: !string.IsNullOrWhiteSpace(pkg.PinnedVersion),
                ReleaseNotesUrl: latest.HtmlUrl)
            : null;
    }

    public async Task<PackageOperationResult> InstallAsync(
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        paths.EnsureDirectoriesExist();

        string repoOrUrl = !string.IsNullOrWhiteSpace(request.RepoUrl) ? request.RepoUrl : request.PackageId;
        string source = PortableSourceResolver.Resolve(repoOrUrl, request.Source);
        string appId = DeriveAppId(request.PackageId, repoOrUrl);

        if (await FindIdentityConflictAsync(request, appId, repoOrUrl, source, cancellationToken) is { } conflict)
        {
            return conflict;
        }

        if (source == PortableSourceResolver.Direct)
        {
            return await InstallDirectUrlAsync(request, appId, repoOrUrl, progress, cancellationToken);
        }

        progress?.Report(new OperationProgress("resolve", $"Fetching release metadata for {repoOrUrl}..."));
        ReleaseDescriptor release = string.IsNullOrWhiteSpace(request.Version)
            ? await GetLatestReleaseAsync(repoOrUrl, source, includePrerelease: false, cancellationToken)
            : await TryGetReleaseByTagOrPrefixAsync(repoOrUrl, request.Version, source, cancellationToken);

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
                Message: $"No compatible Windows portable asset found in release {release.TagName} ({release.Assets.Count} assets evaluated).",
                IsPermanentFailure: true);
        }

        progress?.Report(new OperationProgress("select", $"Selected asset '{best.Asset.Name}' (score {best.Score})"));

        // A GitLab link title is free text; the URL then holds the real file name with its archive extension.
        string? urlFileName = PortableSourceResolver.GetUrlFileName(best.Asset.DownloadUrl);
        string fileName = !PortableSourceResolver.HasPortableExtension(best.Asset.Name) && PortableSourceResolver.HasPortableExtension(urlFileName)
            ? urlFileName!
            : best.Asset.Name;

        string downloadPath = paths.GetDownloadPath($"{appId}-{HangarPaths.SanitizeVersionSegment(release.Version)}-{fileName}");
        var dl = await downloader.DownloadAsync(best.Asset.DownloadUrl, downloadPath, progress, cancellationToken);

        // Extract inline GitHub asset digest if present ("sha256:<hex>").
        string? inlineDigestSha256 = ExtractSha256Digest(best.Asset.Digest);

        // Supply-Chain Verification Pipeline: checksum auto-discovery & SHA-256 verification + optional Defender scan.
        DefenderScanStatus defenderStatus = DefenderScanStatus.Skipped;
        bool motwCleared = false;
        if (supplyChainVerifier is not null)
        {
            var verification = new SupplyChainVerificationRequest
            {
                DownloadedFilePath = dl.FilePath,
                AssetName = best.Asset.Name,
                ComputedSha256Hex = dl.Sha256Hex,
                ExpectedSha256Hex = inlineDigestSha256,
                SiblingReleaseAssets = release.Assets,
                RequireChecksum = request.RequireChecksumVerification,
                RunDefenderScan = request.RunDefenderScan,
                ConfirmedMotwRemoval = request.ConfirmedMotwRemoval
            };

            // Checksum files usually list the real file name, but may list the link title: find out which one applies.
            if (inlineDigestSha256 is null && urlFileName is not null &&
                !string.Equals(urlFileName, best.Asset.Name, StringComparison.OrdinalIgnoreCase))
            {
                var byTitle = await supplyChainVerifier.VerifyArchiveAsync(
                    verification with { RequireChecksum = false, RunDefenderScan = false, ConfirmedMotwRemoval = false },
                    progress,
                    cancellationToken);
                if (byTitle.ExpectedSha256 is null)
                {
                    verification = verification with { AssetName = urlFileName };
                }
            }

            var verify = await supplyChainVerifier.VerifyArchiveAsync(verification, progress, cancellationToken);

            if (!verify.Passed)
            {
                return new PackageOperationResult(
                    Succeeded: false,
                    PackageId: appId,
                    Provider: PackageProviderKind.Portable,
                    Version: release.Version,
                    Message: verify.FailureReason ?? "Supply-chain verification aborted installation.",
                    IsPermanentFailure: true);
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
            ReplacePersistPaths = request.ReplacePersistPaths,
            Shortcuts = request.Shortcuts,
            DefenderScanStatus = defenderStatus,
            MotwCleared = motwCleared,
            ForceCloseLockingProcesses = request.ForceCloseLockingProcesses,
            DeferSwapIfLocked = request.DeferSwapIfLocked
        }, progress, cancellationToken);

        // Post-extraction Authenticode WinVerifyTrust inspection & confirmed MOTW clearing.
        if (deployResult.Succeeded && supplyChainVerifier is not null)
        {
            // The files are in place: record them even if the caller cancels now. The runtime recorded where it put them.
            string canonicalId = PackageKey.Create(PackageProviderKind.Portable, appId, source);
            var deployed = (await repository.GetVersionHistoryAsync(canonicalId, CancellationToken.None))
                .First(v => v.Version == release.Version);

            var binInfo = supplyChainVerifier.InspectExtractedBinaries(deployed.InstallPath);
            bool cleared = supplyChainVerifier.ClearMotwIfConfirmed(deployed.InstallPath, request.ConfirmedMotwRemoval);

            await repository.RecordVersionAsync(
                deployed with
                {
                    AuthenticodeStatus = binInfo.Status,
                    AuthenticodePublisher = binInfo.PublisherName,
                    MotwCleared = cleared || motwCleared
                },
                markAsActive: !deployResult.DeferredSwap,
                CancellationToken.None);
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
            .Where(p =>
                string.Equals(p.PackageId, sanitizedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.PackageId, request.PackageId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => !string.IsNullOrWhiteSpace(p.RepoUrl))
            .ThenByDescending(p => string.Equals(p.Source, request.Source, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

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
            RequireChecksumVerification = request.RequireChecksumVerification,
            ConfirmedMotwRemoval = request.ConfirmedMotwRemoval,
            ForceCloseLockingProcesses = request.ForceCloseLockingProcesses,
            DeferSwapIfLocked = request.DeferSwapIfLocked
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

        string downloadPath = paths.GetDownloadPath($"{appId}-{HangarPaths.SanitizeVersionSegment(version)}-{fileName}");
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
                return new PackageOperationResult(false, appId, PackageProviderKind.Portable, version, verify.FailureReason, IsPermanentFailure: true);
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
            ReplacePersistPaths = request.ReplacePersistPaths,
            Shortcuts = request.Shortcuts,
            DefenderScanStatus = defenderStatus,
            MotwCleared = motwCleared,
            ForceCloseLockingProcesses = request.ForceCloseLockingProcesses,
            DeferSwapIfLocked = request.DeferSwapIfLocked
        }, progress, cancellationToken);
    }

    private async Task<ReleaseDescriptor> TryGetReleaseByTagOrPrefixAsync(
        string repoOrUrl,
        string version,
        string source,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GetReleaseByTagAsync(repoOrUrl, version, source, cancellationToken);
        }
        catch (HttpRequestException) when (!version.StartsWith('v'))
        {
            return await GetReleaseByTagAsync(repoOrUrl, "v" + version, source, cancellationToken);
        }
    }

    /// <summary>Sources other than github and gitlab (older or hand-written records) are decided by the address.</summary>
    private static bool IsHostedOnGitLab(string repoOrUrl, string? source)
    {
        string resolved = PortableSourceResolver.Resolve(repoOrUrl, source);
        if (resolved is not (PortableSourceResolver.GitHub or PortableSourceResolver.GitLab))
        {
            resolved = PortableSourceResolver.Resolve(repoOrUrl);
        }

        return resolved == PortableSourceResolver.GitLab;
    }

    /// <summary>
    /// An app id that Hangar derived from a repository must not take over an app installed from another one: they would share
    /// files, shims and persisted data. An id the user chose may, which is how an app is moved to a fork.
    /// </summary>
    private async Task<PackageOperationResult?> FindIdentityConflictAsync(
        PackageInstallRequest request,
        string appId,
        string repoOrUrl,
        string source,
        CancellationToken cancellationToken)
    {
        string requested = GetRepositoryIdentity(repoOrUrl, source);
        if (!request.PackageId.Contains('/', StringComparison.Ordinal) || GetRepositoryIdentity(request.PackageId, source) != requested)
        {
            return null;
        }

        var installed = (await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken))
            .Where(p => string.Equals(p.PackageId, appId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.RepoUrl))
            .ToList();
        var conflicting = installed.FirstOrDefault();
        return conflicting is null || installed.Exists(p => GetRepositoryIdentity(p.RepoUrl!, p.Source) == requested)
            ? null
            : new PackageOperationResult(
                Succeeded: false,
                PackageId: appId,
                Provider: PackageProviderKind.Portable,
                Message: $"'{appId}' is already installed from {conflicting.RepoUrl} ({conflicting.Source}). " +
                         $"Install this one next to it with `hangar install <another-id> --repo {repoOrUrl}`, " +
                         $"or replace the installed app with `hangar install {appId} --repo {repoOrUrl}`.",
                IsPermanentFailure: true);
    }

    /// <summary>
    /// The same value for every spelling of a repository. Direct downloads are identified by their host, or by their
    /// repository on GitHub, because the rest of the URL usually changes with every version.
    /// </summary>
    private static string GetRepositoryIdentity(string repoOrUrl, string source)
    {
        string normalizedSource = source.Trim().ToLowerInvariant();
        string address = repoOrUrl.Trim();
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        address = (scheme >= 0 ? address[(scheme + 3)..] : address).Split('?', '#')[0].TrimEnd('/').ToLowerInvariant();
        address = address.StartsWith("www.", StringComparison.Ordinal) ? address[4..] : address;
        address = address.Split("/-/")[0];

        string[] segments = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (scheme < 0 && segments[0] is not ("github.com" or "gitlab.com"))
        {
            segments = [normalizedSource == PortableSourceResolver.GitLab ? "gitlab.com" : "github.com", .. segments];
        }

        if (segments[0] == "github.com")
        {
            segments = segments[..Math.Min(segments.Length, 3)];
        }
        else if (normalizedSource == PortableSourceResolver.Direct)
        {
            segments = segments[..1];
        }

        string path = string.Join('/', segments);
        return $"{normalizedSource}:{(path.EndsWith(".git", StringComparison.Ordinal) ? path[..^4] : path)}";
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
