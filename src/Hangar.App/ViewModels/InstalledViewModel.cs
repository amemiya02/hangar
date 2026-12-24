using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

public sealed partial class InstalledViewModel : PageViewModel
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly HangarRepository _repository;
    private readonly PortableRuntimeService _portableRuntime;
    private List<InstalledPackageRecord> _allItems = [];

    [ObservableProperty] public partial string FilterText { get; set; } = string.Empty;
    [ObservableProperty] public partial InstalledPackageRecord? SelectedPackage { get; set; }

    public ObservableCollection<InstalledPackageRecord> FilteredPackages { get; } = [];
    public ObservableCollection<PackageVersionRecord> SelectedVersionHistory { get; } = [];

    public InstalledViewModel(
        PackageOrchestrator orchestrator,
        HangarRepository repository,
        PortableRuntimeService portableRuntime,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        _orchestrator = orchestrator;
        _repository = repository;
        _portableRuntime = portableRuntime;
        StatusText = HangarLocalizer.Get("Installed.StatusInitial");
        HangarLocalizer.LanguageChanged += () =>
        {
            if (!IsBusy)
            {
                StatusText = _allItems.Count > 0
                    ? HangarLocalizer.Format("Installed.StatusLoaded", _allItems.Count)
                    : HangarLocalizer.Get("Installed.StatusInitial");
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
        StatusText = HangarLocalizer.Format("Installed.StatusLoaded", _allItems.Count);
    });

    private async Task ReloadAsync()
    {
        _allItems = [.. await _orchestrator.GetAllInstalledAsync()];
        ApplyFilter();
    }

    [RelayCommand]
    private Task UninstallAsync(InstalledPackageRecord pkg) => RunOperationAsync("Installed.StatusUninstallFailed", async () =>
    {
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
            await ReloadAsync();
        }
    });

    [RelayCommand]
    private async Task RollbackVersionAsync(PackageVersionRecord version)
    {
        if (SelectedPackage is not { Provider: PackageProviderKind.Portable } pkg)
        {
            return;
        }

        await RunOperationAsync("Installed.StatusRollbackFailed", async () =>
        {
            var res = await _portableRuntime.RollbackAsync(pkg.PackageId, version.Version, pkg.Source);
            StatusText = res.Message ?? HangarLocalizer.Get("Installed.StatusRollbackDone");
            await ReloadAsync();
        });
    }

    private async Task LoadVersionHistoryAsync(InstalledPackageRecord? pkg)
    {
        SelectedVersionHistory.Clear();
        if (pkg is null)
        {
            return;
        }

        var versions = await _repository.GetVersionHistoryAsync(pkg.Id);
        foreach (var v in versions)
        {
            SelectedVersionHistory.Add(v);
        }
    }

    private void ApplyFilter()
    {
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
    }
}
