using Hangar.Core.Declarative;
using Hangar.Core.Domain;
using Microsoft.Management.Deployment;
using PackageInstallScope = Hangar.Core.Domain.PackageInstallScope;

namespace Hangar.Providers.WinGet;

/// <summary>What an install or upgrade achieved. <see cref="Version"/> is the version that is installed now, if it is known.</summary>
public sealed record WinGetOutcome(bool Succeeded, string? Version, string? Message, bool IsPermanentFailure = false);

/// <summary>The status fields of a WinGet InstallResult.</summary>
public sealed record WinGetInstallStatus(InstallResultStatus Status, uint InstallerErrorCode = 0, int ExtendedErrorCode = 0);

/// <summary>An installed program: the catalog id it correlates to and its own ARP\ or MSIX\ id, which are equal without a correlation.</summary>
public sealed record WinGetInstalledEntry(string CatalogId, string LocalId, string? Version);

/// <summary>
/// The decisions the WinGet provider takes on COM results. They use no COM objects, so they can be tested without a WinGet server.
/// </summary>
public static class WinGetDecisions
{
    private const uint InstallerCancelledByUser = 1602;
    private const uint ElevationDeclined = 1223;
    private const int ElevationDeclinedHResult = unchecked((int)0x800704C7);
    private const int InstallCancelledByUserHResult = unchecked((int)0x8A15010C);
    private const int ListedVersions = 5;

    public static WinGetOutcome MapInstall(
        WinGetInstallStatus result,
        string packageId,
        string? requestedVersion,
        string? defaultVersion,
        PackageInstallScope scope)
    {
        switch (result.Status)
        {
            case InstallResultStatus.Ok:
                string version = requestedVersion ?? defaultVersion ?? "latest";
                return new WinGetOutcome(true, version, $"Installed {packageId} ({version}) via WinGet COM.");
            case InstallResultStatus.NoApplicableInstallers:
                string current = scope == PackageInstallScope.Machine ? "machine" : "user";
                string other = scope == PackageInstallScope.Machine ? "user" : "machine";
                return new WinGetOutcome(
                    false,
                    null,
                    $"{FormatFailure("install", result)}. {packageId} has no installer for this computer with {current} scope; try `--scope {other}`.",
                    IsPermanentFailure: true);
            default:
                return new WinGetOutcome(false, null, FormatFailure("install", result), IsPermanent(result));
        }
    }

    public static WinGetOutcome MapUpgrade(
        WinGetInstallStatus result,
        string packageId,
        string? targetVersion,
        string? installedVersion,
        string? availableVersion,
        bool isUpdateAvailable)
    {
        if (result.Status == InstallResultStatus.Ok)
        {
            string version = targetVersion ?? availableVersion ?? installedVersion ?? "latest";
            return new WinGetOutcome(true, version, $"Upgraded {packageId} to {version} via WinGet COM.");
        }

        if (result.Status != InstallResultStatus.NoApplicableUpgrade)
        {
            return new WinGetOutcome(false, installedVersion, FormatFailure("upgrade", result), IsPermanent(result));
        }

        // Nothing ran, so this is only a success when the wanted version is already there.
        bool alreadyInstalled = MachineStateDiffEngine.VersionsEqual(installedVersion, targetVersion ?? availableVersion) &&
                                (targetVersion is not null || !isUpdateAvailable);
        return alreadyInstalled
            ? new WinGetOutcome(true, installedVersion, $"{packageId} {installedVersion} is already up to date.")
            : new WinGetOutcome(
                false,
                installedVersion,
                $"{FormatFailure("upgrade", result)}. WinGet cannot change {packageId} from {installedVersion ?? "its installed version"} to " +
                $"{targetVersion ?? availableVersion ?? "a newer version"}: it is not newer, or its installer has another type or scope. " +
                "Uninstall the package first to install that version.",
                IsPermanentFailure: true);
    }

    /// <summary>Index of the requested version in <paramref name="availableVersions"/>, or null when the catalog does not have it.</summary>
    public static int? FindVersion(string requestedVersion, IReadOnlyList<string> availableVersions)
    {
        for (int i = 0; i < availableVersions.Count; i++)
        {
            if (MachineStateDiffEngine.VersionsEqual(requestedVersion, availableVersions[i]))
            {
                return i;
            }
        }

        return null;
    }

    public static string DescribeMissingVersion(string packageId, string requestedVersion, IReadOnlyList<string> availableVersions)
    {
        string available = availableVersions.Count == 0
            ? "none"
            : string.Join(", ", availableVersions.Take(ListedVersions)) + (availableVersions.Count > ListedVersions ? ", ..." : string.Empty);
        return $"WinGet package '{packageId}' has no version {requestedVersion}. Available versions: {available}.";
    }

    public static (string? Additional, string? Replacement) MapInstallerArguments(PackageInstallRequest request) =>
        (string.IsNullOrWhiteSpace(request.CustomArgs) ? null : request.CustomArgs,
         string.IsNullOrWhiteSpace(request.OverrideArgs) ? null : request.OverrideArgs);

    /// <summary>
    /// Hangar's row for a live package. An id can be tracked under several sources, and rows written before Hangar listed
    /// catalog ids are stored under the ARP\ or MSIX\ id.
    /// </summary>
    public static InstalledPackageRecord? FindTracked(
        ILookup<string, InstalledPackageRecord> tracked,
        string packageId,
        string? localId,
        string source)
    {
        var rows = tracked[packageId].ToList();
        if (rows.Count == 0 && localId is not null)
        {
            rows = tracked[localId].ToList();
        }

        return rows.Find(p => string.Equals(p.Source, source, StringComparison.OrdinalIgnoreCase)) ?? rows.FirstOrDefault();
    }

    /// <summary>The row after an upgrade. It keeps what the user chose at install time; a pin moves to the version that was installed on request.</summary>
    public static InstalledPackageRecord MergeUpgrade(
        InstalledPackageRecord? existing,
        string packageId,
        string displayName,
        string source,
        string version,
        string? targetVersion) => new()
        {
            Id = PackageKey.Create(PackageProviderKind.WinGet, packageId, source),
            Provider = PackageProviderKind.WinGet,
            PackageId = packageId,
            DisplayName = displayName,
            Source = source,
            CurrentVersion = version,
            PinnedVersion = targetVersion is null && string.IsNullOrWhiteSpace(existing?.PinnedVersion) ? null : version,
            InstallScope = existing?.InstallScope ?? PackageInstallScope.User,
            CustomArgs = existing?.CustomArgs,
            InstalledAtUtc = existing?.InstalledAtUtc ?? DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

    /// <summary>Picks the program to uninstall, or explains why there is none. Never guesses between several.</summary>
    public static (WinGetInstalledEntry? Target, string? Problem) SelectUninstallTarget(string requestedId, IReadOnlyList<WinGetInstalledEntry> matches)
    {
        var exact = matches.FirstOrDefault(m => string.Equals(m.LocalId, requestedId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null || matches.Count == 1)
        {
            return (exact ?? matches[0], null);
        }

        return matches.Count == 0
            ? (null, $"WinGet package '{requestedId}' is not installed.")
            : (null, $"'{requestedId}' matches {matches.Count} installed programs. Uninstall one of them by its own id: " +
                     $"{string.Join(", ", matches.Select(m => $"'{m.LocalId}'"))}.");
    }

    public static void EnsureConnected(ConnectResultStatus status, int extendedErrorCode, string catalog)
    {
        if (status != ConnectResultStatus.Ok)
        {
            string code = extendedErrorCode == 0 ? string.Empty : $" (0x{extendedErrorCode:X8})";
            throw new InvalidOperationException($"Unable to connect to the WinGet {catalog}: {status}{code}.");
        }
    }

    public static void EnsureFound(FindPackagesResultStatus status)
    {
        if (status != FindPackagesResultStatus.Ok)
        {
            throw new InvalidOperationException($"WinGet package query failed: {status}.");
        }
    }

    private static bool IsPermanent(WinGetInstallStatus result) =>
        result.Status is InstallResultStatus.BlockedByPolicy
            or InstallResultStatus.PackageAgreementsNotAccepted
            or InstallResultStatus.InvalidOptions
            or InstallResultStatus.NoApplicableInstallers ||
        result.InstallerErrorCode is InstallerCancelledByUser or ElevationDeclined ||
        result.ExtendedErrorCode is ElevationDeclinedHResult or InstallCancelledByUserHResult;

    private static string FormatFailure(string operation, WinGetInstallStatus result)
    {
        var details = new List<string>(2);
        if (result.InstallerErrorCode != 0)
        {
            details.Add($"InstallerExitCode={result.InstallerErrorCode}");
        }

        if (result.ExtendedErrorCode != 0)
        {
            details.Add($"0x{result.ExtendedErrorCode:X8}");
        }

        return details.Count > 0
            ? $"WinGet COM {operation} failed: {result.Status} ({string.Join(", ", details)})"
            : $"WinGet COM {operation} failed: {result.Status}";
    }
}
