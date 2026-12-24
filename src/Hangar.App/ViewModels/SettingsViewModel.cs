using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Networking;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Portable;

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
    private IReadOnlyList<string> _ignoredSettings;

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

    /// <summary>The server the GitLab token is for; empty for gitlab.com.</summary>
    [ObservableProperty] public partial string GitLabHost { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNetworkError))]
    public partial string NetworkError { get; private set; } = string.Empty;

    public bool HasNetworkError => NetworkError.Length > 0;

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
        NetworkOptions networkOptions,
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
        _ignoredSettings = networkOptions.IgnoredSettings;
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

    partial void OnGitLabHostChanged(string value) => ShowGitLabTokenStatus();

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
        ShowGitLabTokenStatus();
        ShowIgnoredSettings();
        DefenderStatusText = _defenderScanner.ResolveMpCmdRunPath() ?? HangarLocalizer.Get("Common.Unavailable");
        PrivilegeStatusText = HangarLocalizer.Get(IsElevated ? "Privilege.StatusElevated" : "Privilege.StatusStandard");

        if (resetStatuses)
        {
            StatusText = HangarLocalizer.Get("Settings.StatusInitial");
        }
    }

    private void ShowIgnoredSettings() => WarningText = string.Join(
        Environment.NewLine,
        _ignoredSettings.Select(key => HangarLocalizer.Get(
            key == NetworkSettings.ProxyUrlKey ? "Settings.ProxyIgnored" : "Settings.MirrorIgnored")));

    private void ShowGitLabTokenStatus() => GitLabTokenStatus = ResolveGitLabServer() is { } server
        ? $"{server.Host}: {HangarLocalizer.Get(_tokens.Contains(server.TokenTarget) ? "Settings.TokenConfigured" : "Settings.TokenAnonymous")}"
        : HangarLocalizer.Get("Settings.GitLabHostInvalid");

    /// <summary>Accepts a host name or any https address on the server; null when Hangar would never send a token there.</summary>
    private (string Host, string TokenTarget)? ResolveGitLabServer()
    {
        string input = GitLabHost.Trim();
        if (input.Length == 0)
        {
            input = "gitlab.com";
        }

        return Uri.TryCreate(input.Contains("://", StringComparison.Ordinal) ? input : $"https://{input}", UriKind.Absolute, out var uri) &&
            uri.Host.Length > 0 &&
            GitLabReleaseClient.ResolveTokenTarget(uri) is { } target
                ? (uri.Host, target)
                : null;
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

        ProxyUrl = await _repository.GetProviderSettingAsync(NetworkSettings.ProviderKey, NetworkSettings.ProxyUrlKey) ?? string.Empty;
        MirrorPrefix = await _repository.GetProviderSettingAsync(NetworkSettings.ProviderKey, NetworkSettings.MirrorPrefixKey) ?? string.Empty;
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

        if (ResolveGitLabServer() is not { } server)
        {
            StatusText = HangarLocalizer.Get("Settings.GitLabHostInvalid");
            return;
        }

        _tokens.Store(server.TokenTarget, GitLabTokenInput.Trim());
        GitLabTokenInput = string.Empty;
        StatusText = HangarLocalizer.Get("Settings.StatusSavedGitLabToken");
        await LoadSettingsAsync();
    });

    [RelayCommand]
    private Task DeleteGitLabTokenAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        if (ResolveGitLabServer() is not { } server)
        {
            StatusText = HangarLocalizer.Get("Settings.GitLabHostInvalid");
            return;
        }

        _tokens.Delete(server.TokenTarget);
        StatusText = HangarLocalizer.Get("Settings.StatusRemovedGitLabToken");
        await LoadSettingsAsync();
    });

    [RelayCommand]
    private Task SaveNetworkSettingsAsync() => RunAsync("Settings.StatusFailed", async () =>
    {
        string proxyUrl = ProxyUrl.Trim();
        string mirrorPrefix = MirrorPrefix.Trim();
        var errors = new List<string>();
        if (proxyUrl.Length > 0 && !NetworkSettings.IsValidProxyUrl(proxyUrl))
        {
            errors.Add(HangarLocalizer.Get("Settings.ProxyInvalid"));
        }

        if (mirrorPrefix.Length > 0 && !NetworkSettings.IsValidMirrorPrefix(mirrorPrefix))
        {
            errors.Add(HangarLocalizer.Get("Settings.MirrorInvalid"));
        }

        NetworkError = string.Join(Environment.NewLine, errors);
        if (HasNetworkError)
        {
            return;
        }

        await _repository.SetProviderSettingAsync(NetworkSettings.ProviderKey, NetworkSettings.ProxyUrlKey, proxyUrl);
        await _repository.SetProviderSettingAsync(NetworkSettings.ProviderKey, NetworkSettings.MirrorPrefixKey, mirrorPrefix);
        _ignoredSettings = [];
        ShowIgnoredSettings();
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
