using System.Text.RegularExpressions;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;

namespace Hangar.App.Services;

/// <summary>Checks for package updates outside the Updates page and decides what the tray icon says about the result.</summary>
/// <param name="discovered">Takes the result of every check, on any thread.</param>
/// <param name="notify">Shows a title and a message.</param>
internal sealed partial class PackageUpdateMonitor(
    PackageOrchestrator orchestrator,
    Action<ProviderResults<PackageUpdateInfo>> discovered,
    Action<string, string> notify)
{
    private const string AppName = "Hangar";

    // The user can ask for a check while the hourly one runs.
    private readonly Lock _announcedGate = new();
    private HashSet<(PackageProviderKind, string Id, string Source, string Version)> _announced = [];

    /// <summary>A check the user asked for always answers; one in the background speaks only about updates that are new.</summary>
    public async Task CheckAsync(bool userInitiated, CancellationToken cancellationToken = default)
    {
        if (userInitiated)
        {
            notify(AppName, HangarLocalizer.Get("Updates.StatusChecking"));
        }

        ProviderResults<PackageUpdateInfo> found;
        try
        {
            found = await orchestrator.CheckAllUpdatesDetailedAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // The hourly check goes on after an unexpected error.
            if (userInitiated)
            {
                notify(AppName, HangarLocalizer.Format("Updates.StatusCheckFailed", WithoutCredentials(ex.Message)));
            }

            return;
        }

        discovered(found);
        bool hasNews = Remember(found);
        if (found.Items.Count > 0 && (userInitiated || hasNews))
        {
            string preview = string.Join(", ", found.Items.Take(3).Select(u => u.DisplayName));
            if (found.Items.Count > 3)
            {
                preview += HangarLocalizer.Format("Tray.MoreSuffix", found.Items.Count - 3);
            }

            notify(
                HangarLocalizer.Format(found.Failures.Count > 0 ? "Updates.StatusIncomplete" : "Tray.PkgUpdatesBalloonTitle", found.Items.Count),
                preview);
        }
        else if (userInitiated)
        {
            notify(AppName, found.Failures.Count > 0
                ? HangarLocalizer.Format("Updates.StatusCheckFailed", string.Join(Environment.NewLine, found.Failures.Select(Describe).Distinct()))
                : HangarLocalizer.Get("Updates.StatusUpToDate"));
        }
    }

    /// <summary>
    /// Adds the updates already shown that this check could not confirm or rule out, because their source or package failed.
    /// </summary>
    public static ProviderResults<PackageUpdateInfo> KeepUnchecked(
        ProviderResults<PackageUpdateInfo> found,
        IEnumerable<PackageUpdateInfo> shown) => found with
        {
            Items = found.Items.Concat(shown.Where(row =>
                found.Failures.Any(f => f.Provider == row.Provider && (f.PackageId is null || IsSame(f.PackageId, row.PackageId))) &&
                !found.Items.Any(u => u.Provider == row.Provider && u.Source == row.Source && IsSame(u.PackageId, row.PackageId)))).ToList()
        };

    /// <summary>A proxy error names the proxy with its password.</summary>
    public static string WithoutCredentials(string message) => UserInfo().Replace(message, string.Empty);

    /// <summary>Returns whether an update was found that no earlier check had found.</summary>
    private bool Remember(ProviderResults<PackageUpdateInfo> found)
    {
        var current = found.Items.Select(u => (u.Provider, u.PackageId, u.Source, u.AvailableVersion)).ToHashSet();
        lock (_announcedGate)
        {
            bool hasNews = !current.IsSubsetOf(_announced);
            if (found.Failures.Count > 0)
            {
                // What a failed source had offered is not news when it answers again.
                current.UnionWith(_announced);
            }

            _announced = current;
            return hasNews;
        }
    }

    private static string Describe(ProviderFailure failure) => WithoutCredentials(
        failure.PackageId is null ? $"{failure.Provider}: {failure.Message}" : $"{failure.Provider}, {failure.PackageId}: {failure.Message}");

    private static bool IsSame(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<=://)[^/@\s]+@")]
    private static partial Regex UserInfo();
}
