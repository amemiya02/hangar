using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.App.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly HangarPaths _paths;
    private readonly HangarRepository _repository;
    private readonly ITokenStore _tokens;
    private readonly DefenderScanner _defenderScanner;
    private readonly SelfUpdateService _selfUpdateService;
    private readonly IShellService _shell;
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

    public bool IsElevated => _shell.IsElevated;
    public bool CanRestartAsAdmin => !IsElevated;

    public ObservableCollection<LocalizedOption> LanguageOptions { get; } = [];
    public ObservableCollection<AuditLogRecord> RecentAuditLogs { get; } = [];

    public SettingsViewModel(
        HangarPaths paths,
        HangarRepository repository,
        ITokenStore tokens,
        DefenderScanner defenderScanner,
        SelfUpdateService selfUpdateService,
        IShellService shell,
        PackageOperations operations,
        AuditLogger auditLogger)
        : base(operations, auditLogger)
    {
        _paths = paths;
        _repository = repository;
        _tokens = tokens;
        _defenderScanner = defenderScanner;
        _selfUpdateService = selfUpdateService;
        _shell = shell;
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

        _ = RunAsync("Settings.StatusFailed", () => ApplyLanguagePreferenceAsync(value.Value));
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
            AppUpdateStatus = DescribeAppUpdate(_lastAppUpdateCheck);
        }
        else if (resetStatuses || !IsCheckingAppUpdate)
        {
            AppUpdateStatus = HangarLocalizer.Format("Settings.AppUpdateInitial", SelfUpdateService.DefaultRepository);
        }

        GitHubTokenStatus = _tokens.Contains(CredentialVaultService.GitHubTargetName)
            ? HangarLocalizer.Get("Settings.TokenConfigured")
            : HangarLocalizer.Get("Settings.TokenAnonymous");
        GitLabTokenStatus = _tokens.Contains(CredentialVaultService.GitLabTargetName)
            ? HangarLocalizer.Get("Settings.TokenConfigured")
            : HangarLocalizer.Get("Settings.TokenAnonymous");
        DefenderStatusText = _defenderScanner.ResolveMpCmdRunPath() ?? HangarLocalizer.Get("Common.Unavailable");
        PrivilegeStatusText = HangarLocalizer.Get(IsElevated ? "Privilege.StatusElevated" : "Privilege.StatusStandard");

        if (resetStatuses)
        {
            StatusText = HangarLocalizer.Get("Settings.StatusInitial");
        }
    }

    private static string DescribeAppUpdate(SelfUpdateCheckResult check) => check.IsUpdateAvailable
        ? HangarLocalizer.Format(
            "Settings.AppUpdateAvailable",
            check.CurrentVersion,
            check.LatestVersion,
            check.SelectedAsset?.Name ?? HangarLocalizer.Get("Settings.AppUpdateArchiveFallback"))
        : HangarLocalizer.Format("Settings.AppUpdateUpToDate", check.CurrentVersion, check.LatestVersion);

    [RelayCommand]
    private Task CheckAppUpdateAsync() =>
        RunAsync("Settings.AppUpdateCheckFailed", CheckForAppUpdateAsync, text => AppUpdateStatus = text);

    private async Task CheckForAppUpdateAsync()
    {
        IsCheckingAppUpdate = true;
        IsAppUpdateAvailable = false;
        AppUpdateStatus = HangarLocalizer.Format("Settings.AppUpdateChecking", SelfUpdateService.DefaultRepository);
        try
        {
            _lastAppUpdateCheck = await Task.Run(() => _selfUpdateService.CheckForUpdateAsync());
            IsAppUpdateAvailable = _lastAppUpdateCheck.IsUpdateAvailable;
            AppUpdateStatus = DescribeAppUpdate(_lastAppUpdateCheck);
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private Task ApplyAppUpdateAndRestartAsync() => RunOperationAsync("Settings.AppUpdateFailed", async () =>
    {
        if (_lastAppUpdateCheck is null || !_lastAppUpdateCheck.IsUpdateAvailable)
        {
            await CheckForAppUpdateAsync();
            if (_lastAppUpdateCheck is null || !_lastAppUpdateCheck.IsUpdateAvailable)
            {
                return;
            }
        }

        IsCheckingAppUpdate = true;
        try
        {
            var progress = new Progress<OperationProgress>(p => AppUpdateStatus = $"[{p.Stage}] {p.Message}");
            var result = await Task.Run(() => _selfUpdateService.DownloadStageAndLaunchUpdaterAsync(
                _lastAppUpdateCheck,
                relaunchExecutableOverride: Environment.ProcessPath,
                progress: progress));

            AppUpdateStatus = result.Message;
            if (result.Succeeded && result.RestartRequired)
            {
                _shell.RestartForSelfUpdate();
            }
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }, text => AppUpdateStatus = text);

    [RelayCommand]
    private Task LoadAsync() => RunAsync("Settings.StatusFailed", LoadSettingsAsync);

    private async Task LoadSettingsAsync()
    {
        RefreshLocalizedLabels(resetStatuses: false);

        ProxyUrl = await _repository.GetProviderSettingAsync("network", "proxy_url") ?? string.Empty;
        MirrorPrefix = await _repository.GetProviderSettingAsync("network", "mirror_prefix") ?? string.Empty;
        CustomPortableDirInput = await _repository.GetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey) ?? string.Empty;

        var logs = await _repository.GetRecentAuditLogsAsync(50);
        RecentAuditLogs.Clear();
        foreach (var l in logs)
        {
            RecentAuditLogs.Add(l);
        }
    }

    [RelayCommand]
    private Task SaveGitHubTokenAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        if (string.IsNullOrWhiteSpace(GitHubTokenInput))
        {
            return;
        }

        _tokens.Store(CredentialVaultService.GitHubTargetName, GitHubTokenInput.Trim());
        GitHubTokenInput = string.Empty;
        StatusText = HangarLocalizer.Get("Settings.StatusSavedGitHubToken");
        await LoadSettingsAsync();
    });

    [RelayCommand]
    private Task DeleteGitHubTokenAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        _tokens.Delete(CredentialVaultService.GitHubTargetName);
        StatusText = HangarLocalizer.Get("Settings.StatusRemovedGitHubToken");
        await LoadSettingsAsync();
    });

    [RelayCommand]
    private Task SaveGitLabTokenAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        if (string.IsNullOrWhiteSpace(GitLabTokenInput))
        {
            return;
        }

        _tokens.Store(CredentialVaultService.GitLabTargetName, GitLabTokenInput.Trim());
        GitLabTokenInput = string.Empty;
        StatusText = HangarLocalizer.Get("Settings.StatusSavedGitLabToken");
        await LoadSettingsAsync();
    });

    [RelayCommand]
    private Task DeleteGitLabTokenAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        _tokens.Delete(CredentialVaultService.GitLabTargetName);
        StatusText = HangarLocalizer.Get("Settings.StatusRemovedGitLabToken");
        await LoadSettingsAsync();
    });

    [RelayCommand]
    private Task SaveNetworkSettingsAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        await _repository.SetProviderSettingAsync("network", "proxy_url", ProxyUrl.Trim());
        await _repository.SetProviderSettingAsync("network", "mirror_prefix", MirrorPrefix.Trim());
        StatusText = HangarLocalizer.Get("Settings.StatusSavedNetwork");
    });

    [RelayCommand]
    private Task EnsureShimsInPathAsync() => RunAsync("Settings.StatusFailed", () =>
    {
        StatusText = HangarLocalizer.Format(
            _shell.EnsureShimsInUserPath() ? "Settings.StatusPathAdded" : "Settings.StatusPathAlreadySet",
            UserPathManager.CanonicalShimsToken);
        return Task.CompletedTask;
    });

    [RelayCommand]
    private Task SavePortableDirectoryAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        string raw = CustomPortableDirInput.Trim();
        if (raw.Length == 0)
        {
            await UseDefaultPortableDirectoryAsync();
            return;
        }

        string full = Path.GetFullPath(raw);
        Directory.CreateDirectory(full);
        await _repository.SetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey,
            full);
        _paths.SetCustomAppsDirectory(full);
        CustomPortableDirInput = _paths.AppsDirectory;
        StatusText = HangarLocalizer.Format("Settings.StatusPortableDirSaved", _paths.AppsDirectory);
    });

    [RelayCommand]
    private Task ResetPortableDirectoryAsync() => RunAsync("Settings.StatusFailed", UseDefaultPortableDirectoryAsync);

    private async Task UseDefaultPortableDirectoryAsync()
    {
        await _repository.SetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey,
            string.Empty);
        _paths.SetCustomAppsDirectory(null);
        CustomPortableDirInput = string.Empty;
        StatusText = HangarLocalizer.Format("Settings.StatusPortableDirReset", _paths.AppsDirectory);
    }

    [RelayCommand]
    private Task RestartAsAdminAsync() => RunOperationAsync("Privilege.Failed", () =>
    {
        StatusText = ElevationText.ForFailure(_shell.RestartAsAdministrator("settings", autoUpgradeWinGet: false)) ?? StatusText;
        return Task.CompletedTask;
    });
}
