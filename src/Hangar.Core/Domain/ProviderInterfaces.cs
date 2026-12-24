namespace Hangar.Core.Domain;

public sealed record PackageInstallRequest
{
    public required string PackageId { get; init; }
    public string? Source { get; init; }
    public string? Version { get; init; }
    public PackageInstallScope Scope { get; init; } = PackageInstallScope.User;
    public PackageArchitecture Architecture { get; init; } = EnumDatabaseConversions.GetHostArchitecture();
    public string? CustomArgs { get; init; }
    public string? RepoUrl { get; init; }
    public string? AssetMatchRule { get; init; }
    public AssetMatchMode AssetMatchMode { get; init; } = AssetMatchMode.Heuristic;
    public bool? StripRoot { get; init; }
    public IReadOnlyList<ShimDefinition> Shims { get; init; } = [];
    public IReadOnlyList<string> PersistPaths { get; init; } = [];
    public IReadOnlyList<ShortcutDefinition> Shortcuts { get; init; } = [];
    public bool RunDefenderScan { get; init; }
    public bool RequireChecksumVerification { get; init; }
    public bool ConfirmedMotwRemoval { get; init; }
    public bool AllowUnsignedBinaries { get; init; } = true;
    public bool ForceCloseLockingProcesses { get; init; }
    public bool DeferSwapIfLocked { get; init; } = true;

    /// <summary>Replaces the installer's default arguments, unlike <see cref="CustomArgs"/>, which are added to them.</summary>
    public string? OverrideArgs { get; init; }

    /// <summary>Makes <see cref="PersistPaths"/> the complete list; otherwise an empty list keeps the current mappings.</summary>
    public bool ReplacePersistPaths { get; init; }
    public bool Interactive { get; init; }
}

public sealed record PackageUpgradeRequest
{
    public required string PackageId { get; init; }
    public string? Source { get; init; }
    public string? TargetVersion { get; init; }
    public bool ForceCloseLockingProcesses { get; init; }
    public bool DeferSwapIfLocked { get; init; } = true;
    public bool RunDefenderScan { get; init; }
    public bool RequireChecksumVerification { get; init; }
    public bool ConfirmedMotwRemoval { get; init; }
    public bool Interactive { get; init; }
}

public sealed record PackageUninstallRequest
{
    public required string PackageId { get; init; }
    public string? Source { get; init; }
    public bool PurgePersistData { get; init; }
}

public sealed record ProviderFailure(
    PackageProviderKind Provider,
    string Message,
    string? PackageId = null);

public sealed record ProviderUpdateCheck(
    IReadOnlyList<PackageUpdateInfo> Updates,
    IReadOnlyList<ProviderFailure> Failures);

public interface IPackageProvider
{
    PackageProviderKind Kind { get; }
    string Name { get; }

    /// <summary>True when an unavailable provider is a fault to report rather than an optional tool that is not installed.</summary>
    bool UnavailableIsFailure => false;

    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PackageSearchResult>> SearchAsync(
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Also reports the packages whose check failed, so that a failure is not shown as "up to date".</summary>
    async Task<ProviderUpdateCheck> CheckUpdatesDetailedAsync(CancellationToken cancellationToken = default) =>
        new(await CheckUpdatesAsync(cancellationToken), []);

    Task<PackageOperationResult> InstallAsync(
        PackageInstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<PackageOperationResult> UpgradeAsync(
        PackageUpgradeRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<PackageOperationResult> UninstallAsync(
        PackageUninstallRequest request,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IPortableReleaseProvider : IPackageProvider
{
    Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default);

    Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        CancellationToken cancellationToken = default);

    Task<ReleaseDescriptor> GetLatestReleaseAsync(
        string repositoryOrUrl,
        string? source,
        bool includePrerelease = false,
        CancellationToken cancellationToken = default) =>
        GetLatestReleaseAsync(repositoryOrUrl, includePrerelease, cancellationToken);

    Task<ReleaseDescriptor> GetReleaseByTagAsync(
        string repositoryOrUrl,
        string tag,
        string? source,
        CancellationToken cancellationToken = default) =>
        GetReleaseByTagAsync(repositoryOrUrl, tag, cancellationToken);

    Task<PackageOperationResult> RollbackAsync(
        string appId,
        string targetVersion,
        CancellationToken cancellationToken = default);
}
