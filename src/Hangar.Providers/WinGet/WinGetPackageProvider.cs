using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Microsoft.Management.Deployment;

namespace Hangar.Providers.WinGet;

/// <summary>
/// Production WinGet package provider powered exclusively by the official Microsoft.Management.Deployment COM API.
/// NEVER invokes or parses winget.exe stdout text.
/// </summary>
public sealed class WinGetPackageProvider(
    HangarRepository repository,
    AuditLogger auditLogger) : IPackageProvider
{
    public PackageProviderKind Kind => PackageProviderKind.WinGet;
    public string Name => "WinGet (COM API)";
    public bool UnavailableIsFailure => true;

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (!WinGetComFactory.TryCreatePackageManager(out var pm, out _))
            {
                return false;
            }

            try
            {
                return pm is not null && pm.GetPackageCatalogs().Count > 0;
            }
            catch
            {
                return false;
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<PackageSearchResult>> SearchAsync(
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var pm = WinGetComFactory.CreatePackageManager();
        var catalog = await ConnectRemoteCompositeCatalogAsync(pm, sourceFilter: null, cancellationToken);
        if (catalog is null)
        {
            return [];
        }

        var findOptions = WinGetComFactory.CreateFindPackagesOptions();
        findOptions.ResultLimit = (uint)Math.Clamp(limit, 1, 200);

        var filter = WinGetComFactory.CreatePackageMatchFilter();
        filter.Field = PackageMatchField.CatalogDefault;
        filter.Option = PackageFieldMatchOption.ContainsCaseInsensitive;
        filter.Value = query.Trim();
        findOptions.Selectors.Add(filter);

        var matches = await FindAsync(catalog, findOptions, cancellationToken);
        var results = new List<PackageSearchResult>(matches.Count);
        for (int i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pkg = matches[i];
            var defaultVer = pkg.DefaultInstallVersion;
            string source = defaultVer?.PackageCatalog?.Info?.Name ?? "winget";

            results.Add(new PackageSearchResult(
                Provider: PackageProviderKind.WinGet,
                PackageId: pkg.Id,
                DisplayName: string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Id : pkg.Name,
                Source: source,
                LatestVersion: defaultVer?.Version,
                Publisher: defaultVer?.Publisher));
        }

        return results;
    }

    public async Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(
        CancellationToken cancellationToken = default)
    {
        var pm = WinGetComFactory.CreatePackageManager();
        var findOptions = WinGetComFactory.CreateFindPackagesOptions();
        List<CatalogPackage> matches;
        try
        {
            // Only the combined catalog reports catalog ids; the local one knows every program by its ARP\ or MSIX\ id.
            var catalog = await ConnectInstalledCompositeCatalogAsync(pm, sourceFilter: null, cancellationToken);
            matches = await FindAsync(catalog, findOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var catalog = await ConnectLocalCatalogAsync(pm, cancellationToken);
            matches = await FindAsync(catalog, findOptions, cancellationToken);
        }

        var tracked = await GetTrackedAsync(cancellationToken);
        var results = new List<InstalledPackageRecord>(matches.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Every property read is a call into the WinGet server process, so read each one once.
            var pkg = matches[i];
            string id = pkg.Id;
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                continue;
            }

            string name = pkg.Name;
            var installed = pkg.InstalledVersion;
            string source = pkg.DefaultInstallVersion?.PackageCatalog?.Info?.Name
                            ?? installed?.PackageCatalog?.Info?.Name
                            ?? "winget";
            var existing = WinGetDecisions.FindTracked(tracked, id, installed?.Id, source);

            results.Add(new InstalledPackageRecord
            {
                Id = PackageKey.Create(PackageProviderKind.WinGet, id, source),
                Provider = PackageProviderKind.WinGet,
                PackageId = id,
                DisplayName = string.IsNullOrWhiteSpace(name) ? id : name,
                Source = source,
                CurrentVersion = installed?.Version ?? "unknown",
                PinnedVersion = existing?.PinnedVersion,
                InstallScope = existing?.InstallScope ?? Hangar.Core.Domain.PackageInstallScope.User,
                CustomArgs = existing?.CustomArgs,
                InstalledAtUtc = existing?.InstalledAtUtc ?? DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
        }

        return results.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(
        CancellationToken cancellationToken = default)
    {
        var pm = WinGetComFactory.CreatePackageManager();
        var catalog = await ConnectInstalledCompositeCatalogAsync(pm, sourceFilter: null, cancellationToken);
        var matches = await FindAsync(catalog, WinGetComFactory.CreateFindPackagesOptions(), cancellationToken);
        var tracked = await GetTrackedAsync(cancellationToken);
        var updates = new List<PackageUpdateInfo>();
        for (int i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pkg = matches[i];
            if (!pkg.IsUpdateAvailable || pkg.InstalledVersion is null || pkg.DefaultInstallVersion is null)
            {
                continue;
            }

            string installedVer = pkg.InstalledVersion.Version;
            string availableVer = pkg.DefaultInstallVersion.Version;
            if (string.Equals(installedVer, availableVer, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string source = pkg.DefaultInstallVersion.PackageCatalog?.Info?.Name ?? "winget";
            var existing = WinGetDecisions.FindTracked(tracked, pkg.Id, pkg.InstalledVersion.Id, source);
            bool isPinned = !string.IsNullOrWhiteSpace(existing?.PinnedVersion);

            updates.Add(new PackageUpdateInfo(
                Provider: PackageProviderKind.WinGet,
                PackageId: pkg.Id,
                DisplayName: string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Id : pkg.Name,
                Source: source,
                InstalledVersion: installedVer,
                AvailableVersion: availableVer,
                IsPinned: isPinned));
        }

        return updates.OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<PackageOperationResult> InstallAsync(
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pm = WinGetComFactory.CreatePackageManager();

        progress?.Report(new OperationProgress("resolve", $"Resolving WinGet package '{request.PackageId}' via COM..."));
        CatalogPackage? package;
        try
        {
            var catalog = await ConnectRemoteCompositeCatalogAsync(pm, request.Source, cancellationToken);
            if (catalog is null)
            {
                return Failure(request.PackageId, string.IsNullOrWhiteSpace(request.Source)
                    ? "WinGet has no package sources."
                    : $"WinGet has no package source named '{request.Source}'.");
            }

            package = await FindExactPackageAsync(catalog, request.PackageId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Failure(request.PackageId, ex.Message);
        }

        if (package is null)
        {
            return Failure(request.PackageId, $"WinGet package '{request.PackageId}' not found.");
        }

        var options = WinGetComFactory.CreateInstallOptions();
        options.PackageInstallMode = request.Interactive ? PackageInstallMode.Interactive : PackageInstallMode.Silent;
        options.PackageInstallScope = request.Scope == Hangar.Core.Domain.PackageInstallScope.Machine
            ? Microsoft.Management.Deployment.PackageInstallScope.SystemOrUnknown
            : Microsoft.Management.Deployment.PackageInstallScope.UserOrUnknown;
        options.AcceptPackageAgreements = true;

        string? requestedVersion = null;
        if (!string.IsNullOrWhiteSpace(request.Version))
        {
            var (versionId, problem) = ResolveVersion(package, request.Version);
            if (versionId is null)
            {
                return Failure(package.Id, problem, isPermanent: true);
            }

            options.PackageVersionId = versionId;
            requestedVersion = versionId.Version;
        }

        var (additionalArguments, replacementArguments) = WinGetDecisions.MapInstallerArguments(request);
        if (additionalArguments is not null)
        {
            options.AdditionalInstallerArguments = additionalArguments;
        }

        if (replacementArguments is not null)
        {
            options.ReplacementInstallerArguments = replacementArguments;
        }

        var op = pm.InstallPackageAsync(package, options);
        op.Progress = (_, p) =>
        {
            double pct = p.State switch
            {
                PackageInstallProgressState.Downloading => p.DownloadProgress * 50.0,
                PackageInstallProgressState.Installing => 50.0 + (p.InstallationProgress * 50.0),
                PackageInstallProgressState.Finished => 100.0,
                _ => 0.0
            };
            progress?.Report(new OperationProgress(
                p.State.ToString().ToLowerInvariant(),
                $"WinGet {p.State}: {request.PackageId}",
                pct,
                (long)p.BytesDownloaded,
                p.BytesRequired > 0 ? (long)p.BytesRequired : null));
        };

        var result = await op.AsTask(cancellationToken);
        string? defaultVersion = package.DefaultInstallVersion?.Version;
        var outcome = WinGetDecisions.MapInstall(ReadStatus(result), package.Id, requestedVersion, defaultVersion, request.Scope);

        // The installer has finished: record what it did even if the caller cancels now.
        if (outcome.Succeeded)
        {
            string source = package.DefaultInstallVersion?.PackageCatalog?.Info?.Name ?? request.Source ?? "winget";
            await repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
            {
                Id = PackageKey.Create(PackageProviderKind.WinGet, package.Id, source),
                Provider = PackageProviderKind.WinGet,
                PackageId = package.Id,
                DisplayName = string.IsNullOrWhiteSpace(package.Name) ? package.Id : package.Name,
                Source = source,
                CurrentVersion = outcome.Version ?? "unknown",
                PinnedVersion = requestedVersion,
                InstallScope = request.Scope,
                CustomArgs = request.CustomArgs,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, CancellationToken.None);
        }

        await auditLogger.RecordAsync(
            "install",
            outcome.Succeeded ? AuditOutcome.Success : AuditOutcome.Failed,
            PackageProviderKind.WinGet,
            package.Id,
            null,
            outcome.Version ?? requestedVersion ?? defaultVersion,
            errorMessage: outcome.Succeeded ? null : outcome.Message,
            cancellationToken: CancellationToken.None);

        return ToResult(package.Id, outcome);
    }

    public async Task<PackageOperationResult> UpgradeAsync(
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pm = WinGetComFactory.CreatePackageManager();

        CatalogPackage? package;
        try
        {
            var catalog = await ConnectInstalledCompositeCatalogAsync(pm, request.Source, cancellationToken);
            package = await FindExactPackageAsync(catalog, request.PackageId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Failure(request.PackageId, ex.Message);
        }

        if (package is null)
        {
            return Failure(request.PackageId, $"Installed WinGet package '{request.PackageId}' not found.");
        }

        string? fromVer = package.InstalledVersion?.Version;
        string? localId = package.InstalledVersion?.Id;
        string? availableVersion = package.DefaultInstallVersion?.Version;
        bool isUpdateAvailable = package.IsUpdateAvailable;
        var options = WinGetComFactory.CreateInstallOptions();
        options.PackageInstallMode = request.Interactive ? PackageInstallMode.Interactive : PackageInstallMode.Silent;
        options.AcceptPackageAgreements = true;

        string? targetVersion = null;
        if (!string.IsNullOrWhiteSpace(request.TargetVersion))
        {
            var (versionId, problem) = ResolveVersion(package, request.TargetVersion);
            if (versionId is null)
            {
                return Failure(package.Id, problem, isPermanent: true);
            }

            options.PackageVersionId = versionId;
            targetVersion = versionId.Version;
        }

        var op = pm.UpgradePackageAsync(package, options);
        op.Progress = (_, p) =>
        {
            progress?.Report(new OperationProgress(
                p.State.ToString().ToLowerInvariant(),
                $"WinGet upgrade {p.State}: {package.Id}",
                p.State == PackageInstallProgressState.Downloading ? p.DownloadProgress * 50.0 : 50.0 + (p.InstallationProgress * 50.0)));
        };

        var result = await op.AsTask(cancellationToken);
        var outcome = WinGetDecisions.MapUpgrade(ReadStatus(result), package.Id, targetVersion, fromVer, availableVersion, isUpdateAvailable);

        // The installer has finished: record what it did even if the caller cancels now.
        if (outcome.Succeeded)
        {
            string source = package.DefaultInstallVersion?.PackageCatalog?.Info?.Name ?? request.Source ?? "winget";
            var existing = WinGetDecisions.FindTracked(await GetTrackedAsync(CancellationToken.None), package.Id, localId, source);
            var row = WinGetDecisions.MergeUpgrade(
                existing,
                package.Id,
                string.IsNullOrWhiteSpace(package.Name) ? package.Id : package.Name,
                source,
                outcome.Version ?? "unknown",
                targetVersion);
            await repository.UpsertInstalledPackageAsync(row, CancellationToken.None);
            if (existing is not null && !string.Equals(existing.Id, row.Id, StringComparison.OrdinalIgnoreCase))
            {
                await repository.DeleteInstalledPackageAsync(existing.Id, CancellationToken.None);
            }
        }

        await auditLogger.RecordAsync(
            "upgrade",
            outcome.Succeeded ? AuditOutcome.Success : AuditOutcome.Failed,
            PackageProviderKind.WinGet,
            package.Id,
            fromVer,
            outcome.Succeeded ? outcome.Version : targetVersion ?? availableVersion,
            errorMessage: outcome.Succeeded ? null : outcome.Message,
            cancellationToken: CancellationToken.None);

        return ToResult(package.Id, outcome);
    }

    public async Task<PackageOperationResult> UninstallAsync(
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pm = WinGetComFactory.CreatePackageManager();

        WinGetInstalledEntry? target;
        CatalogPackage? package = null;
        try
        {
            (target, string? problem) = await ResolveUninstallTargetAsync(request.PackageId, cancellationToken);
            if (target is not null)
            {
                package = await FindExactPackageAsync(await ConnectLocalCatalogAsync(pm, cancellationToken), target.LocalId, cancellationToken);
            }

            if (target is null || package is null)
            {
                return Failure(request.PackageId, problem ?? $"WinGet package '{request.PackageId}' is not installed.", isPermanent: true);
            }
        }
        catch (InvalidOperationException ex)
        {
            return Failure(request.PackageId, ex.Message);
        }

        string? oldVersion = target.Version;
        var options = WinGetComFactory.CreateUninstallOptions();
        options.PackageUninstallMode = PackageUninstallMode.Silent;

        var op = pm.UninstallPackageAsync(package, options);
        op.Progress = (_, p) =>
        {
            progress?.Report(new OperationProgress(
                p.State.ToString().ToLowerInvariant(),
                $"WinGet uninstall {p.State}: {target.CatalogId}",
                p.UninstallationProgress * 100.0));
        };

        var result = await op.AsTask(cancellationToken);
        bool ok = result.Status == UninstallResultStatus.Ok;

        if (ok)
        {
            var tracked = await GetTrackedAsync(CancellationToken.None);
            foreach (var row in tracked[target.CatalogId].Concat(tracked[target.LocalId]).DistinctBy(p => p.Id))
            {
                await repository.DeleteInstalledPackageAsync(row.Id, CancellationToken.None);
            }
        }

        string message = ok ? $"Uninstalled {target.CatalogId} via WinGet COM." : $"WinGet COM uninstall failed: {result.Status}";
        await auditLogger.RecordAsync(
            "uninstall",
            ok ? AuditOutcome.Success : AuditOutcome.Failed,
            PackageProviderKind.WinGet,
            target.CatalogId,
            oldVersion,
            null,
            errorMessage: ok ? null : $"WinGet COM UninstallStatus={result.Status}",
            cancellationToken: CancellationToken.None);

        return new PackageOperationResult(ok, target.CatalogId, PackageProviderKind.WinGet, oldVersion, message);
    }

    /// <summary>
    /// Finds the installed program an uninstall request means, without changing anything. A catalog id can cover several
    /// installed programs, such as the x86 and x64 builds of a runtime, and WinGet shows only one of them.
    /// </summary>
    public async Task<(WinGetInstalledEntry? Target, string? Problem)> ResolveUninstallTargetAsync(
        string packageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        string requestedId = packageId.Trim();
        var pm = WinGetComFactory.CreatePackageManager();
        var local = await ConnectLocalCatalogAsync(pm, cancellationToken);

        if (await FindExactPackageAsync(local, requestedId, cancellationToken) is { } exact)
        {
            string catalogId = exact.Id;
            try
            {
                var catalog = await ConnectInstalledCompositeCatalogAsync(pm, sourceFilter: null, cancellationToken);
                catalogId = (await FindExactPackageAsync(catalog, requestedId, cancellationToken))?.Id ?? catalogId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The catalog id only helps to clean up Hangar's records; an unreachable source must not block the uninstall.
            }

            return WinGetDecisions.SelectUninstallTarget(requestedId, [new WinGetInstalledEntry(catalogId, exact.Id, exact.InstalledVersion?.Version)]);
        }

        var composite = await ConnectInstalledCompositeCatalogAsync(pm, sourceFilter: null, cancellationToken);
        var matches = (await FindAsync(composite, CreateIdOptions([requestedId]), cancellationToken))
            .Where(p => p.InstalledVersion is not null)
            .Select(p => new WinGetInstalledEntry(p.Id, p.InstalledVersion.Id, p.InstalledVersion.Version))
            .ToList();
        if (matches.Count == 1)
        {
            matches.AddRange(await FindHiddenEntriesAsync(local, composite, matches[0], cancellationToken));
        }

        return WinGetDecisions.SelectUninstallTarget(requestedId, matches);
    }

    /// <summary>Installed programs that belong to the same catalog package as <paramref name="shown"/> but that the combined catalog leaves out.</summary>
    private static async Task<List<WinGetInstalledEntry>> FindHiddenEntriesAsync(
        PackageCatalog local,
        PackageCatalog composite,
        WinGetInstalledEntry shown,
        CancellationToken cancellationToken)
    {
        var allOptions = WinGetComFactory.CreateFindPackagesOptions();
        var otherPackages = (await FindAsync(composite, allOptions, cancellationToken))
            .Where(p => !string.Equals(p.Id, shown.CatalogId, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.InstalledVersion?.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = (await FindAsync(local, allOptions, cancellationToken))
            .Select(p => (p.Id, Package: p))
            .Where(p => !otherPackages.Contains(p.Id) && !string.Equals(p.Id, shown.LocalId, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        async Task<bool> BelongsToShownAsync(IReadOnlyCollection<string> ids) =>
            (await FindAsync(composite, CreateIdOptions(ids), cancellationToken))
                .Any(p => string.Equals(p.Id, shown.CatalogId, StringComparison.OrdinalIgnoreCase));

        var entries = new List<WinGetInstalledEntry>();
        if (candidates.Count == 0 || !await BelongsToShownAsync(candidates.ConvertAll(c => c.Id)))
        {
            return entries;
        }

        foreach (var (id, package) in candidates)
        {
            if (await BelongsToShownAsync([id]))
            {
                entries.Add(new WinGetInstalledEntry(shown.CatalogId, id, package.InstalledVersion?.Version));
            }
        }

        return entries;
    }

    private static PackageOperationResult Failure(string packageId, string? message, bool isPermanent = false) =>
        new(false, packageId, PackageProviderKind.WinGet, Message: message, IsPermanentFailure: isPermanent);

    private static PackageOperationResult ToResult(string packageId, WinGetOutcome outcome) =>
        new(outcome.Succeeded, packageId, PackageProviderKind.WinGet, outcome.Version, outcome.Message, IsPermanentFailure: outcome.IsPermanentFailure);

    private static WinGetInstallStatus ReadStatus(InstallResult result) =>
        new(result.Status, result.InstallerErrorCode, result.ExtendedErrorCode?.HResult ?? 0);

    private async Task<ILookup<string, InstalledPackageRecord>> GetTrackedAsync(CancellationToken cancellationToken) =>
        (await repository.GetInstalledPackagesAsync(PackageProviderKind.WinGet, cancellationToken))
            .ToLookup(p => p.PackageId, StringComparer.OrdinalIgnoreCase);

    /// <summary>The configured sources, or null when there is none with the requested name.</summary>
    private static async Task<PackageCatalog?> ConnectRemoteCompositeCatalogAsync(
        PackageManager pm,
        string? sourceFilter,
        CancellationToken cancellationToken)
    {
        var options = CreateCompositeOptions(pm, CompositeSearchBehavior.RemotePackagesFromRemoteCatalogs, sourceFilter);
        return options.Catalogs.Count == 0
            ? null
            : await ConnectAsync(pm.CreateCompositePackageCatalog(options), "sources", cancellationToken);
    }

    /// <summary>Installed programs, each correlated with the sources.</summary>
    private static Task<PackageCatalog> ConnectInstalledCompositeCatalogAsync(
        PackageManager pm,
        string? sourceFilter,
        CancellationToken cancellationToken) =>
        ConnectAsync(
            pm.CreateCompositePackageCatalog(CreateCompositeOptions(pm, CompositeSearchBehavior.LocalCatalogs, sourceFilter)),
            "sources",
            cancellationToken);

    private static Task<PackageCatalog> ConnectLocalCatalogAsync(PackageManager pm, CancellationToken cancellationToken) =>
        ConnectAsync(pm.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages), "list of installed programs", cancellationToken);

    private static CreateCompositePackageCatalogOptions CreateCompositeOptions(
        PackageManager pm,
        CompositeSearchBehavior behavior,
        string? sourceFilter)
    {
        var options = WinGetComFactory.CreateCompositeCatalogOptions();
        options.CompositeSearchBehavior = behavior;

        var catalogs = pm.GetPackageCatalogs();
        for (int i = 0; i < catalogs.Count; i++)
        {
            var cat = catalogs[i];
            if (string.IsNullOrWhiteSpace(sourceFilter) ||
                string.Equals(cat.Info.Name, sourceFilter, StringComparison.OrdinalIgnoreCase))
            {
                options.Catalogs.Add(cat);
            }
        }

        return options;
    }

    private static async Task<PackageCatalog> ConnectAsync(
        PackageCatalogReference reference,
        string description,
        CancellationToken cancellationToken)
    {
        var result = await reference.ConnectAsync().AsTask(cancellationToken);
        WinGetDecisions.EnsureConnected(result.Status, result.ExtendedErrorCode?.HResult ?? 0, description);
        return result.PackageCatalog;
    }

    private static async Task<List<CatalogPackage>> FindAsync(
        PackageCatalog catalog,
        FindPackagesOptions options,
        CancellationToken cancellationToken)
    {
        var result = await catalog.FindPackagesAsync(options).AsTask(cancellationToken);
        WinGetDecisions.EnsureFound(result.Status);
        return Copy(result.Matches).ConvertAll(m => m.CatalogPackage);
    }

    /// <summary>Lists from the WinGet server process support access by index only; enumerating them throws InvalidCastException.</summary>
    private static List<T> Copy<T>(IReadOnlyList<T> source)
    {
        var items = new List<T>(source.Count);
        for (int i = 0; i < source.Count; i++)
        {
            items.Add(source[i]);
        }

        return items;
    }

    private static FindPackagesOptions CreateIdOptions(IEnumerable<string> packageIds)
    {
        var options = WinGetComFactory.CreateFindPackagesOptions();
        foreach (string packageId in packageIds)
        {
            var filter = WinGetComFactory.CreatePackageMatchFilter();
            filter.Field = PackageMatchField.Id;
            filter.Option = PackageFieldMatchOption.EqualsCaseInsensitive;
            filter.Value = packageId;
            options.Selectors.Add(filter);
        }

        return options;
    }

    private static async Task<CatalogPackage?> FindExactPackageAsync(
        PackageCatalog catalog,
        string packageId,
        CancellationToken cancellationToken)
    {
        var matches = await FindAsync(catalog, CreateIdOptions([packageId.Trim()]), cancellationToken);
        return matches.Count > 0 ? matches[0] : null;
    }

    private static (PackageVersionId? Version, string? Problem) ResolveVersion(CatalogPackage package, string requestedVersion)
    {
        var available = Copy(package.AvailableVersions);
        var names = available.ConvertAll(v => v.Version);
        return WinGetDecisions.FindVersion(requestedVersion, names) is { } index
            ? (available[index], null)
            : (null, WinGetDecisions.DescribeMissingVersion(package.Id, requestedVersion, names));
    }
}
