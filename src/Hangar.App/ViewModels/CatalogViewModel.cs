using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;

namespace Hangar.App.ViewModels;

public sealed partial class CatalogViewModel : ObservableObject
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly DialogService _dialogService;

    [ObservableProperty] public partial string SearchQuery { get; set; } = string.Empty;
    [ObservableProperty] public partial LocalizedOption? SelectedProviderFilter { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    public ObservableCollection<PackageSearchResult> Results { get; } = [];
    public ObservableCollection<LocalizedOption> ProviderFilters { get; } = [];

    public CatalogViewModel(PackageOrchestrator orchestrator, DialogService dialogService)
    {
        _orchestrator = orchestrator;
        _dialogService = dialogService;
        RefreshLocalizedText(resetStatus: true);
        HangarLocalizer.LanguageChanged += () => RefreshLocalizedText(resetStatus: Results.Count == 0 && !IsBusy);
    }

    private void RefreshLocalizedText(bool resetStatus)
    {
        string activeValue = SelectedProviderFilter?.Value ?? "All";
        ProviderFilters.Clear();
        ProviderFilters.Add(new LocalizedOption("All", HangarLocalizer.Get("Common.All")));
        ProviderFilters.Add(new LocalizedOption("WinGet", HangarLocalizer.Get("Common.ProviderWinGet")));
        ProviderFilters.Add(new LocalizedOption("Scoop", HangarLocalizer.Get("Common.ProviderScoop")));
        ProviderFilters.Add(new LocalizedOption("Portable", HangarLocalizer.Get("Common.ProviderPortable")));
        SelectedProviderFilter = ProviderFilters.FirstOrDefault(o => o.Value == activeValue) ?? ProviderFilters[0];

        if (resetStatus)
        {
            StatusText = HangarLocalizer.Get("Catalog.StatusInitial");
        }
    }

    [RelayCommand]
    private async Task SearchAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            StatusText = HangarLocalizer.Get("Catalog.StatusEmptyQuery");
            return;
        }

        IsBusy = true;
        StatusText = HangarLocalizer.Format("Catalog.StatusSearching", SearchQuery);
        try
        {
            PackageProviderKind? filter = SelectedProviderFilter?.Value switch
            {
                "WinGet" => PackageProviderKind.WinGet,
                "Scoop" => PackageProviderKind.Scoop,
                "Portable" => PackageProviderKind.Portable,
                _ => null
            };

            var searchTask = _orchestrator.SearchAllAsync(SearchQuery, filter, 20, cancellationToken);
            var installedTask = _orchestrator.GetAllInstalledAsync(filter, cancellationToken);
            await Task.WhenAll(searchTask, installedTask);

            var enriched = PackageOrchestrator.EnrichSearchResultsWithInstalledState(
                searchTask.Result,
                installedTask.Result);

            Results.Clear();
            foreach (var item in enriched)
            {
                Results.Add(item);
            }

            StatusText = HangarLocalizer.Format("Catalog.StatusFound", Results.Count);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Catalog.StatusSearchFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task InstallPackageAsync(PackageSearchResult? item, CancellationToken cancellationToken)
    {
        if (item is null)
        {
            return;
        }

        bool confirmed = await _dialogService.ConfirmMotwRemovalAsync(item.DisplayName, $"{item.Provider}/{item.Source}");
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        StatusText = HangarLocalizer.Format("Catalog.StatusInstalling", item.DisplayName);
        try
        {
            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var result = await _orchestrator.InstallAsync(item.Provider, new PackageInstallRequest
            {
                PackageId = item.PackageId,
                Source = item.Source,
                RepoUrl = item.Provider == PackageProviderKind.Portable ? item.PackageId : null,
                ConfirmedMotwRemoval = true
            }, progress, cancellationToken);

            StatusText = result.Message ?? HangarLocalizer.Get(result.Succeeded ? "Catalog.StatusInstalled" : "Catalog.StatusInstallFailed");
            if (result.Succeeded)
            {
                int idx = Results.IndexOf(item);
                if (idx >= 0)
                {
                    Results[idx] = item with
                    {
                        IsInstalled = true,
                        InstalledVersion = result.Version ?? item.LatestVersion,
                        HasUpdateAvailable = false
                    };
                }
            }
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Catalog.StatusInstallError", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}
