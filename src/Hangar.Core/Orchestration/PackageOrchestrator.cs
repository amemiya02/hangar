using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;

namespace Hangar.Core.Orchestration;

/// <param name="Failures">Providers or packages that could not be read; <paramref name="Items"/> is incomplete when there are any.</param>
public sealed record ProviderResults<T>(IReadOnlyList<T> Items, IReadOnlyList<ProviderFailure> Failures)
{
    /// <summary>The failed providers that could not be reached at all, for example WinGet on a machine without it.</summary>
    public IReadOnlyList<PackageProviderKind> UnavailableProviders { get; init; } = [];
}

/// <param name="Failures">Providers that were not read although the export did not depend on them.</param>
/// <param name="LocalOnlyPackages">Portable apps left out because no repository or URL is known for them.</param>
public sealed record ManifestExport(
    HangarManifest Manifest,
    IReadOnlyList<ProviderFailure> Failures,
    IReadOnlyList<InstalledPackageRecord> LocalOnlyPackages);

/// <summary>Inner exception when the machine state could not be read completely; says which providers failed.</summary>
public sealed class IncompleteInventoryException(IReadOnlyList<ProviderFailure> failures)
    : Exception("Not every package provider could be read.")
{
    public IReadOnlyList<ProviderFailure> Failures { get; } = failures;
}

/// <summary>
/// Unified package orchestration façade spanning WinGet (COM), Scoop (Native JSON/Git),
/// and Portable (GitHub/GitLab/Direct Archives) providers plus SQLite state snapshots.
/// Providers run on the thread pool: their COM, file and SQLite loops would otherwise block the caller's UI thread.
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
        CancellationToken cancellationToken = default) =>
        (await SearchAllDetailedAsync(query, providerFilter, limitPerProvider, cancellationToken)).Items;

    public Task<ProviderResults<PackageSearchResult>> SearchAllDetailedAsync(
        string query,
        PackageProviderKind? providerFilter = null,
        int limitPerProvider = 15,
        CancellationToken cancellationToken = default) =>
        QueryProvidersAsync(
            providerFilter,
            async provider => new ProviderResults<PackageSearchResult>(
                await provider.SearchAsync(query, limitPerProvider, cancellationToken),
                []),
            cancellationToken);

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

    /// <summary>
    /// An adopted portable app is updated inside the user's own folder, so its recorded versions have that folder as install path.
    /// </summary>
    public static bool IsAdopted(InstalledPackageRecord package, IReadOnlyList<PackageVersionRecord> history)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(history);
        if (package.Provider != PackageProviderKind.Portable || string.IsNullOrWhiteSpace(package.InstallDir))
        {
            return false;
        }

        var recorded = history.FirstOrDefault(v => v.IsActive) ?? (history.Count > 0 ? history[0] : null);
        return recorded is null
            ? Runtime.PortableRuntimeService.IsExternalInPlaceInstall(package)
            : string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(recorded.InstallPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(package.InstallDir)),
                StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<InstalledPackageRecord>> GetAllInstalledAsync(
        PackageProviderKind? providerFilter = null,
        CancellationToken cancellationToken = default) =>
        (await GetAllInstalledDetailedAsync(providerFilter, cancellationToken)).Items;

    public async Task<ProviderResults<InstalledPackageRecord>> GetAllInstalledDetailedAsync(
        PackageProviderKind? providerFilter = null,
        CancellationToken cancellationToken = default)
    {
        var results = await QueryProvidersAsync(
            providerFilter,
            async provider => new ProviderResults<InstalledPackageRecord>(await provider.GetInstalledAsync(cancellationToken), []),
            cancellationToken);
        return results with
        {
            Items = results.Items
                .OrderBy(p => p.Provider)
                .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    public async Task<IReadOnlyList<PackageUpdateInfo>> CheckAllUpdatesAsync(
        PackageProviderKind? providerFilter = null,
        CancellationToken cancellationToken = default) =>
        (await CheckAllUpdatesDetailedAsync(providerFilter, cancellationToken)).Items;

    /// <summary>An empty list means "up to date" only when there are no failures.</summary>
    public async Task<ProviderResults<PackageUpdateInfo>> CheckAllUpdatesDetailedAsync(
        PackageProviderKind? providerFilter = null,
        CancellationToken cancellationToken = default)
    {
        var results = await QueryProvidersAsync(
            providerFilter,
            async provider =>
            {
                var check = await provider.CheckUpdatesDetailedAsync(cancellationToken);
                return new ProviderResults<PackageUpdateInfo>(check.Updates, check.Failures);
            },
            cancellationToken);
        return results with
        {
            Items = results.Items
                .OrderBy(u => u.Provider)
                .ThenBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };
    }

    /// <summary>A failing provider is reported and does not hide the results of the others.</summary>
    private async Task<ProviderResults<T>> QueryProvidersAsync<T>(
        PackageProviderKind? providerFilter,
        Func<IPackageProvider, Task<ProviderResults<T>>> query,
        CancellationToken cancellationToken)
    {
        var targets = providerFilter is { } filter
            ? (_providers.TryGetValue(filter, out var p) ? new[] { p } : [])
            : _providers.Values.ToArray();

        var batches = await Task.WhenAll(targets.Select(provider => Task.Run(async () =>
        {
            try
            {
                if (await provider.IsAvailableAsync(cancellationToken))
                {
                    return await query(provider);
                }

                return provider.UnavailableIsFailure
                    ? new ProviderResults<T>([], [new ProviderFailure(provider.Kind, $"{provider.Name} is not available.")])
                    {
                        UnavailableProviders = [provider.Kind]
                    }
                    : new ProviderResults<T>([], []);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ProviderResults<T>([], [new ProviderFailure(provider.Kind, ex.Message)]);
            }
        }, cancellationToken)));

        return new ProviderResults<T>(batches.SelectMany(b => b.Items).ToList(), batches.SelectMany(b => b.Failures).ToList())
        {
            UnavailableProviders = batches.SelectMany(b => b.UnavailableProviders).ToList()
        };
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

        var live = includeLiveExternalProviders
            ? await GetAllInstalledDetailedAsync(cancellationToken: cancellationToken)
            : new ProviderResults<InstalledPackageRecord>([], []);
        foreach (var pkg in live.Items)
        {
            merged[pkg.Id] = pkg;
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
            shortcutsByPkg)
        {
            Failures = live.Failures,
            UnavailableProviders = live.UnavailableProviders
        };
    }

    /// <inheritdoc cref="ExportManifestDetailedAsync"/>
    public async Task<HangarManifest> ExportManifestAsync(
        bool includeLiveExternalProviders = true,
        HangarManifestSettings? settings = null,
        CancellationToken cancellationToken = default) =>
        (await ExportManifestDetailedAsync(includeLiveExternalProviders, settings, replacedManifest: null, cancellationToken)).Manifest;

    /// <summary>
    /// Exports the machine state. Refuses when a provider could not be read whose packages would then silently be missing.
    /// </summary>
    /// <param name="replacedManifest">The manifest this export overwrites, if any.</param>
    /// <exception cref="InvalidOperationException">A provider that this machine uses could not be read.</exception>
    public async Task<ManifestExport> ExportManifestDetailedAsync(
        bool includeLiveExternalProviders = true,
        HangarManifestSettings? settings = null,
        HangarManifest? replacedManifest = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await CaptureMachineStateSnapshotAsync(includeLiveExternalProviders, cancellationToken);

        // A provider that is not available at all matters only where its packages are known to be in use.
        ThrowIfIncomplete(snapshot.Failures.Where(f =>
            !snapshot.UnavailableProviders.Contains(f.Provider) ||
            snapshot.InstalledPackages.Any(p => p.Provider == f.Provider) ||
            replacedManifest?.Declares(f.Provider) == true));

        return new ManifestExport(
            MachineStateDiffEngine.ExportFromSnapshot(snapshot, settings),
            snapshot.Failures,
            MachineStateDiffEngine.GetLocalOnlyPackages(snapshot));
    }

    internal static void ThrowIfIncomplete(IEnumerable<ProviderFailure> failures)
    {
        var failed = failures.ToList();
        if (failed.Count > 0)
        {
            string details = string.Join("; ", failed.Select(f => $"{f.Provider}: {f.Message}"));
            throw new InvalidOperationException(
                $"The installed packages could not be read completely, so nothing was changed. {details} " +
                "Use --db-only to work from Hangar's own records only.",
                new IncompleteInventoryException(failed));
        }
    }

    public Task<PackageOperationResult> InstallAsync(
        PackageProviderKind provider,
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => GetProvider(provider).InstallAsync(request, progress, cancellationToken), cancellationToken);

    public Task<PackageOperationResult> UpgradeAsync(
        PackageProviderKind provider,
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => GetProvider(provider).UpgradeAsync(request, progress, cancellationToken), cancellationToken);

    public Task<PackageOperationResult> UninstallAsync(
        PackageProviderKind provider,
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => GetProvider(provider).UninstallAsync(request, progress, cancellationToken), cancellationToken);
}
