using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;

namespace Hangar.App.ViewModels;

public sealed partial class UpdatesViewModel : PageViewModel
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly IDialogService _dialogService;
    private readonly IShellService _shell;
    private readonly List<PackageChange> _changesSinceCheck = [];

    public bool IsElevated => _shell.IsElevated;
    public bool CanRestartAsAdmin => !IsElevated;

    public ObservableCollection<PackageUpdateInfo> Updates { get; } = [];
    public event Action<int>? UpdateCountChanged;

    public UpdatesViewModel(
        PackageOrchestrator orchestrator,
        IDialogService dialogService,
        IShellService shell,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        _orchestrator = orchestrator;
        _dialogService = dialogService;
        _shell = shell;
        operations.PackagesChanged += change =>
        {
            if (change is not null)
            {
                _changesSinceCheck.Add(change);
                ApplyChange(change);
            }
        };
        Updates.CollectionChanged += (_, _) => UpdateCountChanged?.Invoke(Updates.Count);
        StatusText = HangarLocalizer.Get("Updates.StatusInitial");
        HangarLocalizer.LanguageChanged += () =>
        {
            if (!IsBusy)
            {
                StatusText = Updates.Count > 0 ? DescribeList() : HangarLocalizer.Get("Updates.StatusInitial");
            }
        };
    }

    /// <summary>Takes over the result of a check made in the background, unless the list is in use.</summary>
    public void ApplyDiscoveredUpdates(ProviderResults<PackageUpdateInfo> found)
    {
        if (!IsBusy && Operations.IsIdle)
        {
            Show(found);
        }
    }

    private void Show(ProviderResults<PackageUpdateInfo> found)
    {
        Updates.Clear();
        foreach (var u in found.Items)
        {
            Updates.Add(u);
        }

        foreach (var change in _changesSinceCheck)
        {
            ApplyChange(change);
        }

        WarningText = Describe(found.Failures);
        StatusText = DescribeList();
    }

    private void ApplyChange(PackageChange change)
    {
        for (int i = Updates.Count - 1; i >= 0; i--)
        {
            var row = Updates[i];
            if (row.Provider != change.Provider || !string.Equals(row.PackageId, change.PackageId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (change.InstalledVersion is null || change.InstalledVersion == row.AvailableVersion)
            {
                Updates.RemoveAt(i);
            }
            else if (change.InstalledVersion != row.InstalledVersion)
            {
                Updates[i] = row with { InstalledVersion = change.InstalledVersion };
            }
        }
    }

    private string DescribeList() => HasWarning
        ? HangarLocalizer.Format("Updates.StatusIncomplete", Updates.Count)
        : Updates.Count == 0
            ? HangarLocalizer.Get("Updates.StatusUpToDate")
            : HangarLocalizer.Format("Updates.StatusFound", Updates.Count);

    [RelayCommand]
    private Task CheckUpdatesAsync() => RunAsync("Updates.StatusCheckFailed", async () =>
    {
        StatusText = HangarLocalizer.Get("Updates.StatusChecking");
        _changesSinceCheck.Clear();
        Show(await _orchestrator.CheckAllUpdatesDetailedAsync());
    });

    [RelayCommand]
    private Task UpgradeSingleAsync(PackageUpdateInfo item) =>
        RunOperationAsync("Updates.StatusUpgradeFailed", () => UpgradeAsync(item));

    private async Task UpgradeAsync(PackageUpdateInfo item)
    {
        StatusText = HangarLocalizer.Format("Updates.StatusUpgrading", item.DisplayName, item.InstalledVersion, item.AvailableVersion);
        var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
        var request = new PackageUpgradeRequest
        {
            PackageId = item.PackageId,
            Source = item.Source,
            ConfirmedMotwRemoval = true
        };
        var res = await _orchestrator.UpgradeAsync(item.Provider, request, progress);

        if (res.DeferredSwap && res.LockingProcesses is { Count: > 0 } &&
            await _dialogService.ConfirmCloseLockingProcessesAsync(item.DisplayName, res.LockingProcesses))
        {
            res = await _orchestrator.UpgradeAsync(item.Provider, request with { ForceCloseLockingProcesses = true }, progress);
        }

        if (!res.Succeeded &&
            item.Provider == PackageProviderKind.WinGet &&
            await _dialogService.ConfirmInteractiveWinGetRetryAsync(item.DisplayName, res.Message ?? "InstallError"))
        {
            res = await _orchestrator.UpgradeAsync(item.Provider, request with { Interactive = true }, progress);
        }

        StatusText = res.Message ?? HangarLocalizer.Get("Updates.StatusUpgradeDone");
        ReportInstalled(res, item.AvailableVersion);
        if (res.Succeeded && !res.DeferredSwap)
        {
            Updates.Remove(item);
        }
    }

    [RelayCommand]
    private Task RestartAsAdminAsync() => RunOperationAsync("Privilege.Failed", () =>
    {
        StatusText = ElevationText.ForFailure(_shell.RestartAsAdministrator("updates", autoUpgradeWinGet: false)) ?? StatusText;
        return Task.CompletedTask;
    });

    public async Task RunPostElevationUpgradeAllAsync()
    {
        await CheckUpdatesAsync();
        await RunOperationAsync("Updates.StatusUpgradeFailed", () => UpgradeEachAsync(Updates.Where(u => !u.IsPinned).ToList()));
    }

    [RelayCommand]
    private async Task UpgradeAllAsync()
    {
        var snapshot = Updates.Where(u => !u.IsPinned).ToList();
        if (snapshot.Count == 0)
        {
            return;
        }

        await RunOperationAsync("Updates.StatusUpgradeFailed", async () =>
        {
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
                    StatusText = ElevationText.ForFailure(_shell.RestartAsAdministrator("updates", autoUpgradeWinGet: true)) ?? StatusText;
                    return;
                }
            }

            await UpgradeEachAsync(snapshot);
        });
    }

    private async Task UpgradeEachAsync(IReadOnlyList<PackageUpdateInfo> items)
    {
        foreach (var item in items)
        {
            await UpgradeAsync(item);
        }
    }
}
