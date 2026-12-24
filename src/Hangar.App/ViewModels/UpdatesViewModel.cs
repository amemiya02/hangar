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
    private readonly PackageUpgrader _upgrader;
    private readonly IShellService _shell;
    private readonly List<PackageChange> _changesSinceCheck = [];

    public bool IsElevated => _shell.IsElevated;
    public bool CanRestartAsAdmin => !IsElevated;

    public ObservableCollection<UpdateItem> Updates { get; } = [];
    public event Action<int>? UpdateCountChanged;

    public UpdatesViewModel(
        PackageOrchestrator orchestrator,
        IDialogService dialogService,
        PackageUpgrader upgrader,
        IShellService shell,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        _orchestrator = orchestrator;
        _dialogService = dialogService;
        _upgrader = upgrader;
        _shell = shell;
        operations.PackagesChanged += change =>
        {
            if (change is not null)
            {
                _changesSinceCheck.Add(change);
                ApplyChange(change);
            }
        };
        Updates.CollectionChanged += (_, _) =>
        {
            UpdateCountChanged?.Invoke(Updates.Count);
            OnPropertyChanged(nameof(CanRetryInteractively));
        };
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
            _changesSinceCheck.Clear();
            Show(found);
        }
    }

    private void Show(ProviderResults<PackageUpdateInfo> found)
    {
        Updates.Clear();
        foreach (var u in found.Items)
        {
            Updates.Add(new UpdateItem(u));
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
            var row = Updates[i].Info;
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
                Updates[i] = new UpdateItem(row with { InstalledVersion = change.InstalledVersion });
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
    private Task UpgradeSingleAsync(UpdateItem item) => RunOperationAsync("Updates.StatusUpgradeFailed", async () =>
    {
        var result = await UpgradeAsync(item.Info, string.Empty, _upgrader.UpgradeAsync);
        StatusText = result.Message!;
    });

    private delegate Task<PackageOperationResult> Upgrade(
        PackageProviderKind provider,
        string displayName,
        PackageUpgradeRequest request,
        IProgress<OperationProgress> progress);

    /// <summary>Never throws. A package that was not upgraded stays in the list with the reason.</summary>
    /// <param name="counter">Position in a batch, shown before the progress.</param>
    private async Task<PackageOperationResult> UpgradeAsync(PackageUpdateInfo info, string counter, Upgrade upgrade)
    {
        StatusText = counter + HangarLocalizer.Format("Updates.StatusUpgrading", info.DisplayName, info.InstalledVersion, info.AvailableVersion);
        var progress = new Progress<OperationProgress>(p => StatusText = counter.Length > 0
            ? $"{counter}{info.DisplayName}: [{p.Stage}] {p.Message}"
            : $"[{p.Stage}] {p.Message}");
        var request = new PackageUpgradeRequest
        {
            PackageId = info.PackageId,
            Source = info.Source,
            ConfirmedMotwRemoval = true
        };

        PackageOperationResult result;
        try
        {
            result = await upgrade(info.Provider, info.DisplayName, request, progress);
        }
        catch (Exception ex)
        {
            result = new PackageOperationResult(false, info.PackageId, info.Provider, Message: HangarLocalizer.Format("Updates.StatusUpgradeFailed", Describe(ex)));
        }

        result = result with { Message = DescribeResult(result, info.DisplayName, "Updates.StatusUpgradeDone", "Updates.UpgradeFailed") };
        ReportInstalled(result, info.AvailableVersion);

        // A check that ended meanwhile has replaced the rows.
        if (Updates.FirstOrDefault(u => u.Info.Provider == info.Provider && u.Info.PackageId == info.PackageId && u.Info.Source == info.Source) is { } row)
        {
            if (result.Succeeded && !result.DeferredSwap)
            {
                Updates.Remove(row);
            }
            else
            {
                row.Note = result.Message;
                row.HasFailed = !result.DeferredSwap;
            }
        }

        OnPropertyChanged(nameof(CanRetryInteractively));
        return result;
    }

    /// <summary>Tries every package without asking anything and ends with a summary.</summary>
    private async Task UpgradeEachAsync(List<PackageUpdateInfo> items, bool interactive = false)
    {
        int upgraded = 0;
        int waiting = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var result = await UpgradeAsync(
                items[i],
                $"{i + 1}/{items.Count} ",
                (provider, _, request, progress) => _orchestrator.UpgradeAsync(provider, request with { Interactive = interactive }, progress));
            if (result.DeferredSwap)
            {
                waiting++;
            }
            else if (result.Succeeded)
            {
                upgraded++;
            }
        }

        StatusText = HangarLocalizer.Format("Updates.StatusBatchDone", upgraded, waiting, items.Count - upgraded - waiting);
    }

    /// <summary>A silent WinGet upgrade failed; its installer may work when it can ask questions.</summary>
    public bool CanRetryInteractively => Updates.Any(CanRetry);

    private static bool CanRetry(UpdateItem item) => item is { HasFailed: true, Info.Provider: PackageProviderKind.WinGet };

    [RelayCommand]
    private Task RetryInteractivelyAsync() => RunOperationAsync(
        "Updates.StatusUpgradeFailed",
        () => UpgradeEachAsync(Updates.Where(CanRetry).Select(u => u.Info).ToList(), interactive: true));

    [RelayCommand]
    private Task RestartAsAdminAsync() => RunOperationAsync("Privilege.Failed", () =>
    {
        StatusText = ElevationText.ForFailure(_shell.RestartAsAdministrator("updates", autoUpgradeWinGet: false)) ?? StatusText;
        return Task.CompletedTask;
    });

    public async Task RunPostElevationUpgradeAllAsync()
    {
        await CheckUpdatesAsync();
        await RunOperationAsync("Updates.StatusUpgradeFailed", () => UpgradeEachAsync(Updates.Select(u => u.Info).Where(u => !u.IsPinned).ToList()));
    }

    [RelayCommand]
    private async Task UpgradeAllAsync()
    {
        var snapshot = Updates.Select(u => u.Info).Where(u => !u.IsPinned).ToList();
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
}
