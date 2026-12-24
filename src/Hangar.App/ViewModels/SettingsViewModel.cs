using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.App.Services;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.App.ViewModels;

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
