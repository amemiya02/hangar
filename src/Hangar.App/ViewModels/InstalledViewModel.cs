using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

public sealed partial class InstalledViewModel : ObservableObject
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly HangarRepository _repository;
    private readonly PortableRuntimeService _portableRuntime;
    private List<InstalledPackageRecord> _allItems = [];

    [ObservableProperty] public partial string FilterText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial InstalledPackageRecord? SelectedPackage { get; set; }

    public ObservableCollection<InstalledPackageRecord> FilteredPackages { get; } = [];
    public ObservableCollection<PackageVersionRecord> SelectedVersionHistory { get; } = [];

    public InstalledViewModel(
        PackageOrchestrator orchestrator,
        HangarRepository repository,
        PortableRuntimeService portableRuntime)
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
        _ = LoadVersionHistoryAsync(value);
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = HangarLocalizer.Get("Installed.StatusLoading");
        try
        {
            var items = await _orchestrator.GetAllInstalledAsync(cancellationToken: cancellationToken);
            _allItems = items.ToList();
            ApplyFilter();
            StatusText = HangarLocalizer.Format("Installed.StatusLoaded", _allItems.Count);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Installed.StatusLoadFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UninstallAsync(InstalledPackageRecord? pkg, CancellationToken cancellationToken)
    {
        if (pkg is null)
        {
            return;
        }

        IsBusy = true;
        StatusText = HangarLocalizer.Format("Installed.StatusUninstalling", pkg.DisplayName);
        try
        {
            var res = await _orchestrator.UninstallAsync(pkg.Provider, new PackageUninstallRequest
            {
                PackageId = pkg.PackageId,
                Source = pkg.Source,
                PurgePersistData = false
            }, cancellationToken: cancellationToken);
            StatusText = res.Message ?? HangarLocalizer.Get("Installed.StatusUninstalled");
            if (res.Succeeded)
            {
                await RefreshAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Installed.StatusUninstallFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RollbackVersionAsync(PackageVersionRecord? version, CancellationToken cancellationToken)
    {
        if (version is null || SelectedPackage is null || SelectedPackage.Provider != PackageProviderKind.Portable)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _portableRuntime.RollbackAsync(SelectedPackage.PackageId, version.Version, SelectedPackage.Source, cancellationToken: cancellationToken);
            StatusText = res.Message ?? HangarLocalizer.Get("Installed.StatusRollbackDone");
            await RefreshAsync(cancellationToken);
        }
        finally
        {
            IsBusy = false;
        }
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
