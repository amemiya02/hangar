using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;

namespace Hangar.App.ViewModels;

/// <summary>
/// Runs the commands of a page. An exception that leaves a command would close the app, so it ends up in the status line.
/// Commands take no cancellation token: the toolkit cancels a running command as soon as the same command is started again.
/// </summary>
public abstract partial class PageViewModel(PackageOperations operations, AuditLogger auditLogger) : ObservableObject
{
    private int _runningCommands;

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    /// <summary>What the page could not read, or did not do although it was asked to.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    public partial string WarningText { get; protected set; } = string.Empty;

    public bool HasWarning => WarningText.Length > 0;

    public PackageOperations Operations { get; } = operations;

    /// <param name="failureKey">Resource string for a failure; {0} is the reason.</param>
    /// <param name="report">Where the failure is shown, if not in <see cref="StatusText"/>.</param>
    protected async Task RunAsync(string failureKey, Func<Task> work, Action<string>? report = null)
    {
        _runningCommands++;
        IsBusy = true;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            Report(HangarLocalizer.Format(failureKey, Describe(ex)), report);
        }
        finally
        {
            IsBusy = --_runningCommands > 0;
        }
    }

    /// <summary>For work that changes packages or ends the app: refused while another operation runs.</summary>
    protected async Task RunOperationAsync(string failureKey, Func<Task> work, Action<string>? report = null)
    {
        if (!Operations.TryBegin())
        {
            Report(HangarLocalizer.Get("Common.OperationRunning"), report);
            return;
        }

        try
        {
            await RunAsync(failureKey, work, report);
        }
        finally
        {
            Operations.End();
        }
    }

    /// <param name="version">The version that is installed now, if the result does not say so.</param>
    protected void ReportInstalled(PackageOperationResult result, string? version = null)
    {
        if (result.Succeeded && !result.DeferredSwap && (result.Version ?? version) is { } installed)
        {
            Operations.ReportChange(new PackageChange(result.Provider, result.PackageId, installed));
        }
        else if (result.Succeeded)
        {
            Operations.ReportChange(null);
        }
    }

    /// <summary>What an install or upgrade came to, including one that waits for a running app.</summary>
    protected static string DescribeResult(PackageOperationResult result, string name, string succeededKey, string failedKey)
    {
        if (result.DeferredSwap)
        {
            return HangarLocalizer.Format(
                result.Succeeded ? "Common.UpdateWaiting" : "Common.AppInUse",
                name,
                string.Join(", ", result.LockingProcesses ?? []));
        }

        return result.Message ?? HangarLocalizer.Get(result.Succeeded ? succeededKey : failedKey);
    }

    /// <summary>Logs an unexpected error and returns its message. A proxy error names the proxy with its password.</summary>
    protected string Describe(Exception exception)
    {
        auditLogger.Logger.Error("Hangar app error {Error}", UserInfo().Replace(exception.ToString(), string.Empty));
        if (exception.InnerException is IncompleteInventoryException incomplete)
        {
            // The message itself recommends a command-line option.
            return HangarLocalizer.Format("Common.InventoryIncomplete", Describe(incomplete.Failures));
        }

        return UserInfo().Replace(exception.Message, string.Empty);
    }

    protected static string Describe(IEnumerable<ProviderFailure> failures) => string.Join(
        Environment.NewLine,
        failures.Distinct().Select(f => UserInfo().Replace(
            f.PackageId is null ? $"{f.Provider}: {f.Message}" : $"{f.Provider}, {f.PackageId}: {f.Message}",
            string.Empty)));

    private void Report(string text, Action<string>? report)
    {
        if (report is null)
        {
            StatusText = text;
        }
        else
        {
            report(text);
        }
    }

    [GeneratedRegex(@"(?<=://)[^/@\s]+@")]
    private static partial Regex UserInfo();
}
