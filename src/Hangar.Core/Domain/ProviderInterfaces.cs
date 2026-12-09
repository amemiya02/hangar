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
    public bool ConfirmedMotwRemoval { get; init; }
    public bool Interactive { get; init; }
}

public sealed record PackageUninstallRequest
{
    public required string PackageId { get; init; }
    public string? Source { get; init; }
    public bool PurgePersistData { get; init; }
}

public interface IPackageProvider
{
    PackageProviderKind Kind { get; }
    string Name { get; }

    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PackageSearchResult>> SearchAsync(
        string query,
        int limit = 25,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(
        CancellationToken cancellationToken = default);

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

    Task<PackageOperationResult> RollbackAsync(
        string appId,
        string targetVersion,
        CancellationToken cancellationToken = default);
}
