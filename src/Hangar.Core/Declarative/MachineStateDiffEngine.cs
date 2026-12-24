using Hangar.Core.Domain;

namespace Hangar.Core.Declarative;

public enum RehydrationActionKind
{
    Install,
    ChangeVersion,
    SyncPortableMetadata,
    Remove,
    ApplyDsc
}

public sealed record RehydrationAction
{
    public required RehydrationActionKind Kind { get; init; }
    public required PackageProviderKind Provider { get; init; }
    public required string PackageId { get; init; }
    public string Source { get; init; } = string.Empty;
    public string? CurrentVersion { get; init; }
    public string? TargetVersion { get; init; }
    public required string Reason { get; init; }
    public WinGetManifestPackage? WinGetSpec { get; init; }
    public ScoopManifestPackage? ScoopSpec { get; init; }
    public PortableManifestPackage? PortableSpec { get; init; }
    public DscConfigurationEntry? DscSpec { get; init; }

    /// <summary>The part of the change that carrying out this action leaves undone.</summary>
    public string? Warning { get; init; }
}

public sealed record MachineStateSnapshot(
    IReadOnlyList<InstalledPackageRecord> InstalledPackages,
    IReadOnlyDictionary<string, IReadOnlyList<ShimRegistrationRecord>> ShimsByPackageId,
    IReadOnlyDictionary<string, IReadOnlyList<PersistMappingRecord>> PersistByPackageId,
    IReadOnlyDictionary<string, IReadOnlyList<ShortcutRegistrationRecord>> ShortcutsByPackageId)
{
    /// <summary>Providers whose installed packages could not be read and may therefore be missing here.</summary>
    public IReadOnlyList<ProviderFailure> Failures { get; init; } = [];

    /// <summary>The providers among <see cref="Failures"/> that could not be reached at all.</summary>
    public IReadOnlyList<PackageProviderKind> UnavailableProviders { get; init; } = [];
}

public sealed record RehydrationPlan(
    IReadOnlyList<RehydrationAction> Actions,
    IReadOnlyList<string> UnchangedPackageKeys,
    IReadOnlyList<InstalledPackageRecord> UnmanagedPackages)
{
    public bool HasChanges => Actions.Count > 0;

    /// <summary>What the plan deliberately does not do although the manifest asks for it.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Computes the deterministic diff: Desired State (hangar.toml) - Actual Machine State.
/// Guarantees idempotency: applying a converged manifest yields an empty action plan.
/// </summary>
public sealed class MachineStateDiffEngine
{
    private const string ScoopCompanionPrefix = "scoop-";

    public RehydrationPlan ComputeDiff(HangarManifest desired, MachineStateSnapshot actual)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(actual);

        var actions = new List<RehydrationAction>();
        var unchanged = new List<string>();
        var unmatchedSystemIds = new List<string>();
        var matchedActualIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Index actual state by provider + normalized package ID (and optional source).
        var actualByComposite = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);
        var actualByProviderAndId = new Dictionary<string, InstalledPackageRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in actual.InstalledPackages)
        {
            string composite = MakeLookupKey(pkg.Provider, pkg.PackageId, pkg.Source);
            actualByComposite[composite] = pkg;
            string fallback = MakeLookupKey(pkg.Provider, pkg.PackageId, null);
            actualByProviderAndId.TryAdd(fallback, pkg);
        }

        // 1. WinGet packages
        foreach (var spec in desired.WinGet)
        {
            var installed = FindInstalled(actualByComposite, actualByProviderAndId, PackageProviderKind.WinGet, spec.Id, spec.Source);
            if (installed is null)
            {
                if (IsSystemRegisteredId(spec.Id))
                {
                    unmatchedSystemIds.Add(spec.Id);
                }

                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.Install,
                    Provider = PackageProviderKind.WinGet,
                    PackageId = spec.Id,
                    Source = spec.Source,
                    TargetVersion = spec.Version,
                    Reason = "Missing WinGet package declared in hangar.toml",
                    WinGetSpec = spec
                });
                continue;
            }

            matchedActualIds.Add(installed.Id);
            if (!string.IsNullOrWhiteSpace(spec.Version) &&
                !VersionsEqual(installed.CurrentVersion, spec.Version))
            {
                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.ChangeVersion,
                    Provider = PackageProviderKind.WinGet,
                    PackageId = spec.Id,
                    Source = spec.Source,
                    CurrentVersion = installed.CurrentVersion,
                    TargetVersion = spec.Version,
                    Reason = $"Pinned WinGet version mismatch ({installed.CurrentVersion} -> {spec.Version})",
                    WinGetSpec = spec
                });
            }
            else
            {
                unchanged.Add(installed.Id);
            }
        }

        // 2. Scoop apps
        foreach (var spec in desired.Scoop)
        {
            var installed = FindInstalled(actualByComposite, actualByProviderAndId, PackageProviderKind.Scoop, spec.Name, spec.Bucket);
            if (installed is null)
            {
                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.Install,
                    Provider = PackageProviderKind.Scoop,
                    PackageId = spec.Name,
                    Source = spec.Bucket,
                    TargetVersion = spec.Version,
                    Reason = $"Missing Scoop app '{spec.Bucket}/{spec.Name}' declared in hangar.toml",
                    ScoopSpec = spec
                });
                continue;
            }

            matchedActualIds.Add(installed.Id);
            if (!string.IsNullOrWhiteSpace(spec.Version) &&
                !VersionsEqual(installed.CurrentVersion, spec.Version))
            {
                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.ChangeVersion,
                    Provider = PackageProviderKind.Scoop,
                    PackageId = spec.Name,
                    Source = spec.Bucket,
                    CurrentVersion = installed.CurrentVersion,
                    TargetVersion = spec.Version,
                    Reason = $"Pinned Scoop version mismatch ({installed.CurrentVersion} -> {spec.Version})",
                    ScoopSpec = spec
                });
            }
            else
            {
                unchanged.Add(installed.Id);
            }
        }

        // 3. Portable / GitHub / GitLab apps
        foreach (var spec in desired.Portable)
        {
            if (IsStaleScoopCompanionEntry(spec))
            {
                continue;
            }

            string sanitizedId = PackageKey.SanitizePortableAppId(spec.Id);
            var installed =
                FindInstalled(actualByComposite, actualByProviderAndId, PackageProviderKind.Portable, spec.Id, spec.Source)
                ?? FindInstalled(actualByComposite, actualByProviderAndId, PackageProviderKind.Portable, sanitizedId, spec.Source);

            if (installed is null)
            {
                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.Install,
                    Provider = PackageProviderKind.Portable,
                    PackageId = spec.Id,
                    Source = spec.Source,
                    TargetVersion = spec.Version,
                    Reason = $"Missing portable app '{spec.Id}' ({spec.Repo}) declared in hangar.toml",
                    PortableSpec = spec
                });
                continue;
            }

            matchedActualIds.Add(installed.Id);
            bool versionDiffers = !string.IsNullOrWhiteSpace(spec.Version) &&
                                  !VersionsEqual(installed.CurrentVersion, spec.Version);

            if (versionDiffers)
            {
                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.ChangeVersion,
                    Provider = PackageProviderKind.Portable,
                    PackageId = spec.Id,
                    Source = spec.Source,
                    CurrentVersion = installed.CurrentVersion,
                    TargetVersion = spec.Version,
                    Reason = $"Pinned portable version mismatch ({installed.CurrentVersion} -> {spec.Version})",
                    PortableSpec = spec
                });
            }
            else if (HasPortableMetadataDrift(spec, installed, actual))
            {
                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.SyncPortableMetadata,
                    Provider = PackageProviderKind.Portable,
                    PackageId = spec.Id,
                    Source = spec.Source,
                    CurrentVersion = installed.CurrentVersion,
                    TargetVersion = installed.CurrentVersion,
                    Reason = "Shims, persist paths, shortcuts, or asset match rules drifted from hangar.toml",
                    PortableSpec = spec,
                    Warning = HasPersistDrift(spec, installed, actual)
                        ? $"The changed persist list of '{spec.Id}' is NOT applied to the installed version; its files stay where they are."
                        : null
                });
            }
            else
            {
                unchanged.Add(installed.Id);
            }
        }

        // 4. Unmanaged packages (installed on machine but absent from hangar.toml)
        var scoopCompanionKeys = GetScoopCompanionKeys(actual);
        var unmanaged = actual.InstalledPackages
            .Where(p => !matchedActualIds.Contains(p.Id) && !scoopCompanionKeys.Contains(p.Id))
            .OrderBy(p => p.Provider)
            .ThenBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (desired.Settings.PruneUnmanagedPackages)
        {
            // Packages that export cannot declare must not be pruned, or export followed by apply would remove them.
            // Uninstalling a Scoop app removes it for every bucket, so it is planned once and never for a declared name.
            var keptScoopNames = desired.Scoop.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var extra in unmanaged.Where(p => !IsSystemRegisteredProgram(p) && !IsLocalOnlyPortable(p)))
            {
                // An unmatched ARP\ or MSIX\ id may mean any of the listed programs, now shown under its catalog id.
                if (extra.Provider == PackageProviderKind.WinGet && unmatchedSystemIds.Count > 0 ||
                    extra.Provider == PackageProviderKind.Scoop && !keptScoopNames.Add(extra.PackageId))
                {
                    continue;
                }

                actions.Add(new RehydrationAction
                {
                    Kind = RehydrationActionKind.Remove,
                    Provider = extra.Provider,
                    PackageId = extra.PackageId,
                    Source = extra.Source,
                    CurrentVersion = extra.CurrentVersion,
                    Reason = "Package is not declared in hangar.toml and prune_unmanaged_packages = true"
                });
            }
        }

        // 5. Optional OS-level DSC blocks (delegated to winget configure)
        foreach (var dsc in desired.Dsc)
        {
            actions.Add(new RehydrationAction
            {
                Kind = RehydrationActionKind.ApplyDsc,
                Provider = PackageProviderKind.WinGet,
                PackageId = dsc.Name,
                Source = "dsc",
                Reason = $"Apply winget configure DSC file '{dsc.ConfigurationFile}'",
                DscSpec = dsc
            });
        }

        string pruneNote = desired.Settings.PruneUnmanagedPackages ? " No WinGet package is pruned until then." : string.Empty;
        return new RehydrationPlan(actions, unchanged, unmanaged)
        {
            Warnings =
            [
                .. unmatchedSystemIds.Select(id =>
                    $"'{id}' is not a WinGet catalog id and matches no installed program. Replace it with the id that 'hangar list -p winget' shows.{pruneNote}"),
                .. actions.Where(a => a.Warning is not null).Select(a => a.Warning!)
            ]
        };
    }

    public static HangarManifest ExportFromSnapshot(
        MachineStateSnapshot snapshot,
        HangarManifestSettings? settings = null,
        string? machineName = null)
    {
        var winget = new List<WinGetManifestPackage>();
        var scoop = new List<ScoopManifestPackage>();
        var portable = new List<PortableManifestPackage>();
        var scoopCompanionKeys = GetScoopCompanionKeys(snapshot);

        foreach (var pkg in snapshot.InstalledPackages)
        {
            if (scoopCompanionKeys.Contains(pkg.Id) || IsSystemRegisteredProgram(pkg) || IsLocalOnlyPortable(pkg))
            {
                continue;
            }

            switch (pkg.Provider)
            {
                case PackageProviderKind.WinGet:
                    winget.Add(new WinGetManifestPackage
                    {
                        Id = pkg.PackageId,
                        Source = string.IsNullOrWhiteSpace(pkg.Source) ? "winget" : pkg.Source,
                        Version = pkg.PinnedVersion,
                        Scope = pkg.InstallScope,
                        CustomArgs = pkg.CustomArgs
                    });
                    break;

                case PackageProviderKind.Scoop:
                    scoop.Add(new ScoopManifestPackage
                    {
                        Bucket = string.IsNullOrWhiteSpace(pkg.Source) ? "main" : pkg.Source,
                        Name = pkg.PackageId,
                        Version = pkg.PinnedVersion
                    });
                    break;

                case PackageProviderKind.Portable:
                    var shims = snapshot.ShimsByPackageId.TryGetValue(pkg.Id, out var sList)
                        ? sList.Select(s => new ShimDefinition(s.ShimName, s.TargetRelativePath, s.DefaultArgs, s.Subsystem)).ToList()
                        : [];

                    var persist = snapshot.PersistByPackageId.TryGetValue(pkg.Id, out var pList)
                        ? pList.Select(p => p.RelativePath).ToList()
                        : [];

                    var shortcuts = snapshot.ShortcutsByPackageId.TryGetValue(pkg.Id, out var scList)
                        ? scList.Select(sc => new ShortcutDefinition(sc.ShortcutName, sc.TargetRelativePath, sc.Arguments, sc.IconRelativePath)).ToList()
                        : [];

                    portable.Add(new PortableManifestPackage
                    {
                        Id = pkg.PackageId,
                        Repo = pkg.RepoUrl!,
                        Source = string.IsNullOrWhiteSpace(pkg.Source) ? "github" : pkg.Source,
                        Version = pkg.PinnedVersion,
                        AssetMatch = pkg.AssetMatchRule,
                        AssetMatchMode = pkg.AssetMatchMode,
                        StripRoot = pkg.StripRoot,
                        Shims = shims,
                        Persist = persist,
                        Shortcuts = shortcuts
                    });
                    break;
            }
        }

        return new HangarManifest
        {
            SchemaVersion = 1,
            MachineName = machineName ?? Environment.MachineName,
            Settings = settings ?? new HangarManifestSettings(),
            WinGet = winget,
            Scoop = scoop,
            Portable = portable
        };
    }

    /// <summary>
    /// Portable apps that <see cref="ExportFromSnapshot"/> leaves out because no repository or URL is known to install them from.
    /// </summary>
    public static IReadOnlyList<InstalledPackageRecord> GetLocalOnlyPackages(MachineStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var scoopCompanionKeys = GetScoopCompanionKeys(snapshot);
        return snapshot.InstalledPackages
            .Where(p => IsLocalOnlyPortable(p) && !scoopCompanionKeys.Contains(p.Id))
            .OrderBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsLocalOnlyPortable(InstalledPackageRecord pkg) =>
        pkg.Provider == PackageProviderKind.Portable && string.IsNullOrWhiteSpace(pkg.RepoUrl);

    /// <summary>Entries WinGet lists from Add/Remove Programs or MSIX registrations; no catalog can reinstall them.</summary>
    private static bool IsSystemRegisteredProgram(InstalledPackageRecord pkg) =>
        pkg.Provider == PackageProviderKind.WinGet && IsSystemRegisteredId(pkg.PackageId);

    private static bool IsSystemRegisteredId(string wingetId) =>
        wingetId.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) ||
        wingetId.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Keys of the portable rows that hold the files of Scoop apps installed by Hangar: "scoop-{name}" without a repository.
    /// Their source is not compared, because an app can move between buckets.
    /// The Scoop row stands for both, and uninstalling it removes both.
    /// </summary>
    private static HashSet<string> GetScoopCompanionKeys(MachineStateSnapshot snapshot)
    {
        var companionIds = snapshot.InstalledPackages
            .Where(p => p.Provider == PackageProviderKind.Scoop)
            .Select(p => PackageKey.SanitizePortableAppId(ScoopCompanionPrefix + p.PackageId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return snapshot.InstalledPackages
            .Where(p => IsLocalOnlyPortable(p) && companionIds.Contains(p.PackageId))
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Exports up to v0.1.2 also wrote the companion row as [[portable]] with its own ID as repository, which can never be installed.
    /// </summary>
    private static bool IsStaleScoopCompanionEntry(PortableManifestPackage spec) =>
        spec.Id.StartsWith(ScoopCompanionPrefix, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(spec.Repo, spec.Id, StringComparison.OrdinalIgnoreCase);

    private static bool HasPortableMetadataDrift(
        PortableManifestPackage desired,
        InstalledPackageRecord installed,
        MachineStateSnapshot actual)
    {
        if (!string.Equals(desired.AssetMatch ?? string.Empty, installed.AssetMatchRule ?? string.Empty, StringComparison.Ordinal) ||
            desired.AssetMatchMode != installed.AssetMatchMode)
        {
            return true;
        }

        if (desired.StripRoot.HasValue && desired.StripRoot.Value != installed.StripRoot)
        {
            return true;
        }

        var actualShims = actual.ShimsByPackageId.TryGetValue(installed.Id, out var sh) ? sh : [];
        var desiredShimSet = desired.Shims
            .Select(s => $"{HangarPaths.NormalizeShimName(s.Name)}|{NormalizeRelPath(s.TargetRelativePath)}|{s.DefaultArgs ?? string.Empty}|{s.Subsystem}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualShimSet = actualShims
            .Select(s => $"{HangarPaths.NormalizeShimName(s.ShimName)}|{NormalizeRelPath(s.TargetRelativePath)}|{s.DefaultArgs ?? string.Empty}|{s.Subsystem}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!desiredShimSet.SetEquals(actualShimSet))
        {
            return true;
        }

        if (HasPersistDrift(desired, installed, actual))
        {
            return true;
        }

        var actualShortcuts = actual.ShortcutsByPackageId.TryGetValue(installed.Id, out var sc) ? sc : [];
        var desiredShortcutSet = desired.Shortcuts
            .Select(s => $"{s.Name.Trim()}|{NormalizeRelPath(s.TargetRelativePath)}|{s.Arguments ?? string.Empty}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualShortcutSet = actualShortcuts
            .Select(s => $"{s.ShortcutName.Trim()}|{NormalizeRelPath(s.TargetRelativePath)}|{s.Arguments ?? string.Empty}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return !desiredShortcutSet.SetEquals(actualShortcutSet);
    }

    private static bool HasPersistDrift(PortableManifestPackage desired, InstalledPackageRecord installed, MachineStateSnapshot actual)
    {
        var actualPersist = actual.PersistByPackageId.TryGetValue(installed.Id, out var pm) ? pm : [];
        return !desired.Persist.Select(NormalizeRelPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(actualPersist.Select(p => NormalizeRelPath(p.RelativePath)));
    }

    private static InstalledPackageRecord? FindInstalled(
        Dictionary<string, InstalledPackageRecord> byComposite,
        Dictionary<string, InstalledPackageRecord> byProviderAndId,
        PackageProviderKind provider,
        string packageId,
        string? source)
    {
        if (!string.IsNullOrWhiteSpace(source) &&
            byComposite.TryGetValue(MakeLookupKey(provider, packageId, source), out var exact))
        {
            return exact;
        }

        return byProviderAndId.TryGetValue(MakeLookupKey(provider, packageId, null), out var fallback)
            ? fallback
            : null;
    }

    private static string MakeLookupKey(PackageProviderKind provider, string packageId, string? source) =>
        string.IsNullOrWhiteSpace(source)
            ? $"{provider.ToDbValue()}|{packageId.Trim()}"
            : $"{provider.ToDbValue()}|{source.Trim()}|{packageId.Trim()}";

    private static string NormalizeRelPath(string path) =>
        path.Trim().Replace('/', '\\').Trim('\\');

    public static bool VersionsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        string a = TrimVersionPrefix(left);
        string b = TrimVersionPrefix(right);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimVersionPrefix(string version)
    {
        string trimmed = version.Trim();
        if (trimmed.Length > 1 && (trimmed[0] is 'v' or 'V') && char.IsDigit(trimmed[1]))
        {
            return trimmed[1..];
        }

        return trimmed;
    }
}
