using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;

namespace Hangar.App.ViewModels;

public sealed partial class CatalogViewModel : InstalledStateViewModel
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly IDialogService _dialogService;

    [ObservableProperty] public partial string SearchQuery { get; set; } = string.Empty;
    [ObservableProperty] public partial LocalizedOption? SelectedProviderFilter { get; set; }

    public ObservableCollection<PackageSearchResult> Results { get; } = [];
    public ObservableCollection<LocalizedOption> ProviderFilters { get; } = [];

    public CatalogViewModel(
        PackageOrchestrator orchestrator,
        IDialogService dialogService,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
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
    private Task SearchAsync() => RunAsync("Catalog.StatusSearchFailed", async () =>
    {
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            StatusText = HangarLocalizer.Get("Catalog.StatusEmptyQuery");
            return;
        }

        StatusText = HangarLocalizer.Format("Catalog.StatusSearching", SearchQuery);
        WarningText = string.Empty;
        PackageProviderKind? filter = SelectedProviderFilter?.Value switch
        {
            "WinGet" => PackageProviderKind.WinGet,
            "Scoop" => PackageProviderKind.Scoop,
            "Portable" => PackageProviderKind.Portable,
            _ => null
        };

        IsStale = false;
        var searchTask = _orchestrator.SearchAllDetailedAsync(SearchQuery, filter, 20);
        var installedTask = _orchestrator.GetAllInstalledDetailedAsync(filter);
        await Task.WhenAll(searchTask, installedTask);

        var enriched = PackageOrchestrator.EnrichSearchResultsWithInstalledState(
            searchTask.Result.Items,
            installedTask.Result.Items);

        Results.Clear();
        foreach (var item in enriched)
        {
            Results.Add(item);
        }

        WarningText = Describe(searchTask.Result.Failures.Concat(installedTask.Result.Failures));
        StatusText = HangarLocalizer.Format(
            searchTask.Result.Failures.Count > 0 ? "Catalog.StatusFoundIncomplete" : "Catalog.StatusFound",
            Results.Count);
    });

    /// <summary>Brings the badges up to date. Packages of a provider that cannot be read keep theirs.</summary>
    protected override Task CatchUpAsync() => RunAsync("Installed.StatusLoadFailed", async () =>
    {
        IsStale = false;
        if (Results.Count == 0)
        {
            return;
        }

        var installed = await _orchestrator.GetAllInstalledDetailedAsync();
        var unread = installed.Failures.Select(f => f.Provider).ToHashSet();
        var cleared = Results
            .Select(r => unread.Contains(r.Provider)
                ? r
                : r with { IsInstalled = false, InstalledVersion = null, HasUpdateAvailable = false })
            .ToList();
        var enriched = PackageOrchestrator.EnrichSearchResultsWithInstalledState(cleared, installed.Items);
        for (int i = 0; i < enriched.Count; i++)
        {
            if (enriched[i] != Results[i])
            {
                Results[i] = enriched[i];
            }
        }
    });

    [RelayCommand]
    private Task InstallPackageAsync(PackageSearchResult item) => RunOperationAsync("Catalog.StatusInstallError", async () =>
    {
        if (!await _dialogService.ConfirmMotwRemovalAsync(item.DisplayName, $"{item.Provider}/{item.Source}"))
        {
            return;
        }

        StatusText = HangarLocalizer.Format("Catalog.StatusInstalling", item.DisplayName);
        var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
        var result = await _orchestrator.InstallAsync(item.Provider, new PackageInstallRequest
        {
            PackageId = item.PackageId,
            Source = item.Source,
            RepoUrl = item.Provider == PackageProviderKind.Portable ? item.PackageId : null,
            ConfirmedMotwRemoval = true
        }, progress);

        StatusText = result.Message ?? HangarLocalizer.Get(result.Succeeded ? "Catalog.StatusInstalled" : "Catalog.StatusInstallFailed");
        ReportInstalled(result, item.LatestVersion);
        if (result.Succeeded && !result.DeferredSwap)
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
    });
}
