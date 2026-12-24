using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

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
