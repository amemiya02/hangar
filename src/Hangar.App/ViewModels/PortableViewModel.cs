using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.App.ViewModels;

public sealed partial class PortableViewModel : PageViewModel
{
    private readonly IPortableReleaseProvider _portableProvider;
    private readonly HeuristicAssetScorer _assetScorer;
    private readonly HangarRepository _repository;
    private readonly IDialogService _dialogService;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRuleError))]
    public partial string RuleError { get; private set; } = string.Empty;

    [ObservableProperty] public partial string LatestTagInfo { get; set; } = string.Empty;
    [ObservableProperty] public partial string ScanDirectoryPath { get; set; } = string.Empty;
    [ObservableProperty] public partial ScannedPortableFolder? SelectedScannedFolder { get; set; }
    [ObservableProperty] public partial string AdoptFolderPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdoptRepoUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdoptVersion { get; set; } = string.Empty;
    [ObservableProperty] public partial string AdoptStatusText { get; set; } = string.Empty;

    public bool HasRuleError => RuleError.Length > 0;

    public ObservableCollection<LocalizedOption> MatchModes { get; } = [];
    public ObservableCollection<AssetScoreResult> ScoredAssets { get; } = [];
    public ObservableCollection<ScannedPortableFolder> ScannedFolders { get; } = [];

    public PortableViewModel(
        IPortableReleaseProvider portableProvider,
        HeuristicAssetScorer assetScorer,
        HangarRepository repository,
        IDialogService dialogService,
        PortableAdoptionService adoptionService,
        HangarPaths paths,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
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

    partial void OnCustomRuleChanged(string value)
    {
        // As in the command line, a rule needs a mode that uses it.
        if (!string.IsNullOrWhiteSpace(value) && MatchMode == AssetMatchMode.Heuristic)
        {
            SelectedMatchMode = MatchModes.First(o => o.Value == PortableSpecParser.ResolveMatchMode(value, MatchMode).ToString());
        }
        else
        {
            ReScoreLastRelease();
        }
    }

    partial void OnSelectedMatchModeChanged(LocalizedOption? value)
    {
        // The combo box selects nothing for a moment while its texts are replaced.
        if (value is null)
        {
            return;
        }

        if (MatchMode == AssetMatchMode.Heuristic && !string.IsNullOrWhiteSpace(CustomRule))
        {
            CustomRule = string.Empty;
        }
        else
        {
            ReScoreLastRelease();
        }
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

    private AssetMatchMode MatchMode => EnumDatabaseConversions.ParseAssetMatchMode(SelectedMatchMode?.Value ?? "Heuristic");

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
    private Task ScanLocalFoldersAsync() => RunAsync("Portable.AdoptFailed", ScanAsync, text => AdoptStatusText = text);

    private async Task ScanAsync()
    {
        string target = string.IsNullOrWhiteSpace(ScanDirectoryPath) ? _paths.AppsDirectory : ScanDirectoryPath.Trim();
        var existing = await _repository.GetInstalledPackagesAsync(PackageProviderKind.Portable);
        var found = await Task.Run(() => _adoptionService.ScanDirectory(target, existing));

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
    private async Task AdoptLocalFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(AdoptFolderPath) || !Directory.Exists(AdoptFolderPath.Trim()))
        {
            AdoptStatusText = HangarLocalizer.Get("Portable.AdoptMissingFolder");
            return;
        }

        await RunOperationAsync("Portable.AdoptFailed", async () =>
        {
            var request = new PortableAdoptRequest
            {
                FolderPath = AdoptFolderPath.Trim(),
                RepoUrl = string.IsNullOrWhiteSpace(AdoptRepoUrl) ? null : AdoptRepoUrl.Trim(),
                Version = string.IsNullOrWhiteSpace(AdoptVersion) ? null : AdoptVersion.Trim()
            };
            var res = await Task.Run(() => _adoptionService.AdoptExistingDirectoryAsync(request));
            ReportInstalled(res);

            if (res.Succeeded && !string.IsNullOrWhiteSpace(ScanDirectoryPath) && Directory.Exists(ScanDirectoryPath.Trim()))
            {
                await ScanAsync();
            }

            AdoptStatusText = res.Succeeded
                ? HangarLocalizer.Format("Portable.AdoptSuccess", res.PackageId, res.Version ?? "-")
                : (res.Message ?? HangarLocalizer.Get("Portable.AdoptMissingFolder"));
        }, text => AdoptStatusText = text);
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
    private async Task InspectReleaseAsync()
    {
        if (string.IsNullOrWhiteSpace(RepoOrUrl))
        {
            return;
        }

        await RunAsync("Portable.StatusInspectFailed", async () =>
        {
            StatusText = HangarLocalizer.Format("Portable.StatusFetching", RepoOrUrl);
            string repo = RepoOrUrl.Trim();
            _lastRelease = await Task.Run(() => _portableProvider.GetLatestReleaseAsync(repo));
            LatestTagInfo = HangarLocalizer.Format(
                "Portable.LatestTagInfo",
                _lastRelease.Repository,
                _lastRelease.TagName,
                _lastRelease.Assets.Count,
                _lastRelease.FromNotModifiedCache);
            ReScoreLastRelease();
            StatusText = HangarLocalizer.Get("Portable.StatusScoringDone");
        });
    }

    /// <summary>A rule that cannot be used is reported, and the last usable ranking stays.</summary>
    [RelayCommand]
    private void ReScoreLastRelease()
    {
        string? rule = string.IsNullOrWhiteSpace(CustomRule) ? null : CustomRule.Trim();
        var mode = PortableSpecParser.ResolveMatchMode(rule, MatchMode);
        try
        {
            if (rule is not null)
            {
                _ = HeuristicAssetScorer.CompileCustomRule(rule, mode);
            }

            var scored = _assetScorer.ScoreAssets(
                _lastRelease?.Assets ?? [],
                EnumDatabaseConversions.GetHostArchitecture(),
                rule,
                mode);

            ScoredAssets.Clear();
            foreach (var s in scored)
            {
                ScoredAssets.Add(s);
            }

            RuleError = string.Empty;
        }
        catch (RegexParseException ex)
        {
            RuleError = HangarLocalizer.Format("Portable.RuleInvalid", ex.Message);
        }
        catch (RegexMatchTimeoutException)
        {
            RuleError = HangarLocalizer.Get("Portable.RuleTooSlow");
        }
    }

    [RelayCommand]
    private async Task InstallPortableAsync()
    {
        if (string.IsNullOrWhiteSpace(RepoOrUrl))
        {
            return;
        }

        if (RuleError.Length > 0)
        {
            StatusText = RuleError;
            return;
        }

        var shims = new List<ShimDefinition>();
        foreach (string spec in SplitList(ShimsSpec))
        {
            if (!PortableSpecParser.TryParseShim(spec, out var shim))
            {
                StatusText = HangarLocalizer.Format("Portable.ShimInvalid", spec);
                return;
            }

            shims.Add(shim);
        }

        await RunOperationAsync("Portable.StatusInstallError", async () =>
        {
            string effectiveId = string.IsNullOrWhiteSpace(AppId) ? RepoOrUrl.Trim() : AppId.Trim();
            if (!await _dialogService.ConfirmMotwRemovalAsync(effectiveId, RepoOrUrl))
            {
                return;
            }

            var request = new PackageInstallRequest
            {
                PackageId = effectiveId,
                RepoUrl = RepoOrUrl.Trim(),
                AssetMatchRule = string.IsNullOrWhiteSpace(CustomRule) ? null : CustomRule.Trim(),
                AssetMatchMode = PortableSpecParser.ResolveMatchMode(CustomRule, MatchMode),
                Shims = shims,
                PersistPaths = SplitList(PersistSpec),
                RunDefenderScan = RunDefenderScan,
                RequireChecksumVerification = RequireChecksum,
                ConfirmedMotwRemoval = true
            };
            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var res = await Task.Run(() => _portableProvider.InstallAsync(request, progress));

            StatusText = DescribeResult(res, effectiveId, "Portable.StatusInstalled", "Catalog.StatusInstallFailed");
            ReportInstalled(res);
        });
    }

    private static string[] SplitList(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
