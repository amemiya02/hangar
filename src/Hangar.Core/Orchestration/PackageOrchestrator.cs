using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Orchestration;

/// <summary>
/// Unified package orchestration façade spanning WinGet (COM), Scoop (Native JSON/Git),
/// and Portable (GitHub/GitLab/Direct Archives) providers plus SQLite state snapshots.
/// </summary>
public sealed class PackageOrchestrator
{
    private readonly IReadOnlyDictionary<PackageProviderKind, IPackageProvider> _providers;
    private readonly HangarRepository _repository;

    public PackageOrchestrator(
        IEnumerable<IPackageProvider> providers,
        HangarRepository repository)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(p => p.Kind);
        _repository = repository;
    }

    public IPackageProvider GetProvider(PackageProviderKind kind) =>
        _providers.TryGetValue(kind, out var provider)
            ? provider
            : throw new InvalidOperationException($"Package provider '{kind}' is not registered.");

    public bool TryGetProvider(PackageProviderKind kind, out IPackageProvider? provider) =>
        _providers.TryGetValue(kind, out provider);

    public IReadOnlyCollection<IPackageProvider> Providers => _providers.Values.ToList();

    public async Task<IReadOnlyList<PackageSearchResult>> SearchAllAsync(
        string query,
        PackageProviderKind? providerFilter = null,
        int limitPerProvider = 15,
        CancellationToken cancellationToken = default)
    {
        var targets = providerFilter is { } filter
            ? (_providers.TryGetValue(filter, out var p) ? new[] { p } : [])
            : _providers.Values.ToArray();

        var tasks = targets.Select(async provider =>
        {
            try
            {
                if (!await provider.IsAvailableAsync(cancellationToken))
                {
                    return (IReadOnlyList<PackageSearchResult>)[];
                }

                return await provider.SearchAsync(query, limitPerProvider, cancellationToken);
            }
            catch
            {
                return (IReadOnlyList<PackageSearchResult>)[];
            }
        });

        var batches = await Task.WhenAll(tasks);
        return batches.SelectMany(b => b).ToList();
    }

    /// <summary>
    /// Enriches search results with installed/update badges by matching against tracked and live installed packages
    /// (including adopted portable directories matched by RepoUrl or sanitized app ID).
    /// </summary>
    public static IReadOnlyList<PackageSearchResult> EnrichSearchResultsWithInstalledState(
        IReadOnlyList<PackageSearchResult> searchResults,
        IReadOnlyCollection<InstalledPackageRecord> installedPackages)
    {
        if (searchResults.Count == 0 || installedPackages.Count == 0)
        {
            return searchResults;
        }

        var exactMap = new Dictionary<(PackageProviderKind Provider, string Id), InstalledPackageRecord>();
        var portableByRepo = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);
        var portableById = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in installedPackages)
        {
            exactMap[(pkg.Provider, pkg.PackageId.ToLowerInvariant())] = pkg;
            if (pkg.Provider == PackageProviderKind.Portable)
            {
                portableById[pkg.PackageId] = pkg;
                if (!string.IsNullOrWhiteSpace(pkg.RepoUrl))
                {
                    string? normRepo = Runtime.PortableAdoptionService.NormalizeRepositoryUrl(pkg.RepoUrl, out _);
                    if (!string.IsNullOrWhiteSpace(normRepo))
                    {
                        portableByRepo[normRepo] = pkg;
                    }

                    portableByRepo[pkg.RepoUrl.Trim().TrimEnd('/')] = pkg;
                }
            }
        }

        var enriched = new List<PackageSearchResult>(searchResults.Count);
        foreach (var item in searchResults)
        {
            InstalledPackageRecord? matched = null;
            exactMap.TryGetValue((item.Provider, item.PackageId.ToLowerInvariant()), out matched);

            if (matched is null && item.Provider == PackageProviderKind.Portable)
            {
                string? normSearchRepo = Runtime.PortableAdoptionService.NormalizeRepositoryUrl(item.PackageId, out _);
                if (!string.IsNullOrWhiteSpace(normSearchRepo))
                {
                    portableByRepo.TryGetValue(normSearchRepo, out matched);
                }

                if (matched is null)
                {
                    portableByRepo.TryGetValue(item.PackageId.Trim().TrimEnd('/'), out matched);
                }

                if (matched is null)
                {
                    int slash = item.PackageId.LastIndexOf('/');
                    string leaf = slash >= 0 ? item.PackageId[(slash + 1)..] : item.PackageId;
                    if (!string.IsNullOrWhiteSpace(leaf))
                    {
                        string sanitizedLeaf = PackageKey.SanitizePortableAppId(leaf);
                        if (portableById.TryGetValue(sanitizedLeaf, out var byLeaf) &&
                            (string.IsNullOrWhiteSpace(byLeaf.RepoUrl) ||
                             string.Equals(byLeaf.RepoUrl, normSearchRepo, StringComparison.OrdinalIgnoreCase)))
                        {
                            matched = byLeaf;
                        }
                    }
                }
            }

            if (matched is null)
            {
                enriched.Add(item);
                continue;
            }

            bool hasUpdate = !string.IsNullOrWhiteSpace(item.LatestVersion) &&
                             !string.Equals(item.LatestVersion, "direct", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(matched.CurrentVersion, "unknown", StringComparison.OrdinalIgnoreCase) &&
                             ReleaseVersionComparer.IsUpdate(matched.CurrentVersion, item.LatestVersion);

            enriched.Add(item with
            {
                IsInstalled = true,
                InstalledVersion = matched.CurrentVersion,
                HasUpdateAvailable = hasUpdate
            });
        }

        return enriched;
    }

    public async Task<IReadOnlyList<InstalledPackageRecord>> GetAllInstalledAsync(
        PackageProviderKind? providerFilter = null,
        CancellationToken cancellationToken = default)
    {
        var targets = providerFilter is { } filter
            ? (_providers.TryGetValue(filter, out var p) ? new[] { p } : [])
            : _providers.Values.ToArray();

        var tasks = targets.Select(async provider =>
        {
            try
            {
                if (!await provider.IsAvailableAsync(cancellationToken))
                {
                    return (IReadOnlyList<InstalledPackageRecord>)[];
                }

                return await provider.GetInstalledAsync(cancellationToken);
            }
            catch
            {
                return (IReadOnlyList<InstalledPackageRecord>)[];
            }
        });

        var batches = await Task.WhenAll(tasks);
        return batches
            .SelectMany(b => b)
            .OrderBy(p => p.Provider)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<PackageUpdateInfo>> CheckAllUpdatesAsync(
        PackageProviderKind? providerFilter = null,
        CancellationToken cancellationToken = default)
    {
        var targets = providerFilter is { } filter
            ? (_providers.TryGetValue(filter, out var p) ? new[] { p } : [])
            : _providers.Values.ToArray();

        var tasks = targets.Select(async provider =>
        {
            try
            {
                if (!await provider.IsAvailableAsync(cancellationToken))
                {
                    return (IReadOnlyList<PackageUpdateInfo>)[];
                }

                return await provider.CheckUpdatesAsync(cancellationToken);
            }
            catch
            {
                return (IReadOnlyList<PackageUpdateInfo>)[];
            }
        });

        var batches = await Task.WhenAll(tasks);
        return batches
            .SelectMany(b => b)
            .OrderBy(u => u.Provider)
            .ThenBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MachineStateSnapshot> CaptureMachineStateSnapshotAsync(
        bool includeLiveExternalProviders = true,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);

        // Start with Hangar's SQLite state (contains pinned versions, portable configs, custom args).
        var dbPackages = await _repository.GetInstalledPackagesAsync(cancellationToken: cancellationToken);
        foreach (var pkg in dbPackages)
        {
            merged[pkg.Id] = pkg;
        }

        if (includeLiveExternalProviders)
        {
            var live = await GetAllInstalledAsync(cancellationToken: cancellationToken);
            foreach (var pkg in live)
            {
                merged[pkg.Id] = pkg;
            }
        }

        var shimsByPkg = new Dictionary<string, IReadOnlyList<ShimRegistrationRecord>>(StringComparer.OrdinalIgnoreCase);
        var persistByPkg = new Dictionary<string, IReadOnlyList<PersistMappingRecord>>(StringComparer.OrdinalIgnoreCase);
        var shortcutsByPkg = new Dictionary<string, IReadOnlyList<ShortcutRegistrationRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in merged.Values.Where(p => p.Provider == PackageProviderKind.Portable))
        {
            shimsByPkg[pkg.Id] = await _repository.GetShimsAsync(pkg.Id, cancellationToken);
            persistByPkg[pkg.Id] = await _repository.GetPersistMappingsAsync(pkg.Id, cancellationToken);
            shortcutsByPkg[pkg.Id] = await _repository.GetShortcutsAsync(pkg.Id, cancellationToken);
        }

        return new MachineStateSnapshot(
            merged.Values.ToList(),
            shimsByPkg,
            persistByPkg,
            shortcutsByPkg);
    }

    public async Task<HangarManifest> ExportManifestAsync(
        bool includeLiveExternalProviders = true,
        HangarManifestSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await CaptureMachineStateSnapshotAsync(includeLiveExternalProviders, cancellationToken);
        return MachineStateDiffEngine.ExportFromSnapshot(snapshot, settings);
    }

    public Task<PackageOperationResult> InstallAsync(
        PackageProviderKind provider,
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        GetProvider(provider).InstallAsync(request, progress, cancellationToken);

    public Task<PackageOperationResult> UpgradeAsync(
        PackageProviderKind provider,
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        GetProvider(provider).UpgradeAsync(request, progress, cancellationToken);

    public Task<PackageOperationResult> UninstallAsync(
        PackageProviderKind provider,
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        GetProvider(provider).UninstallAsync(request, progress, cancellationToken);
}
