using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.App.ViewModels;

public sealed partial class CatalogViewModel(
    PackageOrchestrator orchestrator,
    DialogService dialogService) : ObservableObject
{
    [ObservableProperty] public partial string SearchQuery { get; set; } = string.Empty;
    [ObservableProperty] public partial string SelectedProviderFilter { get; set; } = "All";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Search packages across WinGet (COM), Scoop (Native JSON), and GitHub Releases.";

    public ObservableCollection<PackageSearchResult> Results { get; } = [];
    public string[] ProviderFilters { get; } = ["All", "WinGet", "Scoop", "Portable"];

    [RelayCommand]
    private async Task SearchAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            StatusText = "Enter a package name, ID, or GitHub repository keyword to search.";
            return;
        }

        IsBusy = true;
        StatusText = $"Searching '{SearchQuery}'...";
        try
        {
            PackageProviderKind? filter = SelectedProviderFilter switch
            {
                "WinGet" => PackageProviderKind.WinGet,
                "Scoop" => PackageProviderKind.Scoop,
                "Portable" => PackageProviderKind.Portable,
                _ => null
            };

            var found = await orchestrator.SearchAllAsync(SearchQuery, filter, 20, cancellationToken);
            Results.Clear();
            foreach (var item in found)
            {
                Results.Add(item);
            }

            StatusText = $"Found {Results.Count} package(s).";
        }
        catch (Exception ex)
        {
            StatusText = $"Search failed: {ex.Message}";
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

        bool confirmed = await dialogService.ConfirmMotwRemovalAsync(item.DisplayName, $"{item.Provider}/{item.Source}");
        if (!confirmed)
        {
            return;
        }

        IsBusy = true;
        StatusText = $"Installing {item.DisplayName}...";
        try
        {
            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var result = await orchestrator.InstallAsync(item.Provider, new PackageInstallRequest
            {
                PackageId = item.PackageId,
                Source = item.Source,
                RepoUrl = item.Provider == PackageProviderKind.Portable ? item.PackageId : null,
                ConfirmedMotwRemoval = true
            }, progress, cancellationToken);

            StatusText = result.Message ?? (result.Succeeded ? "Installed." : "Install failed.");
        }
        catch (Exception ex)
        {
            StatusText = $"Install error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class InstalledViewModel(
    PackageOrchestrator orchestrator,
    HangarRepository repository,
    PortableRuntimeService portableRuntime) : ObservableObject
{
    private List<InstalledPackageRecord> _allItems = [];

    [ObservableProperty] public partial string FilterText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Click Refresh to enumerate WinGet COM, Scoop, and Portable packages.";
    [ObservableProperty] public partial InstalledPackageRecord? SelectedPackage { get; set; }

    public ObservableCollection<InstalledPackageRecord> FilteredPackages { get; } = [];
    public ObservableCollection<PackageVersionRecord> SelectedVersionHistory { get; } = [];

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    partial void OnSelectedPackageChanged(InstalledPackageRecord? value)
    {
        _ = LoadVersionHistoryAsync(value);
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = "Loading installed packages via WinGet COM, native Scoop JSON, and SQLite...";
        try
        {
            var items = await orchestrator.GetAllInstalledAsync(cancellationToken: cancellationToken);
            _allItems = items.ToList();
            ApplyFilter();
            StatusText = $"Loaded {_allItems.Count} installed packages.";
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to enumerate packages: {ex.Message}";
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
        StatusText = $"Uninstalling {pkg.DisplayName} (preserving persist data)...";
        try
        {
            var res = await orchestrator.UninstallAsync(pkg.Provider, new PackageUninstallRequest
            {
                PackageId = pkg.PackageId,
                Source = pkg.Source,
                PurgePersistData = false
            }, cancellationToken: cancellationToken);
            StatusText = res.Message ?? "Uninstall finished.";
            if (res.Succeeded)
            {
                await RefreshAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Uninstall failed: {ex.Message}";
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
            var res = await portableRuntime.RollbackAsync(SelectedPackage.PackageId, version.Version, SelectedPackage.Source, cancellationToken: cancellationToken);
            StatusText = res.Message ?? "Rollback finished.";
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

        var versions = await repository.GetVersionHistoryAsync(pkg.Id);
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

public sealed partial class UpdatesViewModel(
    PackageOrchestrator orchestrator,
    DialogService dialogService) : ObservableObject
{
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "ETag 304 caching prevents GitHub rate-limit exhaustion during checks.";

    public ObservableCollection<PackageUpdateInfo> Updates { get; } = [];

    [RelayCommand]
    private async Task CheckUpdatesAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = "Checking WinGet COM, Scoop buckets, and ETag-cached GitHub/GitLab releases...";
        try
        {
            var items = await orchestrator.CheckAllUpdatesAsync(cancellationToken: cancellationToken);
            Updates.Clear();
            foreach (var u in items)
            {
                Updates.Add(u);
            }

            StatusText = Updates.Count == 0
                ? "Everything is up to date."
                : $"{Updates.Count} update(s) available.";
        }
        catch (Exception ex)
        {
            StatusText = $"Update check failed: {ex.Message}";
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
        StatusText = $"Upgrading {item.DisplayName} ({item.InstalledVersion} -> {item.AvailableVersion})...";
        try
        {
            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var res = await orchestrator.UpgradeAsync(item.Provider, new PackageUpgradeRequest
            {
                PackageId = item.PackageId,
                Source = item.Source,
                ConfirmedMotwRemoval = true
            }, progress, cancellationToken);

            if (res.DeferredSwap && res.LockingProcesses is { Count: > 0 })
            {
                bool closeNow = await dialogService.ConfirmCloseLockingProcessesAsync(item.DisplayName, res.LockingProcesses);
                if (closeNow)
                {
                    res = await orchestrator.UpgradeAsync(item.Provider, new PackageUpgradeRequest
                    {
                        PackageId = item.PackageId,
                        Source = item.Source,
                        ForceCloseLockingProcesses = true,
                        ConfirmedMotwRemoval = true
                    }, progress, cancellationToken);
                }
            }

            StatusText = res.Message ?? "Upgrade complete.";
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
    private async Task UpgradeAllAsync(CancellationToken cancellationToken)
    {
        var snapshot = Updates.Where(u => !u.IsPinned).ToList();
        foreach (var item in snapshot)
        {
            await UpgradeSingleAsync(item, cancellationToken);
        }
    }
}

public sealed partial class PortableViewModel(
    IPortableReleaseProvider portableProvider,
    HeuristicAssetScorer assetScorer,
    HangarRepository repository,
    DialogService dialogService) : ObservableObject
{
    [ObservableProperty] public partial string RepoOrUrl { get; set; } = "BurntSushi/ripgrep";
    [ObservableProperty] public partial string AppId { get; set; } = string.Empty;
    [ObservableProperty] public partial string CustomRule { get; set; } = string.Empty;
    [ObservableProperty] public partial string SelectedMatchMode { get; set; } = "Heuristic";
    [ObservableProperty] public partial string ShimsSpec { get; set; } = string.Empty;
    [ObservableProperty] public partial string PersistSpec { get; set; } = string.Empty;
    [ObservableProperty] public partial bool RunDefenderScan { get; set; }
    [ObservableProperty] public partial bool RequireChecksum { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Inspect any GitHub/GitLab repository to preview heuristic asset scoring or test Regex/Glob rules.";
    [ObservableProperty] public partial string LatestTagInfo { get; set; } = string.Empty;

    private ReleaseDescriptor? _lastRelease;

    public string[] MatchModes { get; } = ["Heuristic", "Regex", "Glob"];
    public ObservableCollection<AssetScoreResult> ScoredAssets { get; } = [];
    public ObservableCollection<InstalledPackageRecord> PortableApps { get; } = [];

    [RelayCommand]
    private async Task LoadPortableAppsAsync(CancellationToken cancellationToken)
    {
        var list = await repository.GetInstalledPackagesAsync(PackageProviderKind.Portable, cancellationToken);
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
        StatusText = $"Fetching latest release for {RepoOrUrl} (ETag cached)...";
        try
        {
            _lastRelease = await portableProvider.GetLatestReleaseAsync(RepoOrUrl.Trim(), cancellationToken: cancellationToken);
            LatestTagInfo = $"{_lastRelease.Repository} {_lastRelease.TagName} ({_lastRelease.Assets.Count} assets, ETag304={_lastRelease.FromNotModifiedCache})";
            ReScoreLastRelease();
            StatusText = "Asset scoring complete.";
        }
        catch (Exception ex)
        {
            StatusText = $"Inspection failed: {ex.Message}";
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

        var mode = EnumDatabaseConversions.ParseAssetMatchMode(SelectedMatchMode);
        var scored = assetScorer.ScoreAssets(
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
        bool confirmed = await dialogService.ConfirmMotwRemovalAsync(effectiveId, RepoOrUrl);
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
                : EnumDatabaseConversions.ParseAssetMatchMode(SelectedMatchMode);

            var progress = new Progress<OperationProgress>(p => StatusText = $"[{p.Stage}] {p.Message}");
            var res = await portableProvider.InstallAsync(new PackageInstallRequest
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

            StatusText = res.Message ?? "Portable install finished.";
            await LoadPortableAppsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            StatusText = $"Portable install error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class RehydrationViewModel(
    PackageOrchestrator orchestrator,
    RehydrationEngine rehydrationEngine,
    HangarPaths paths,
    DialogService dialogService) : ObservableObject
{
    [ObservableProperty] public partial string ManifestPath { get; set; } = paths.DefaultManifestPath;
    [ObservableProperty] public partial string ManifestToml { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }
    [ObservableProperty] public partial string StatusText { get; set; } = "Export your current machine state or load a hangar.toml manifest to compute the diff.";

    public ObservableCollection<RehydrationAction> PlannedActions { get; } = [];
    public ObservableCollection<string> ExecutionLog { get; } = [];

    [RelayCommand]
    private async Task ExportCurrentMachineAsync(CancellationToken cancellationToken)
    {
        IsBusy = true;
        StatusText = "Exporting WinGet, Scoop, and Portable state to hangar.toml...";
        try
        {
            var manifest = await orchestrator.ExportManifestAsync(includeLiveExternalProviders: true, cancellationToken: cancellationToken);
            ManifestToml = HangarTomlSerializer.Serialize(manifest);
            await HangarTomlSerializer.WriteFileAsync(ManifestPath, manifest, cancellationToken);
            StatusText = $"Exported machine state to {ManifestPath}.";
        }
        catch (Exception ex)
        {
            StatusText = $"Export failed: {ex.Message}";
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
                StatusText = "Manifest editor is empty and file does not exist.";
                return;
            }
        }

        IsBusy = true;
        try
        {
            var manifest = HangarTomlSerializer.Parse(ManifestToml);
            var plan = await rehydrationEngine.PlanAsync(manifest, includeLiveExternalProviders: true, cancellationToken);

            PlannedActions.Clear();
            foreach (var action in plan.Actions)
            {
                PlannedActions.Add(action);
            }

            StatusText = plan.HasChanges
                ? $"Diff computed: {plan.Actions.Count} action(s) planned, {plan.UnchangedPackageKeys.Count} unchanged."
                : $"Machine state is fully converged ({plan.UnchangedPackageKeys.Count} unchanged).";
        }
        catch (Exception ex)
        {
            StatusText = $"TOML parse/diff failed: {ex.Message}";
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

        bool confirmed = await dialogService.ConfirmMotwRemovalAsync("hangar.toml Rehydration", ManifestPath);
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

            var summary = await rehydrationEngine.ApplyAsync(
                manifest,
                confirmedMotwRemoval: true,
                includeLiveExternalProviders: true,
                progress: progress,
                cancellationToken: cancellationToken);

            ProgressPercent = 100;
            StatusText = $"Rehydration complete in {summary.TotalDuration.TotalSeconds:F1}s: {summary.SucceededCount} succeeded, {summary.FailedCount} failed.";
        }
        catch (Exception ex)
        {
            StatusText = $"Rehydration error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}

public sealed partial class SettingsViewModel(
    HangarPaths paths,
    HangarRepository repository,
    CredentialVaultService vault,
    DefenderScanner defenderScanner,
    SelfUpdateService selfUpdateService) : ObservableObject
{
    private SelfUpdateCheckResult? _lastAppUpdateCheck;

    [ObservableProperty] public partial string HangarRoot { get; set; } = paths.RootDirectory;
    [ObservableProperty] public partial string CurrentAppVersion { get; set; } = $"v{SelfUpdateService.GetCurrentVersion()}";
    [ObservableProperty] public partial string AppUpdateStatus { get; set; } = $"Checks GitHub Releases ({SelfUpdateService.DefaultRepository}) with ETag 304 caching and SHA-256 verification.";
    [ObservableProperty] public partial bool IsAppUpdateAvailable { get; set; }
    [ObservableProperty] public partial bool IsCheckingAppUpdate { get; set; }
    [ObservableProperty] public partial string GitHubTokenStatus { get; set; } = "Checking...";
    [ObservableProperty] public partial string GitLabTokenStatus { get; set; } = "Checking...";
    [ObservableProperty] public partial string GitHubTokenInput { get; set; } = string.Empty;
    [ObservableProperty] public partial string GitLabTokenInput { get; set; } = string.Empty;
    [ObservableProperty] public partial string ProxyUrl { get; set; } = string.Empty;
    [ObservableProperty] public partial string MirrorPrefix { get; set; } = string.Empty;
    [ObservableProperty] public partial string DefenderStatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusText { get; set; } = "Tokens are stored exclusively in Windows Credential Manager (CredWriteW/CredReadW).";

    public ObservableCollection<AuditLogRecord> RecentAuditLogs { get; } = [];

    [RelayCommand]
    private async Task CheckAppUpdateAsync(CancellationToken cancellationToken)
    {
        IsCheckingAppUpdate = true;
        AppUpdateStatus = $"Checking {SelfUpdateService.DefaultRepository} for newer Hangar releases...";
        try
        {
            var check = await selfUpdateService.CheckForUpdateAsync(cancellationToken: cancellationToken);
            _lastAppUpdateCheck = check;
            IsAppUpdateAvailable = check.IsUpdateAvailable;
            AppUpdateStatus = check.IsUpdateAvailable
                ? $"Update available: v{check.CurrentVersion} -> v{check.LatestVersion} ({check.SelectedAsset?.Name ?? "release archive"})"
                : $"Hangar v{check.CurrentVersion} is up to date (latest: v{check.LatestVersion}).";
        }
        catch (Exception ex)
        {
            IsAppUpdateAvailable = false;
            AppUpdateStatus = $"Update check failed: {ex.Message}";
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
            var result = await selfUpdateService.DownloadStageAndLaunchUpdaterAsync(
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
            AppUpdateStatus = $"Self-update failed: {ex.Message}";
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        GitHubTokenStatus = vault.HasSecret(CredentialVaultService.GitHubTargetName)
            ? "Configured in Windows Credential Manager"
            : "Not configured (anonymous + ETag 304 active)";
        GitLabTokenStatus = vault.HasSecret(CredentialVaultService.GitLabTargetName)
            ? "Configured in Windows Credential Manager"
            : "Not configured (anonymous + ETag 304 active)";

        ProxyUrl = await repository.GetProviderSettingAsync("network", "proxy_url", cancellationToken) ?? string.Empty;
        MirrorPrefix = await repository.GetProviderSettingAsync("network", "mirror_prefix", cancellationToken) ?? string.Empty;
        DefenderStatusText = defenderScanner.ResolveMpCmdRunPath() ?? "Unavailable";

        var logs = await repository.GetRecentAuditLogsAsync(50, cancellationToken);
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

        vault.StoreSecret(CredentialVaultService.GitHubTargetName, GitHubTokenInput.Trim());
        GitHubTokenInput = string.Empty;
        StatusText = "Saved GitHub token to Windows Credential Manager.";
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task DeleteGitHubTokenAsync(CancellationToken cancellationToken)
    {
        vault.DeleteSecret(CredentialVaultService.GitHubTargetName);
        StatusText = "Removed GitHub token from Windows Credential Manager.";
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task SaveGitLabTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(GitLabTokenInput))
        {
            return;
        }

        vault.StoreSecret(CredentialVaultService.GitLabTargetName, GitLabTokenInput.Trim());
        GitLabTokenInput = string.Empty;
        StatusText = "Saved GitLab token to Windows Credential Manager.";
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task DeleteGitLabTokenAsync(CancellationToken cancellationToken)
    {
        vault.DeleteSecret(CredentialVaultService.GitLabTargetName);
        StatusText = "Removed GitLab token from Windows Credential Manager.";
        await LoadAsync(cancellationToken);
    }

    [RelayCommand]
    private async Task SaveNetworkSettingsAsync(CancellationToken cancellationToken)
    {
        await repository.SetProviderSettingAsync("network", "proxy_url", ProxyUrl.Trim(), cancellationToken);
        await repository.SetProviderSettingAsync("network", "mirror_prefix", MirrorPrefix.Trim(), cancellationToken);
        StatusText = "Saved network proxy and mirror prefix settings.";
    }

    [RelayCommand]
    private void EnsureShimsInPath()
    {
        bool changed = UserPathManager.EnsureShimsDirectoryInUserPath();
        StatusText = changed
            ? $"Added {UserPathManager.CanonicalShimsToken} to user PATH and broadcast WM_SETTINGCHANGE."
            : $"{UserPathManager.CanonicalShimsToken} is already configured in user PATH.";
    }
}
