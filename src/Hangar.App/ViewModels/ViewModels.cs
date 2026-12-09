using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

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

public sealed partial class PortableViewModel : ObservableObject
{
    private readonly IPortableReleaseProvider _portableProvider;
    private readonly HeuristicAssetScorer _assetScorer;
    private readonly HangarRepository _repository;
    private readonly DialogService _dialogService;
    private readonly PortableAdoptionService _adoptionService;
    private readonly HangarPaths _paths;
    private ReleaseDescriptor? _lastRelease;

    [ObservableProperty] public partial string RepoOrUrl { get; set; } = "BurntSushi/ripgrep";
    [ObservableProperty] public partial string AppId { get; set; } = string.Empty;
    [ObservableProperty] public partial string CustomRule { get; set; } = string.Empty;
    [ObservableProperty] public partial LocalizedOption? SelectedMatchMode { get; set; }
    [ObservableProperty] public partial string ShimsSpec { get; set; } = string.Empty;
    [ObservableProperty] public partial string PersistSpec { get; set; } = string.Empty;
    [ObservableProperty] public partial bool RunDefenderScan { get; set; }
    [ObservableProperty] public partial bool RequireChecksum { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string LatestTagInfo { get; set; } = string.Empty;
    [ObservableProperty] public partial string ScanDirectoryPath { get; set; } = string.Empty;
    [ObservableProperty] public partial ScannedPortableFolder? SelectedScannedFolder { get; set; }
    [ObservableProperty] public partial string AdoptFolderPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdoptRepoUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdoptVersion { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdoptStatusText { get; set; } = string.Empty;

    public ObservableCollection<LocalizedOption> MatchModes { get; } = [];
    public ObservableCollection<AssetScoreResult> ScoredAssets { get; } = [];
    public ObservableCollection<InstalledPackageRecord> PortableApps { get; } = [];
    public ObservableCollection<ScannedPortableFolder> ScannedFolders { get; } = [];

    public PortableViewModel(
        IPortableReleaseProvider portableProvider,
        HeuristicAssetScorer assetScorer,
        HangarRepository repository,
        DialogService dialogService,
        PortableAdoptionService adoptionService,
        HangarPaths paths)
    {
        _portableProvider = portableProvider;
        _assetScorer = assetScorer;
        _repository = repository;
        _dialogService = dialogService;
        _adoptionService = adoptionService;
        _paths = paths;
        ScanDirectoryPath = SuggestDefaultScanDirectory(paths);
        RefreshLocalizedText(resetStatus: true);
        HangarLocalizer.LanguageChanged += () => RefreshLocalizedText(resetStatus: _lastRelease is null && !IsBusy);
    }

    partial void OnSelectedScannedFolderChanged(ScannedPortableFolder? value)
    {
        if (value is null)
        {
            return;
        }

        AdoptFolderPath = value.FolderPath;
        AdoptVersion = value.DetectedVersion ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(value.ManagedRepoUrl))
        {
            AdoptRepoUrl = value.ManagedRepoUrl;
        }
    }

    private static string SuggestDefaultScanDirectory(HangarPaths paths)
    {
        if (paths.HasCustomAppsDirectory)
        {
            return paths.AppsDirectory;
        }

        // If Hangar itself lives inside a user tools directory (e.g. E:\Tools\Hangar), pre-fill E:\Tools.
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(baseDir);
        if (!string.IsNullOrWhiteSpace(parent) &&
            Directory.Exists(parent) &&
            !parent.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase))
        {
            return parent;
        }

        return paths.AppsDirectory;
    }

    [RelayCommand]
    private async Task ScanLocalFoldersAsync(CancellationToken cancellationToken)
    {
        string target = string.IsNullOrWhiteSpace(ScanDirectoryPath) ? _paths.AppsDirectory : ScanDirectoryPath.Trim();
        var existing = await _repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken);
        var found = _adoptionService.ScanDirectory(target, existing);

        ScannedFolders.Clear();
        foreach (var item in found)
        {
            ScannedFolders.Add(item);
        }

        AdoptStatusText = found.Count > 0
            ? HangarLocalizer.Format("Portable.AdoptScanFound", target, found.Count)
            : HangarLocalizer.Format("Portable.AdoptScanEmpty", target);
    }

    [RelayCommand]
    private async Task AdoptLocalFolderAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(AdoptFolderPath) || !Directory.Exists(AdoptFolderPath.Trim()))
        {
            AdoptStatusText = HangarLocalizer.Get("Portable.AdoptMissingFolder");
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _adoptionService.AdoptExistingDirectoryAsync(new PortableAdoptRequest
            {
                FolderPath = AdoptFolderPath.Trim(),
                RepoUrl = string.IsNullOrWhiteSpace(AdoptRepoUrl) ? null : AdoptRepoUrl.Trim(),
                Version = string.IsNullOrWhiteSpace(AdoptVersion) ? null : AdoptVersion.Trim()
            }, cancellationToken);

            AdoptStatusText = res.Succeeded
                ? HangarLocalizer.Format("Portable.AdoptSuccess", res.PackageId, res.Version ?? "-")
                : (res.Message ?? HangarLocalizer.Get("Portable.AdoptMissingFolder"));

            if (res.Succeeded)
            {
                await LoadPortableAppsAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(ScanDirectoryPath) && Directory.Exists(ScanDirectoryPath.Trim()))
                {
                    await ScanLocalFoldersAsync(cancellationToken);
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshLocalizedText(bool resetStatus)
    {
        string activeValue = SelectedMatchMode?.Value ?? "Heuristic";
        MatchModes.Clear();
        MatchModes.Add(new LocalizedOption("Heuristic", HangarLocalizer.Get("Common.MatchHeuristic")));
        MatchModes.Add(new LocalizedOption("Regex", HangarLocalizer.Get("Common.MatchRegex")));
        MatchModes.Add(new LocalizedOption("Glob", HangarLocalizer.Get("Common.MatchGlob")));
        SelectedMatchMode = MatchModes.FirstOrDefault(o => o.Value == activeValue) ?? MatchModes[0];

        if (_lastRelease is not null)
        {
            LatestTagInfo = HangarLocalizer.Format(
                "Portable.LatestTagInfo",
                _lastRelease.Repository,
                _lastRelease.TagName,
                _lastRelease.Assets.Count,
                _lastRelease.FromNotModifiedCache);
            ReScoreLastRelease();
        }
        else if (resetStatus)
        {
            StatusText = HangarLocalizer.Get("Portable.StatusInitial");
        }
    }

    [RelayCommand]
    private async Task LoadPortableAppsAsync(CancellationToken cancellationToken)
    {
        var list = await _repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken);
        PortableApps.Clear();
        foreach (var item in list)
        {
            PortableApps.Add(item);
        }
    }

    [RelayCommand]
    private async Task InspectReleaseAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(RepoOrUrl))
        {
            return;
        }

        IsBusy = true;
        StatusText = HangarLocalizer.Format("Portable.StatusFetching", RepoOrUrl);
        try
        {
            _lastRelease = await _portableProvider.GetLatestReleaseAsync(RepoOrUrl.Trim(), cancellationToken: cancellationToken);
            LatestTagInfo = HangarLocalizer.Format(
                "Portable.LatestTagInfo",
                _lastRelease.Repository,
                _lastRelease.TagName,
                _lastRelease.Assets.Count,
                _lastRelease.FromNotModifiedCache);
            ReScoreLastRelease();
            StatusText = HangarLocalizer.Get("Portable.StatusScoringDone");
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Portable.StatusInspectFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ReScoreLastRelease()
    {
        ScoredAssets.Clear();
        if (_lastRelease is null)
        {
            return;
        }

        var mode = EnumDatabaseConversions.ParseAssetMatchMode(SelectedMatchMode?.Value ?? "Heuristic");
        var scored = _assetScorer.ScoreAssets(
            _lastRelease.Assets,
            EnumDatabaseConversions.GetHostArchitecture(),
            string.IsNullOrWhiteSpace(CustomRule) ? null : CustomRule.Trim(),
            mode);

        foreach (var s in scored)
        {
            ScoredAssets.Add(s);
        }
    }

    [RelayCommand]
    private async Task InstallPortableAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(RepoOrUrl))
        {
            return;
        }

        string effectiveId = string.IsNullOrWhiteSpace(AppId) ? RepoOrUrl.Trim() : AppId.Trim();
        bool confirmed = await _dialogService.ConfirmMotwRemovalAsync(effectiveId, RepoOrUrl);
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var shims = ShimsSpec
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.Split('=', 2))
                .Where(p => p.Length == 2)
                .Select(p => new ShimDefinition(p[0].Trim(), p[1].Trim()))
                .ToList();

            var persist = PersistSpec
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var mode = string.IsNullOrWhiteSpace(CustomRule)
                ? AssetMatchMode.Heuristic
                : EnumDatabaseConversions.ParseAssetMatchMode(SelectedMatchMode?.Value ?? "Heuristic");

            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var res = await _portableProvider.InstallAsync(new PackageInstallRequest
            {
                PackageId = effectiveId,
                RepoUrl = RepoOrUrl.Trim(),
                AssetMatchRule = string.IsNullOrWhiteSpace(CustomRule) ? null : CustomRule.Trim(),
                AssetMatchMode = mode,
                Shims = shims,
                PersistPaths = persist,
                RunDefenderScan = RunDefenderScan,
                RequireChecksumVerification = RequireChecksum,
                ConfirmedMotwRemoval = true
            }, progress, cancellationToken);

            StatusText = res.Message ?? HangarLocalizer.Get("Portable.StatusInstalled");
            await LoadPortableAppsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Portable.StatusInstallError", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class RehydrationViewModel : ObservableObject
{
    private readonly PackageOrchestrator _orchestrator;
    private readonly RehydrationEngine _rehydrationEngine;
    private readonly DialogService _dialogService;

    [ObservableProperty] public partial string ManifestPath { get; set; }
    [ObservableProperty] public partial string ManifestToml { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    public ObservableCollection<RehydrationAction> PlannedActions { get; } = [];
    public ObservableCollection<string> ExecutionLog { get; } = [];

    public RehydrationViewModel(
        PackageOrchestrator orchestrator,
        RehydrationEngine rehydrationEngine,
        HangarPaths paths,
        DialogService dialogService)
    {
        _orchestrator = orchestrator;
        _rehydrationEngine = rehydrationEngine;
        _dialogService = dialogService;
        ManifestPath = paths.DefaultManifestPath;
        StatusText = HangarLocalizer.Get("Rehydration.StatusInitial");
        HangarLocalizer.LanguageChanged += () =>
        {
            if (!IsBusy && PlannedActions.Count == 0 && ExecutionLog.Count == 0)
            {
                StatusText = HangarLocalizer.Get("Rehydration.StatusInitial");
            }
        };
    }

    [RelayCommand]
    private async Task ExportCurrentMachineAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = HangarLocalizer.Get("Rehydration.StatusExporting");
        try
        {
            var manifest = await _orchestrator.ExportManifestAsync(includeLiveExternalProviders: true, cancellationToken: cancellationToken);
            ManifestToml = HangarTomlSerializer.Serialize(manifest);
            await HangarTomlSerializer.WriteFileAsync(ManifestPath, manifest, cancellationToken);
            StatusText = HangarLocalizer.Format("Rehydration.StatusExported", ManifestPath);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Rehydration.StatusExportFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ComputeDiffAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            if (File.Exists(ManifestPath))
            {
                ManifestToml = await File.ReadAllTextAsync(ManifestPath, cancellationToken);
            }
            else
            {
                StatusText = HangarLocalizer.Get("Rehydration.StatusEmptyEditor");
                return;
            }
        }

        IsBusy = true;
        try
        {
            var manifest = HangarTomlSerializer.Parse(ManifestToml);
            var plan = await _rehydrationEngine.PlanAsync(manifest, includeLiveExternalProviders: true, cancellationToken);

            PlannedActions.Clear();
            foreach (var action in plan.Actions)
            {
                PlannedActions.Add(action);
            }

            StatusText = plan.HasChanges
                ? HangarLocalizer.Format("Rehydration.StatusDiffChanges", plan.Actions.Count, plan.UnchangedPackageKeys.Count)
                : HangarLocalizer.Format("Rehydration.StatusDiffConverged", plan.UnchangedPackageKeys.Count);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Rehydration.StatusDiffFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ApplyManifestAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ManifestToml))
        {
            return;
        }

        bool confirmed = await _dialogService.ConfirmMotwRemovalAsync(
            HangarLocalizer.Get("Rehydration.ConfirmTarget"),
            ManifestPath);
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        ProgressPercent = 0;
        ExecutionLog.Clear();
        try
        {
            var manifest = HangarTomlSerializer.Parse(ManifestToml);
            var progress = new Progress<RehydrationProgress>(p =>
            {
                ProgressPercent = p.TotalCount > 0 ? (double)p.CompletedCount / p.TotalCount * 100.0 : 100.0;
                StatusText = $"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}";
                ExecutionLog.Add($"[{p.CompletedCount}/{p.TotalCount}] {p.CurrentItem}: {p.StatusMessage}");
            });

            var summary = await _rehydrationEngine.ApplyAsync(
                manifest,
                confirmedMotwRemoval: true,
                includeLiveExternalProviders: true,
                progress: progress,
                cancellationToken: cancellationToken);

            ProgressPercent = 100;
            StatusText = HangarLocalizer.Format(
                "Rehydration.StatusComplete",
                summary.TotalDuration.TotalSeconds,
                summary.SucceededCount,
                summary.FailedCount);
        }
        catch (Exception ex)
        {
            StatusText = HangarLocalizer.Format("Rehydration.StatusError", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly HangarPaths _paths;
    private readonly HangarRepository _repository;
    private readonly CredentialVaultService _vault;
    private readonly DefenderScanner _defenderScanner;
    private readonly SelfUpdateService _selfUpdateService;
    private SelfUpdateCheckResult? _lastAppUpdateCheck;
    private bool _suppressLanguageChange;

    [ObservableProperty] public partial string HangarRoot { get; set; }
    [ObservableProperty] public partial string CustomPortableDirInput { get; set; } = string.Empty;
    [ObservableProperty] public partial string CurrentAppVersion { get; set; } = $"v{SelfUpdateService.GetCurrentVersion()}";
    [ObservableProperty] public partial string AppUpdateStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsAppUpdateAvailable { get; set; }
    [ObservableProperty] public partial bool IsCheckingAppUpdate { get; set; }
    [ObservableProperty] public partial LocalizedOption? SelectedLanguage { get; set; }
    [ObservableProperty] public partial string GitHubTokenStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial string GitLabTokenStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial string GitHubTokenInput { get; set; } = string.Empty;
    [ObservableProperty] public partial string GitLabTokenInput { get; set; } = string.Empty;
    [ObservableProperty] public partial string ProxyUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string MirrorPrefix { get; set; } = string.Empty;
    [ObservableProperty] public partial string DefenderStatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string PrivilegeStatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    public bool IsElevated => PrivilegeService.IsCurrentProcessElevated();
    public bool CanRestartAsAdmin => !IsElevated;

    public ObservableCollection<LocalizedOption> LanguageOptions { get; } = [];
    public ObservableCollection<AuditLogRecord> RecentAuditLogs { get; } = [];

    public SettingsViewModel(
        HangarPaths paths,
        HangarRepository repository,
        CredentialVaultService vault,
        DefenderScanner defenderScanner,
        SelfUpdateService selfUpdateService)
    {
        _paths = paths;
        _repository = repository;
        _vault = vault;
        _defenderScanner = defenderScanner;
        _selfUpdateService = selfUpdateService;
        HangarRoot = paths.RootDirectory;
        CustomPortableDirInput = paths.HasCustomAppsDirectory ? paths.AppsDirectory : string.Empty;

        RefreshLocalizedLabels(resetStatuses: true);
        HangarLocalizer.LanguageChanged += () => RefreshLocalizedLabels(resetStatuses: false);
    }

    partial void OnSelectedLanguageChanged(LocalizedOption? value)
    {
        if (_suppressLanguageChange || value is null)
        {
            return;
        }

        _ = ApplyLanguagePreferenceAsync(value.Value);
    }

    private async Task ApplyLanguagePreferenceAsync(string languageCode)
    {
        await _repository.SetProviderSettingAsync(
            HangarLocalizer.SettingsProviderKey,
            HangarLocalizer.SettingsLanguageKey,
            languageCode);

        HangarLocalizer.SetLanguage(languageCode);
        StatusText = HangarLocalizer.Get("Settings.StatusLanguageUpdated");
    }

    private void RefreshLocalizedLabels(bool resetStatuses)
    {
        _suppressLanguageChange = true;
        try
        {
            string activePref = HangarLocalizer.CurrentLanguagePreference;
            LanguageOptions.Clear();
            LanguageOptions.Add(new LocalizedOption(HangarLocalizer.AutoLanguage, HangarLocalizer.Get("Settings.LanguageAuto")));
            LanguageOptions.Add(new LocalizedOption(HangarLocalizer.EnglishLanguage, HangarLocalizer.Get("Settings.LanguageEnglish")));
            LanguageOptions.Add(new LocalizedOption(HangarLocalizer.ChineseSimplifiedLanguage, HangarLocalizer.Get("Settings.LanguageChinese")));
            SelectedLanguage = LanguageOptions.FirstOrDefault(o =>
                string.Equals(o.Value, activePref, StringComparison.OrdinalIgnoreCase)) ?? LanguageOptions[0];
        }
        finally
        {
            _suppressLanguageChange = false;
        }

        if (_lastAppUpdateCheck is not null)
        {
            AppUpdateStatus = _lastAppUpdateCheck.IsUpdateAvailable
                ? HangarLocalizer.Format(
                    "Settings.AppUpdateAvailable",
                    _lastAppUpdateCheck.CurrentVersion,
                    _lastAppUpdateCheck.LatestVersion,
                    _lastAppUpdateCheck.SelectedAsset?.Name ?? HangarLocalizer.Get("Settings.AppUpdateArchiveFallback"))
                : HangarLocalizer.Format(
                    "Settings.AppUpdateUpToDate",
                    _lastAppUpdateCheck.CurrentVersion,
                    _lastAppUpdateCheck.LatestVersion);
        }
        else if (resetStatuses || !IsCheckingAppUpdate)
        {
            AppUpdateStatus = HangarLocalizer.Format("Settings.AppUpdateInitial", SelfUpdateService.DefaultRepository);
        }

        GitHubTokenStatus = _vault.HasSecret(CredentialVaultService.GitHubTargetName)
            ? HangarLocalizer.Get("Settings.TokenConfigured")
            : HangarLocalizer.Get("Settings.TokenAnonymous");
        GitLabTokenStatus = _vault.HasSecret(CredentialVaultService.GitLabTargetName)
            ? HangarLocalizer.Get("Settings.TokenConfigured")
            : HangarLocalizer.Get("Settings.TokenAnonymous");
        DefenderStatusText = _defenderScanner.ResolveMpCmdRunPath() ?? HangarLocalizer.Get("Common.Unavailable");
        PrivilegeStatusText = HangarLocalizer.Get(IsElevated ? "Privilege.StatusElevated" : "Privilege.StatusStandard");

        if (resetStatuses)
        {
            StatusText = HangarLocalizer.Get("Settings.StatusInitial");
        }
    }

    [RelayCommand]
    private async Task CheckAppUpdateAsync(CancellationToken cancellationToken)
    {
        IsCheckingAppUpdate = true;
        AppUpdateStatus = HangarLocalizer.Format("Settings.AppUpdateChecking", SelfUpdateService.DefaultRepository);
        try
        {
            var check = await _selfUpdateService.CheckForUpdateAsync(cancellationToken: cancellationToken);
            _lastAppUpdateCheck = check;
            IsAppUpdateAvailable = check.IsUpdateAvailable;
            AppUpdateStatus = check.IsUpdateAvailable
                ? HangarLocalizer.Format(
                    "Settings.AppUpdateAvailable",
                    check.CurrentVersion,
                    check.LatestVersion,
                    check.SelectedAsset?.Name ?? HangarLocalizer.Get("Settings.AppUpdateArchiveFallback"))
                : HangarLocalizer.Format("Settings.AppUpdateUpToDate", check.CurrentVersion, check.LatestVersion);
        }
        catch (Exception ex)
        {
            IsAppUpdateAvailable = false;
            AppUpdateStatus = HangarLocalizer.Format("Settings.AppUpdateCheckFailed", ex.Message);
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private async Task ApplyAppUpdateAndRestartAsync(CancellationToken cancellationToken)
    {
        if (_lastAppUpdateCheck is null || !_lastAppUpdateCheck.IsUpdateAvailable)
        {
            await CheckAppUpdateAsync(cancellationToken);
            if (_lastAppUpdateCheck is null || !_lastAppUpdateCheck.IsUpdateAvailable)
            {
                return;
            }
        }

        IsCheckingAppUpdate = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => AppUpdateStatus = $"[{p.Stage}] {p.Message}");
            var result = await _selfUpdateService.DownloadStageAndLaunchUpdaterAsync(
                _lastAppUpdateCheck,
                relaunchExecutableOverride: Environment.ProcessPath,
                progress: progress,
                cancellationToken: cancellationToken);

            AppUpdateStatus = result.Message;
            if (result.Succeeded && result.RestartRequired)
            {
                App.MainWindowInstance?.RequestRestartForSelfUpdate();
            }
        }
        catch (Exception ex)
        {
            AppUpdateStatus = HangarLocalizer.Format("Settings.AppUpdateFailed", ex.Message);
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        RefreshLocalizedLabels(resetStatuses: false);

        ProxyUrl = await _repository.GetProviderSettingAsync("network", "proxy_url", cancellationToken) ?? string.Empty;
        MirrorPrefix = await _repository.GetProviderSettingAsync("network", "mirror_prefix", cancellationToken) ?? string.Empty;
        string? customAppsDir = await _repository.GetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey,
            cancellationToken);
        CustomPortableDirInput = customAppsDir ?? string.Empty;

        var logs = await _repository.GetRecentAuditLogsAsync(50, cancellationToken);
        RecentAuditLogs.Clear();
        foreach (var l in logs)
        {
            RecentAuditLogs.Add(l);
        }
    }

    [RelayCommand]
    private async Task SaveGitHubTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(GitHubTokenInput))
        {
            return;
        }

        _vault.StoreSecret(CredentialVaultService.GitHubTargetName, GitHubTokenInput.Trim());
        GitHubTokenInput = string.Empty;
        StatusText = HangarLocalizer.Get("Settings.StatusSavedGitHubToken");
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task DeleteGitHubTokenAsync(CancellationToken cancellationToken)
    {
        _vault.DeleteSecret(CredentialVaultService.GitHubTargetName);
        StatusText = HangarLocalizer.Get("Settings.StatusRemovedGitHubToken");
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task SaveGitLabTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(GitLabTokenInput))
        {
            return;
        }

        _vault.StoreSecret(CredentialVaultService.GitLabTargetName, GitLabTokenInput.Trim());
        GitLabTokenInput = string.Empty;
        StatusText = HangarLocalizer.Get("Settings.StatusSavedGitLabToken");
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task DeleteGitLabTokenAsync(CancellationToken cancellationToken)
    {
        _vault.DeleteSecret(CredentialVaultService.GitLabTargetName);
        StatusText = HangarLocalizer.Get("Settings.StatusRemovedGitLabToken");
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task SaveNetworkSettingsAsync(CancellationToken cancellationToken)
    {
        await _repository.SetProviderSettingAsync("network", "proxy_url", ProxyUrl.Trim(), cancellationToken);
        await _repository.SetProviderSettingAsync("network", "mirror_prefix", MirrorPrefix.Trim(), cancellationToken);
        StatusText = HangarLocalizer.Get("Settings.StatusSavedNetwork");
    }

    [RelayCommand]
    private void EnsureShimsInPath()
    {
        bool changed = UserPathManager.EnsureShimsDirectoryInUserPath();
        StatusText = changed
            ? HangarLocalizer.Format("Settings.StatusPathAdded", UserPathManager.CanonicalShimsToken)
            : HangarLocalizer.Format("Settings.StatusPathAlreadySet", UserPathManager.CanonicalShimsToken);
    }

    [RelayCommand]
    private async Task SavePortableDirectoryAsync(CancellationToken cancellationToken)
    {
        string raw = CustomPortableDirInput.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            await ResetPortableDirectoryAsync(cancellationToken);
            return;
        }

        string full = Path.GetFullPath(raw);
        Directory.CreateDirectory(full);
        await _repository.SetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey,
            full,
            cancellationToken);
        _paths.SetCustomAppsDirectory(full);
        CustomPortableDirInput = _paths.AppsDirectory;
        StatusText = HangarLocalizer.Format("Settings.StatusPortableDirSaved", _paths.AppsDirectory);
    }

    [RelayCommand]
    private async Task ResetPortableDirectoryAsync(CancellationToken cancellationToken)
    {
        await _repository.SetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey,
            string.Empty,
            cancellationToken);
        _paths.SetCustomAppsDirectory(null);
        CustomPortableDirInput = string.Empty;
        StatusText = HangarLocalizer.Format("Settings.StatusPortableDirReset", _paths.AppsDirectory);
    }

    [RelayCommand]
    private void RestartAsAdmin()
    {
        var result = App.MainWindowInstance?.TryRestartAsAdministrator("settings", autoUpgradeWinGet: false);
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
}
