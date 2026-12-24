using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly DialogService _dialogService;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    public bool IsElevated => PrivilegeService.IsCurrentProcessElevated();
    public bool CanRestartAsAdmin => !IsElevated;

    public ObservableCollection<PackageUpdateInfo> Updates { get; } = [];
    public event Action<int>? UpdateCountChanged;

    public UpdatesViewModel(PackageOrchestrator orchestrator, DialogService dialogService)
    {
        _orchestrator = orchestrator;
        _dialogService = dialogService;
        Updates.CollectionChanged += (_, _) => UpdateCountChanged?.Invoke(Updates.Count);
        StatusText = HangarLocalizer.Get("Updates.StatusInitial");
        HangarLocalizer.LanguageChanged += () =>
        {
            if (!IsBusy)
            {
                StatusText = Updates.Count > 0
                    ? HangarLocalizer.Format("Updates.StatusFound", Updates.Count)
                    : HangarLocalizer.Get("Updates.StatusInitial");
            }
        };
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = HangarLocalizer.Get("Updates.StatusChecking");
        try
        {
            var items = await _orchestrator.CheckAllUpdatesAsync(cancellationToken: cancellationToken);
            Updates.Clear();
            foreach (var u in items)
            {
                Updates.Add(u);
            }

            StatusText = Updates.Count == 0
                ? HangarLocalizer.Get("Updates.StatusUpToDate")
                : HangarLocalizer.Format("Updates.StatusFound", Updates.Count);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Updates.StatusCheckFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UpgradeSingleAsync(PackageUpdateInfo? item, CancellationToken cancellationToken)
    {
        if (item is null)
        {
            return;
        }

        IsBusy = true;
        StatusText = HangarLocalizer.Format("Updates.StatusUpgrading", item.DisplayName, item.InstalledVersion, item.AvailableVersion);
        try
        {
            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var res = await _orchestrator.UpgradeAsync(item.Provider, new PackageUpgradeRequest
            {
                PackageId = item.PackageId,
                Source = item.Source,
                ConfirmedMotwRemoval = true
            }, progress, cancellationToken);

            if (res.DeferredSwap && res.LockingProcesses is { Count: > 0 })
            {
                bool closeNow = await _dialogService.ConfirmCloseLockingProcessesAsync(item.DisplayName, res.LockingProcesses);
                if (closeNow)
                {
                    res = await _orchestrator.UpgradeAsync(item.Provider, new PackageUpgradeRequest
                    {
                        PackageId = item.PackageId,
                        Source = item.Source,
                        ForceCloseLockingProcesses = true,
                        ConfirmedMotwRemoval = true
                    }, progress, cancellationToken);
                }
            }

            if (!res.Succeeded && item.Provider == PackageProviderKind.WinGet)
            {
                bool retryInteractive = await _dialogService.ConfirmInteractiveWinGetRetryAsync(
                    item.DisplayName,
                    res.Message ?? "InstallError");
                if (retryInteractive)
                {
                    res = await _orchestrator.UpgradeAsync(item.Provider, new PackageUpgradeRequest
                    {
                        PackageId = item.PackageId,
                        Source = item.Source,
                        Interactive = true,
                        ConfirmedMotwRemoval = true
                    }, progress, cancellationToken);
                }
            }

            StatusText = res.Message ?? HangarLocalizer.Get("Updates.StatusUpgradeDone");
            if (res.Succeeded && !res.DeferredSwap)
            {
                Updates.Remove(item);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void RestartAsAdmin()
    {
        var result = App.MainWindowInstance?.TryRestartAsAdministrator("updates", autoUpgradeWinGet: false);
        if (result is null)
        {
            return;
        }

        if (result.Outcome == ElevationLaunchOutcome.CancelledByUser)
        {
            StatusText = HangarLocalizer.Get("Privilege.Cancelled");
        }
        else if (result.Outcome == ElevationLaunchOutcome.Failed)
        {
            StatusText = HangarLocalizer.Format("Privilege.Failed", result.ErrorMessage ?? "Unknown error");
        }
    }

    public async Task RunPostElevationUpgradeAllAsync(CancellationToken cancellationToken = default)
    {
        await CheckUpdatesAsync(cancellationToken);
        var snapshot = Updates.Where(u => !u.IsPinned).ToList();
        foreach (var item in snapshot)
        {
            await UpgradeSingleAsync(item, cancellationToken);
        }
    }

    [RelayCommand]
    private async Task UpgradeAllAsync(CancellationToken cancellationToken)
    {
        var snapshot = Updates.Where(u => !u.IsPinned).ToList();
        if (snapshot.Count == 0)
        {
            return;
        }

        int winGetCount = snapshot.Count(u => u.Provider == PackageProviderKind.WinGet);
        if (!IsElevated && winGetCount > 0)
        {
            var choice = await _dialogService.ConfirmElevateForWinGetUpdatesAsync(winGetCount);
            if (choice == BatchElevationChoice.Cancel)
            {
                return;
            }

            if (choice == BatchElevationChoice.RestartAsAdmin)
            {
                var launch = App.MainWindowInstance?.TryRestartAsAdministrator("updates", autoUpgradeWinGet: true);
                if (launch?.Outcome == ElevationLaunchOutcome.Launched)
                {
                    return;
                }

                StatusText = launch?.Outcome == ElevationLaunchOutcome.CancelledByUser
                    ? HangarLocalizer.Get("Privilege.Cancelled")
                    : HangarLocalizer.Format("Privilege.Failed", launch?.ErrorMessage ?? "Unknown error");
                return;
            }
        }

        foreach (var item in snapshot)
        {
            await UpgradeSingleAsync(item, cancellationToken);
        }
    }
}
