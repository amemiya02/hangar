namespace Hangar.Core.Domain;

/// <summary>
/// Canonical composite key helper: "{provider}:{source}/{packageId}" or "{provider}:{packageId}".
/// </summary>
public static class PackageKey
{
    public static string Create(PackageProviderKind provider, string packageId, string? source = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        string p = provider.ToDbValue();
        string normalizedId = packageId.Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            return $"{p}:{normalizedId}";
        }

        return $"{p}:{source.Trim()}/{normalizedId}";
    }

    public static string SanitizePortableAppId(string rawId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawId);
        Span<char> buffer = stackalloc char[Math.Min(rawId.Length, 128)];
        int written = 0;
        foreach (char c in rawId.Trim())
        {
            if (written >= buffer.Length)
            {
                break;
            }

            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                buffer[written++] = char.ToLowerInvariant(c);
            }
            else if (c is '/' or '\\' or ':' or ' ')
            {
                if (written > 0 && buffer[written - 1] != '-')
                {
                    buffer[written++] = '-';
                }
            }
        }

        string result = new string(buffer[..written]).Trim('-', '.');
        if (string.IsNullOrWhiteSpace(result))
        {
            throw new ArgumentException($"Unable to derive a valid portable app ID from '{rawId}'.", nameof(rawId));
        }

        return result;
    }
}

public sealed record PackageSearchResult(
    PackageProviderKind Provider,
    string PackageId,
    string DisplayName,
    string Source,
    string? LatestVersion,
    string? Description = null,
    string? HomepageUrl = null,
    string? Publisher = null,
    string? InstalledVersion = null,
    bool IsInstalled = false,
    bool HasUpdateAvailable = false,
    string? InstalledPackageId = null,
    string? InstalledSource = null)
{
    public string InstalledBadgeText
    {
        get
        {
            if (!IsInstalled)
            {
                return string.Empty;
            }

            if (HasUpdateAvailable && !string.IsNullOrWhiteSpace(InstalledVersion))
            {
                return Localization.HangarLocalizer.Format("Catalog.BadgeUpdateAvailable", InstalledVersion);
            }

            return !string.IsNullOrWhiteSpace(InstalledVersion)
                ? Localization.HangarLocalizer.Format("Catalog.BadgeInstalledVersion", InstalledVersion)
                : Localization.HangarLocalizer.Get("Catalog.BadgeInstalled");
        }
    }
}

public sealed record ScannedPortableFolder(
    string FolderPath,
    string FolderName,
    string SuggestedAppId,
    string? MainExecutableRelativePath,
    string? DetectedVersion,
    bool IsAlreadyManaged,
    string? ManagedRepoUrl = null)
{
    public string SummaryLine
    {
        get
        {
            string exePart = string.IsNullOrWhiteSpace(MainExecutableRelativePath) ? "-" : MainExecutableRelativePath;
            string verPart = string.IsNullOrWhiteSpace(DetectedVersion) ? "-" : $"v{DetectedVersion}";
            string repoPart = string.IsNullOrWhiteSpace(ManagedRepoUrl) ? string.Empty : $" · {ManagedRepoUrl}";
            return $"{exePart} · {verPart}{repoPart}";
        }
    }

    public string StatusBadge => Localization.HangarLocalizer.Get(IsAlreadyManaged ? "Portable.AdoptStatusManaged" : "Portable.AdoptStatusUnmanaged");
}

public sealed record PortableAdoptRequest
{
    public required string FolderPath { get; init; }
    public string? AppId { get; init; }
    public string? DisplayName { get; init; }
    public string? RepoUrl { get; init; }
    public string? Source { get; init; }
    public string? Version { get; init; }
    public string? AssetMatchRule { get; init; }
    public AssetMatchMode AssetMatchMode { get; init; } = AssetMatchMode.Heuristic;
    public IReadOnlyList<ShimDefinition> Shims { get; init; } = [];
    public IReadOnlyList<string> PersistPaths { get; init; } = [];

    /// <summary>Adopts a folder that looks like a container of several apps.</summary>
    public bool Force { get; init; }
}

public sealed record InstalledPackageRecord
{
    public required string Id { get; init; }
    public required PackageProviderKind Provider { get; init; }
    public required string PackageId { get; init; }
    public required string DisplayName { get; init; }
    public string Source { get; init; } = string.Empty;
    public required string CurrentVersion { get; init; }
    public string? PinnedVersion { get; init; }
    public PackageArchitecture Architecture { get; init; } = EnumDatabaseConversions.GetHostArchitecture();
    public PackageInstallScope InstallScope { get; init; } = PackageInstallScope.User;
    public string? InstallDir { get; init; }
    public string? RepoUrl { get; init; }
    public string? AssetMatchRule { get; init; }
    public AssetMatchMode AssetMatchMode { get; init; } = AssetMatchMode.Heuristic;
    public bool StripRoot { get; init; } = true;
    public string? CustomArgs { get; init; }
    public PackageInstallStatus Status { get; init; } = PackageInstallStatus.Installed;
    public DateTimeOffset InstalledAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PackageVersionRecord
{
    public long Id { get; init; }
    public required string InstalledPackageId { get; init; }
    public required string Version { get; init; }
    public required string InstallPath { get; init; }
    public string? AssetName { get; init; }
    public string? DownloadUrl { get; init; }
    public string? Sha256 { get; init; }
    public AuthenticodeStatus AuthenticodeStatus { get; init; } = AuthenticodeStatus.NotApplicable;
    public string? AuthenticodePublisher { get; init; }
    public DefenderScanStatus DefenderScanStatus { get; init; } = DefenderScanStatus.Skipped;
    public bool MotwCleared { get; init; }
    public bool IsActive { get; init; }
    public bool Retained { get; init; } = true;
    public DateTimeOffset InstalledAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PersistMappingRecord
{
    public long Id { get; init; }
    public required string InstalledPackageId { get; init; }
    public required string RelativePath { get; init; }
    public required string PersistTarget { get; init; }
    public required PersistLinkKind LinkKind { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ShimRegistrationRecord
{
    public required string ShimName { get; init; }
    public required string InstalledPackageId { get; init; }
    public required string TargetRelativePath { get; init; }
    public string? DefaultArgs { get; init; }
    public ShimSubsystem Subsystem { get; init; } = ShimSubsystem.Cli;
    public required string ShimExePath { get; init; }
    public required string ShimManifestPath { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ShortcutRegistrationRecord
{
    public long Id { get; init; }
    public required string InstalledPackageId { get; init; }
    public required string ShortcutName { get; init; }
    public required string ShortcutPath { get; init; }
    public required string TargetRelativePath { get; init; }
    public string? Arguments { get; init; }
    public string? IconRelativePath { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ETagCacheEntry
{
    public required string CacheKey { get; init; }
    public required string ETag { get; init; }
    public required string ResponseJson { get; init; }
    public DateTimeOffset LastCheckedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastModifiedUtc { get; init; }
}

public sealed record AuditLogRecord
{
    public long Id { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string Operation { get; init; }
    public string? Provider { get; init; }
    public string? PackageId { get; init; }
    public string? FromVersion { get; init; }
    public string? ToVersion { get; init; }
    public required AuditOutcome Outcome { get; init; }
    public string? DetailsJson { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record PackageUpdateInfo(
    PackageProviderKind Provider,
    string PackageId,
    string DisplayName,
    string Source,
    string InstalledVersion,
    string AvailableVersion,
    bool IsPinned,
    string? ReleaseNotesUrl = null);

public sealed record ReleaseAsset(
    string Name,
    string DownloadUrl,
    long SizeBytes = 0,
    string? ContentType = null,
    string? Digest = null);

public sealed record ReleaseDescriptor(
    string Repository,
    string TagName,
    string Version,
    string? Name,
    string? HtmlUrl,
    bool IsPrerelease,
    DateTimeOffset? PublishedAtUtc,
    IReadOnlyList<ReleaseAsset> Assets,
    string? Body = null,
    bool FromNotModifiedCache = false);

public sealed record ShimDefinition(
    string Name,
    string TargetRelativePath,
    string? DefaultArgs = null,
    ShimSubsystem Subsystem = ShimSubsystem.Cli);

public sealed record ShortcutDefinition(
    string Name,
    string TargetRelativePath,
    string? Arguments = null,
    string? IconRelativePath = null);

public sealed record OperationProgress(
    string Stage,
    string Message,
    double? Percentage = null,
    long? BytesReceived = null,
    long? TotalBytes = null);

public sealed record PackageOperationResult(
    bool Succeeded,
    string PackageId,
    PackageProviderKind Provider,
    string? Version = null,
    string? Message = null,
    bool DeferredSwap = false,
    IReadOnlyList<string>? LockingProcesses = null,
    bool IsPermanentFailure = false);
