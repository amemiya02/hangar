using Hangar.Core.Domain;
using Hangar.Core.Orchestration;

namespace Hangar.App.ViewModels;

/// <summary>Upgrades one package while the user is present: offers to close the apps that hold it, or to retry with the installer visible.</summary>
public sealed class PackageUpgrader(PackageOrchestrator orchestrator, IDialogService dialogs)
{
    public async Task<PackageOperationResult> UpgradeAsync(
        PackageProviderKind provider,
        string displayName,
        PackageUpgradeRequest request,
        IProgress<OperationProgress> progress)
    {
        var result = await orchestrator.UpgradeAsync(provider, request, progress);
        if (result.DeferredSwap && result.LockingProcesses is { Count: > 0 } &&
            await dialogs.ConfirmCloseLockingProcessesAsync(displayName, result.LockingProcesses))
        {
            result = await orchestrator.UpgradeAsync(provider, request with { ForceCloseLockingProcesses = true }, progress);
        }

        if (!result.Succeeded &&
            provider == PackageProviderKind.WinGet &&
            await dialogs.ConfirmInteractiveWinGetRetryAsync(displayName, result.Message ?? "InstallError"))
        {
            result = await orchestrator.UpgradeAsync(provider, request with { Interactive = true }, progress);
        }

        return result;
    }
}
