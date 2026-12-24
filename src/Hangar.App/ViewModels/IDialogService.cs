namespace Hangar.App.ViewModels;

public enum BatchElevationChoice
{
    RestartAsAdmin,
    ContinueStandard,
    Cancel
}

/// <summary>The questions view models ask. Without an answer nothing is changed.</summary>
public interface IDialogService
{
    Task<bool> ConfirmMotwRemovalAsync(string packageName, string? sourceDescription = null);

    Task<bool> ConfirmCloseLockingProcessesAsync(string appName, IReadOnlyList<string> processes);

    Task<bool> ConfirmUninstallAsync(string packageName, string consequence);

    Task<bool> ConfirmApplyPlanAsync(string changes, int removalCount);

    Task<bool> ConfirmOverwriteAsync(string path, string consequence);

    Task<BatchElevationChoice> ConfirmElevateForWinGetUpdatesAsync(int winGetUpdateCount);

    Task<bool> ConfirmInteractiveWinGetRetryAsync(string packageName, string errorDetails);
}
