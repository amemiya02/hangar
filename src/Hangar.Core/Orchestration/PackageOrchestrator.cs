using Hangar.Core.Declarative;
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
