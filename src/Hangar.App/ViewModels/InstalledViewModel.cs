using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

public sealed partial class InstalledViewModel : InstalledStateViewModel
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly HangarRepository _repository;
    private readonly PortableRuntimeService _portableRuntime;
    private readonly IDialogService _dialogService;
    private readonly PackageUpgrader _upgrader;
    private List<InstalledPackageRecord> _allItems = [];

    [ObservableProperty] public partial string FilterText { get; set; } = string.Empty;
    [ObservableProperty] public partial InstalledPackageRecord? SelectedPackage { get; set; }

    public ObservableCollection<InstalledPackageRecord> FilteredPackages { get; } = [];
    public ObservableCollection<VersionHistoryItem> SelectedVersionHistory { get; } = [];

    public InstalledViewModel(
        PackageOrchestrator orchestrator,
        HangarRepository repository,
        PortableRuntimeService portableRuntime,
        IDialogService dialogService,
        PackageUpgrader upgrader,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        _orchestrator = orchestrator;
        _repository = repository;
        _portableRuntime = portableRuntime;
        _dialogService = dialogService;
        _upgrader = upgrader;
        IsStale = true;
        StatusText = HangarLocalizer.Get("Installed.StatusInitial");
        HangarLocalizer.LanguageChanged += () =>
        {
            if (!IsBusy)
            {
                StatusText = _allItems.Count > 0 ? DescribeList() : HangarLocalizer.Get("Installed.StatusInitial");
            }
        };
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    partial void OnSelectedPackageChanged(InstalledPackageRecord? value)
    {
        _ = RunAsync("Installed.StatusLoadFailed", () => LoadVersionHistoryAsync(value));
    }

    [RelayCommand]
    private Task RefreshAsync() => RunAsync("Installed.StatusLoadFailed", async () =>
    {
        StatusText = HangarLocalizer.Get("Installed.StatusLoading");
        await ReloadAsync();
        StatusText = DescribeList();
    });

    protected override Task CatchUpAsync() => RefreshCommand.ExecuteAsync(null);

    private string DescribeList() =>
        HangarLocalizer.Format(HasWarning ? "Installed.StatusLoadedIncomplete" : "Installed.StatusLoaded", _allItems.Count);

    private async Task ReloadAsync()
    {
        IsStale = false;
        var installed = await _orchestrator.GetAllInstalledDetailedAsync();
        _allItems = [.. installed.Items];
        WarningText = Describe(installed.Failures);
        ApplyFilter();
        await LoadVersionHistoryAsync(SelectedPackage);
    }

    [RelayCommand]
    private Task UninstallAsync(InstalledPackageRecord pkg) => RunOperationAsync("Installed.StatusUninstallFailed", async () =>
    {
        if (!await _dialogService.ConfirmUninstallAsync(pkg.DisplayName, await DescribeUninstallAsync(pkg)))
        {
            return;
        }

        StatusText = HangarLocalizer.Format("Installed.StatusUninstalling", pkg.DisplayName);
        var res = await _orchestrator.UninstallAsync(pkg.Provider, new PackageUninstallRequest
        {
            PackageId = pkg.PackageId,
            Source = pkg.Source,
            PurgePersistData = false
        });
        StatusText = res.Message ?? HangarLocalizer.Get("Installed.StatusUninstalled");
        if (res.Succeeded)
        {
            Operations.ReportChange(new PackageChange(pkg.Provider, pkg.PackageId, InstalledVersion: null));
            await ReloadAsync();
        }
    });

    private async Task<string> DescribeUninstallAsync(InstalledPackageRecord pkg)
    {
        if (pkg.Provider == PackageProviderKind.WinGet)
        {
            return HangarLocalizer.Get("Dialog.UninstallWinGet");
        }

        if (pkg.Provider == PackageProviderKind.Scoop)
        {
            return HangarLocalizer.Format("Dialog.UninstallScoop", pkg.PackageId);
        }

        var history = await _repository.GetVersionHistoryAsync(pkg.Id);
        return PackageOrchestrator.IsAdopted(pkg, history)
            ? HangarLocalizer.Format("Dialog.UninstallAdopted", pkg.InstallDir!)
            : HangarLocalizer.Format("Dialog.UninstallPortable", history.Count(v => v.Retained));
    }

    /// <summary>Runs the upgrade again: the new version only waited for the app to be closed.</summary>
    [RelayCommand]
    private Task FinishUpdateAsync(InstalledPackageRecord pkg) => RunOperationAsync("Updates.StatusUpgradeFailed", async () =>
    {
        var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
        var request = new PackageUpgradeRequest
        {
            PackageId = pkg.PackageId,
            Source = pkg.Source,
            ConfirmedMotwRemoval = true
        };
        var res = await _upgrader.UpgradeAsync(pkg.Provider, pkg.DisplayName, request, progress);
        StatusText = DescribeResult(res, pkg.DisplayName, "Updates.StatusUpgradeDone", "Updates.UpgradeFailed");
        ReportInstalled(res);
        await ReloadAsync();
    });

    [RelayCommand]
    private async Task RollbackVersionAsync(PackageVersionRecord version)
    {
        if (SelectedPackage is not { Provider: PackageProviderKind.Portable } pkg || version.InstalledPackageId != pkg.Id)
        {
            return;
        }

        await RunOperationAsync("Installed.StatusRollbackFailed", async () =>
        {
            var res = await Task.Run(() => _portableRuntime.RollbackAsync(pkg.PackageId, version.Version, pkg.Source));
            StatusText = res.Message ?? HangarLocalizer.Get("Installed.StatusRollbackDone");
            ReportInstalled(res, version.Version);
            await ReloadAsync();
        });
    }

    private async Task LoadVersionHistoryAsync(InstalledPackageRecord? pkg)
    {
        var versions = pkg is null ? [] : await _repository.GetVersionHistoryAsync(pkg.Id);
        if (pkg?.Id != SelectedPackage?.Id)
        {
            return;
        }

        bool isAdopted = pkg is not null && PackageOrchestrator.IsAdopted(pkg, versions);
        SelectedVersionHistory.Clear();
        foreach (var v in versions)
        {
            SelectedVersionHistory.Add(new VersionHistoryItem(v, CanActivate: v is { Retained: true, IsActive: false } && !isAdopted));
        }
    }

    private void ApplyFilter()
    {
        // The list view drops its selection when the items are replaced.
        string? selectedId = SelectedPackage?.Id;
        FilteredPackages.Clear();
        string needle = FilterText.Trim();
        foreach (var item in _allItems)
        {
            if (string.IsNullOrEmpty(needle) ||
                item.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                item.PackageId.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                item.Provider.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPackages.Add(item);
            }
        }

        SelectedPackage = FilteredPackages.FirstOrDefault(p => p.Id == selectedId);
    }
}
