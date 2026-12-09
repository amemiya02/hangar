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

        var findResult = await catalog.FindPackagesAsync(findOptions).AsTask(cancellationToken);
        if (findResult.Status != FindPackagesResultStatus.Ok)
        {
            return [];
        }

        var matches = findResult.Matches;
        var results = new List<PackageSearchResult>(matches.Count);
        for (int i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = matches[i];
            var pkg = match.CatalogPackage;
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
        var catalogRef = pm.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages);
        var connectResult = await catalogRef.ConnectAsync().AsTask(cancellationToken);
        if (connectResult.Status != ConnectResultStatus.Ok || connectResult.PackageCatalog is null)
        {
            return [];
        }

        var findOptions = WinGetComFactory.CreateFindPackagesOptions();
        var findResult = await connectResult.PackageCatalog.FindPackagesAsync(findOptions).AsTask(cancellationToken);
        if (findResult.Status != FindPackagesResultStatus.Ok)
        {
            return [];
        }

        var tracked = (await repository.GetInstalledPackagesAsync(PackageProviderKind.WinGet, cancellationToken))
            .ToDictionary(p => p.PackageId, StringComparer.OrdinalIgnoreCase);

        var matches = findResult.Matches;
        var results = new List<InstalledPackageRecord>(matches.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = matches[i];
            var pkg = match.CatalogPackage;
            if (string.IsNullOrWhiteSpace(pkg.Id) || !seen.Add(pkg.Id))
            {
                continue;
            }

            string version = pkg.InstalledVersion?.Version ?? "unknown";
            string source = pkg.DefaultInstallVersion?.PackageCatalog?.Info?.Name
                            ?? pkg.InstalledVersion?.PackageCatalog?.Info?.Name
                            ?? "winget";

            tracked.TryGetValue(pkg.Id, out var existing);

            results.Add(new InstalledPackageRecord
            {
                Id = PackageKey.Create(PackageProviderKind.WinGet, pkg.Id, source),
                Provider = PackageProviderKind.WinGet,
                PackageId = pkg.Id,
                DisplayName = string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Id : pkg.Name,
                Source = source,
                CurrentVersion = version,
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
        var compositeOptions = WinGetComFactory.CreateCompositeCatalogOptions();
        compositeOptions.CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs;

        var catalogs = pm.GetPackageCatalogs();
        for (int i = 0; i < catalogs.Count; i++)
        {
            compositeOptions.Catalogs.Add(catalogs[i]);
        }

        var compositeRef = pm.CreateCompositePackageCatalog(compositeOptions);
        var connectResult = await compositeRef.ConnectAsync().AsTask(cancellationToken);
        if (connectResult.Status != ConnectResultStatus.Ok || connectResult.PackageCatalog is null)
        {
            return [];
        }

        var findOptions = WinGetComFactory.CreateFindPackagesOptions();
        var findResult = await connectResult.PackageCatalog.FindPackagesAsync(findOptions).AsTask(cancellationToken);
        if (findResult.Status != FindPackagesResultStatus.Ok)
        {
            return [];
        }

        var tracked = (await repository.GetInstalledPackagesAsync(PackageProviderKind.WinGet, cancellationToken))
            .ToDictionary(p => p.PackageId, StringComparer.OrdinalIgnoreCase);

        var matches = findResult.Matches;
        var updates = new List<PackageUpdateInfo>();
        for (int i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = matches[i];
            var pkg = match.CatalogPackage;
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

            tracked.TryGetValue(pkg.Id, out var existing);
            bool isPinned = !string.IsNullOrWhiteSpace(existing?.PinnedVersion);

            updates.Add(new PackageUpdateInfo(
                Provider: PackageProviderKind.WinGet,
                PackageId: pkg.Id,
                DisplayName: string.IsNullOrWhiteSpace(pkg.Name) ? pkg.Id : pkg.Name,
                Source: pkg.DefaultInstallVersion.PackageCatalog?.Info?.Name ?? "winget",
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
        var catalog = await ConnectRemoteCompositeCatalogAsync(pm, request.Source, cancellationToken);
        if (catalog is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.WinGet, Message: "Unable to connect to WinGet catalog via COM.");
        }

        var package = await FindExactPackageAsync(catalog, request.PackageId, cancellationToken);
        if (package is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.WinGet, Message: $"WinGet package '{request.PackageId}' not found.");
        }

        var options = WinGetComFactory.CreateInstallOptions();
        options.PackageInstallMode = request.Interactive ? PackageInstallMode.Interactive : PackageInstallMode.Silent;
        options.PackageInstallScope = request.Scope == Hangar.Core.Domain.PackageInstallScope.Machine
            ? Microsoft.Management.Deployment.PackageInstallScope.SystemOrUnknown
            : Microsoft.Management.Deployment.PackageInstallScope.UserOrUnknown;
        options.AcceptPackageAgreements = true;

        if (!string.IsNullOrWhiteSpace(request.Version))
        {
            var verId = FindVersionId(package, request.Version);
            if (verId is not null)
            {
                options.PackageVersionId = verId;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.CustomArgs))
        {
            options.AdditionalInstallerArguments = request.CustomArgs;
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
        bool ok = result.Status is InstallResultStatus.Ok or InstallResultStatus.NoApplicableInstallers;
        string installedVer = request.Version ?? package.DefaultInstallVersion?.Version ?? "latest";
        string source = package.DefaultInstallVersion?.PackageCatalog?.Info?.Name ?? request.Source ?? "winget";

        if (ok)
        {
            await repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
            {
                Id = PackageKey.Create(PackageProviderKind.WinGet, package.Id, source),
                Provider = PackageProviderKind.WinGet,
                PackageId = package.Id,
                DisplayName = string.IsNullOrWhiteSpace(package.Name) ? package.Id : package.Name,
                Source = source,
                CurrentVersion = installedVer,
                PinnedVersion = request.Version,
                InstallScope = request.Scope,
                CustomArgs = request.CustomArgs,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, cancellationToken);
        }

        string? installFailure = ok ? null : FormatWinGetInstallFailure("install", result);

        await auditLogger.RecordAsync(
            "install",
            ok ? AuditOutcome.Success : AuditOutcome.Failed,
            PackageProviderKind.WinGet,
            package.Id,
            null,
            installedVer,
            errorMessage: installFailure,
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: ok,
            PackageId: package.Id,
            Provider: PackageProviderKind.WinGet,
            Version: installedVer,
            Message: ok ? $"Installed {package.Id} ({installedVer}) via WinGet COM." : installFailure);
    }

    public async Task<PackageOperationResult> UpgradeAsync(
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pm = WinGetComFactory.CreatePackageManager();

        var compositeOptions = WinGetComFactory.CreateCompositeCatalogOptions();
        compositeOptions.CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs;
        var catalogs = pm.GetPackageCatalogs();
        for (int i = 0; i < catalogs.Count; i++)
        {
            var cat = catalogs[i];
            if (string.IsNullOrWhiteSpace(request.Source) ||
                string.Equals(cat.Info.Name, request.Source, StringComparison.OrdinalIgnoreCase))
            {
                compositeOptions.Catalogs.Add(cat);
            }
        }

        var compositeRef = pm.CreateCompositePackageCatalog(compositeOptions);
        var connect = await compositeRef.ConnectAsync().AsTask(cancellationToken);
        if (connect.Status != ConnectResultStatus.Ok || connect.PackageCatalog is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.WinGet, Message: "Unable to connect to WinGet composite catalog.");
        }

        var package = await FindExactPackageAsync(connect.PackageCatalog, request.PackageId, cancellationToken);
        if (package is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.WinGet, Message: $"Installed WinGet package '{request.PackageId}' not found.");
        }

        string? fromVer = package.InstalledVersion?.Version;
        var options = WinGetComFactory.CreateInstallOptions();
        options.PackageInstallMode = request.Interactive ? PackageInstallMode.Interactive : PackageInstallMode.Silent;
        options.AcceptPackageAgreements = true;

        if (!string.IsNullOrWhiteSpace(request.TargetVersion))
        {
            var verId = FindVersionId(package, request.TargetVersion);
            if (verId is not null)
            {
                options.PackageVersionId = verId;
            }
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
        bool ok = result.Status is InstallResultStatus.Ok or InstallResultStatus.NoApplicableUpgrade;
        string toVer = request.TargetVersion ?? package.DefaultInstallVersion?.Version ?? fromVer ?? "latest";
        string source = package.DefaultInstallVersion?.PackageCatalog?.Info?.Name ?? request.Source ?? "winget";

        if (ok)
        {
            await repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
            {
                Id = PackageKey.Create(PackageProviderKind.WinGet, package.Id, source),
                Provider = PackageProviderKind.WinGet,
                PackageId = package.Id,
                DisplayName = string.IsNullOrWhiteSpace(package.Name) ? package.Id : package.Name,
                Source = source,
                CurrentVersion = toVer,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, cancellationToken);
        }

        string? upgradeFailure = ok ? null : FormatWinGetInstallFailure("upgrade", result);

        await auditLogger.RecordAsync(
            "upgrade",
            ok ? AuditOutcome.Success : AuditOutcome.Failed,
            PackageProviderKind.WinGet,
            package.Id,
            fromVer,
            toVer,
            errorMessage: upgradeFailure,
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: ok,
            PackageId: package.Id,
            Provider: PackageProviderKind.WinGet,
            Version: toVer,
            Message: ok ? $"Upgraded {package.Id} to {toVer} via WinGet COM." : upgradeFailure);
    }

    private static string FormatWinGetInstallFailure(string operation, InstallResult result)
    {
        var details = new List<string>(2);
        if (result.InstallerErrorCode != 0)
        {
            details.Add($"InstallerExitCode={result.InstallerErrorCode}");
        }

        if (result.ExtendedErrorCode is { HResult: not 0 } ext)
        {
            details.Add($"0x{ext.HResult:X8}");
        }

        return details.Count > 0
            ? $"WinGet COM {operation} failed: {result.Status} ({string.Join(", ", details)})"
            : $"WinGet COM {operation} failed: {result.Status}";
    }

    public async Task<PackageOperationResult> UninstallAsync(
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pm = WinGetComFactory.CreatePackageManager();

        var localRef = pm.GetLocalPackageCatalog(LocalPackageCatalog.InstalledPackages);
        var connect = await localRef.ConnectAsync().AsTask(cancellationToken);
        if (connect.Status != ConnectResultStatus.Ok || connect.PackageCatalog is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.WinGet, Message: "Unable to connect to local WinGet catalog.");
        }

        var package = await FindExactPackageAsync(connect.PackageCatalog, request.PackageId, cancellationToken);
        if (package is null)
        {
            return new PackageOperationResult(false, request.PackageId, PackageProviderKind.WinGet, Message: $"WinGet package '{request.PackageId}' is not installed.");
        }

        string? oldVersion = package.InstalledVersion?.Version;
        var options = WinGetComFactory.CreateUninstallOptions();
        options.PackageUninstallMode = PackageUninstallMode.Silent;

        var op = pm.UninstallPackageAsync(package, options);
        op.Progress = (_, p) =>
        {
            progress?.Report(new OperationProgress(
                p.State.ToString().ToLowerInvariant(),
                $"WinGet uninstall {p.State}: {package.Id}",
                p.UninstallationProgress * 100.0));
        };

        var result = await op.AsTask(cancellationToken);
        bool ok = result.Status == UninstallResultStatus.Ok;

        if (ok)
        {
            string source = request.Source ?? "winget";
            await repository.DeleteInstalledPackageAsync(PackageKey.Create(PackageProviderKind.WinGet, package.Id, source), cancellationToken);
        }

        await auditLogger.RecordAsync(
            "uninstall",
            ok ? AuditOutcome.Success : AuditOutcome.Failed,
            PackageProviderKind.WinGet,
            package.Id,
            oldVersion,
            null,
            errorMessage: ok ? null : $"WinGet COM UninstallStatus={result.Status}",
            cancellationToken: cancellationToken);

        return new PackageOperationResult(
            Succeeded: ok,
            PackageId: package.Id,
            Provider: PackageProviderKind.WinGet,
            Version: oldVersion,
            Message: ok ? $"Uninstalled {package.Id} via WinGet COM." : $"WinGet COM uninstall failed: {result.Status}");
    }

    private static async Task<PackageCatalog?> ConnectRemoteCompositeCatalogAsync(
        PackageManager pm,
        string? sourceFilter,
        CancellationToken cancellationToken)
    {
        var catalogs = pm.GetPackageCatalogs();
        if (catalogs.Count == 0)
        {
            return null;
        }

        var compositeOptions = WinGetComFactory.CreateCompositeCatalogOptions();
        compositeOptions.CompositeSearchBehavior = CompositeSearchBehavior.RemotePackagesFromRemoteCatalogs;

        for (int i = 0; i < catalogs.Count; i++)
        {
            var cat = catalogs[i];
            if (string.IsNullOrWhiteSpace(sourceFilter) ||
                string.Equals(cat.Info.Name, sourceFilter, StringComparison.OrdinalIgnoreCase))
            {
                compositeOptions.Catalogs.Add(cat);
            }
        }

        if (compositeOptions.Catalogs.Count == 0)
        {
            return null;
        }

        var compositeRef = pm.CreateCompositePackageCatalog(compositeOptions);
        var connectResult = await compositeRef.ConnectAsync().AsTask(cancellationToken);
        return connectResult.Status == ConnectResultStatus.Ok ? connectResult.PackageCatalog : null;
    }

    private static async Task<CatalogPackage?> FindExactPackageAsync(
        PackageCatalog catalog,
        string packageId,
        CancellationToken cancellationToken)
    {
        var findOptions = WinGetComFactory.CreateFindPackagesOptions();
        var filter = WinGetComFactory.CreatePackageMatchFilter();
        filter.Field = PackageMatchField.Id;
        filter.Option = PackageFieldMatchOption.EqualsCaseInsensitive;
        filter.Value = packageId.Trim();
        findOptions.Selectors.Add(filter);

        var result = await catalog.FindPackagesAsync(findOptions).AsTask(cancellationToken);
        return result.Status == FindPackagesResultStatus.Ok && result.Matches.Count > 0
            ? result.Matches[0].CatalogPackage
            : null;
    }

    private static PackageVersionId? FindVersionId(CatalogPackage package, string targetVersion)
    {
        var versions = package.AvailableVersions;
        for (int i = 0; i < versions.Count; i++)
        {
            var ver = versions[i];
            if (string.Equals(ver.Version, targetVersion, StringComparison.OrdinalIgnoreCase))
            {
                return ver;
            }
        }

        return null;
    }
}
