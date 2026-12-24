using CommunityToolkit.Mvvm.ComponentModel;
using Hangar.Core.Localization;
using Microsoft.UI.Dispatching;

namespace Hangar.App.Services;

/// <summary>
/// Reactive WinUI 3 localization binding source backed by HangarLocalizer (.resx).
/// Exposes strongly-typed properties for compile-time-safe {x:Bind} and {Binding}
/// and refreshes all active UI surfaces immediately when the language changes.
/// </summary>
public sealed class LocalizationProvider : ObservableObject
{
    public static LocalizationProvider Instance { get; } = new();

    private DispatcherQueue? _dispatcherQueue;

    private LocalizationProvider()
    {
        HangarLocalizer.LanguageChanged += OnLanguageChanged;
    }

    public void AttachDispatcher(DispatcherQueue dispatcherQueue)
    {
        _dispatcherQueue = dispatcherQueue;
    }

    private void OnLanguageChanged()
    {
        if (_dispatcherQueue is not null && !_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(NotifyAllChanged);
        }
        else
        {
            NotifyAllChanged();
        }
    }

    public void NotifyAllChanged() => OnPropertyChanged(string.Empty);

    // Shell & Navigation
    public string AppWindowTitle => HangarLocalizer.Get("App.WindowTitle");
    public string AppSubtitleTag => HangarLocalizer.Get("App.SubtitleTag");
    public string NavCatalog => HangarLocalizer.Get("Nav.Catalog");
    public string NavInstalled => HangarLocalizer.Get("Nav.Installed");
    public string NavUpdates => HangarLocalizer.Get("Nav.Updates");
    public string NavPortable => HangarLocalizer.Get("Nav.Portable");
    public string NavRehydration => HangarLocalizer.Get("Nav.Rehydration");
    public string NavSettings => HangarLocalizer.Get("Nav.Settings");
    public string BannerUpdateAvailableDefaultTitle => HangarLocalizer.Get("Banner.UpdateAvailableDefaultTitle");
    public string BannerUpdateAndRestart => HangarLocalizer.Get("Banner.UpdateAndRestart");

    // Common Buttons
    public string CommonSearch => HangarLocalizer.Get("Common.Search");
    public string CommonInstall => HangarLocalizer.Get("Common.Install");
    public string CommonUninstall => HangarLocalizer.Get("Common.Uninstall");
    public string CommonRefresh => HangarLocalizer.Get("Common.Refresh");
    public string CommonActivate => HangarLocalizer.Get("Common.Activate");
    public string CommonUpgrade => HangarLocalizer.Get("Common.Upgrade");
    public string CommonDelete => HangarLocalizer.Get("Common.Delete");

    // Catalog Page
    public string CatalogTitle => HangarLocalizer.Get("Catalog.Title");
    public string CatalogSubtitle => HangarLocalizer.Get("Catalog.Subtitle");
    public string CatalogSearchPlaceholder => HangarLocalizer.Get("Catalog.SearchPlaceholder");

    // Installed Page
    public string InstalledTitle => HangarLocalizer.Get("Installed.Title");
    public string InstalledSubtitle => HangarLocalizer.Get("Installed.Subtitle");
    public string InstalledFilterPlaceholder => HangarLocalizer.Get("Installed.FilterPlaceholder");
    public string InstalledRetainedVersionsTitle => HangarLocalizer.Get("Installed.RetainedVersionsTitle");

    // Updates Page
    public string UpdatesTitle => HangarLocalizer.Get("Updates.Title");
    public string UpdatesSubtitle => HangarLocalizer.Get("Updates.Subtitle");
    public string UpdatesCheckButton => HangarLocalizer.Get("Updates.CheckButton");
    public string UpdatesUpgradeAllButton => HangarLocalizer.Get("Updates.UpgradeAllButton");

    // Portable Runtime Page
    public string PortableTitle => HangarLocalizer.Get("Portable.Title");
    public string PortableSubtitle => HangarLocalizer.Get("Portable.Subtitle");
    public string PortableRepoHeader => HangarLocalizer.Get("Portable.RepoHeader");
    public string PortableAppIdHeader => HangarLocalizer.Get("Portable.AppIdHeader");
    public string PortableAppIdPlaceholder => HangarLocalizer.Get("Portable.AppIdPlaceholder");
    public string PortableInspectButton => HangarLocalizer.Get("Portable.InspectButton");
    public string PortableMatchModeHeader => HangarLocalizer.Get("Portable.MatchModeHeader");
    public string PortableCustomRuleHeader => HangarLocalizer.Get("Portable.CustomRuleHeader");
    public string PortableCustomRulePlaceholder => HangarLocalizer.Get("Portable.CustomRulePlaceholder");
    public string PortableTestRuleButton => HangarLocalizer.Get("Portable.TestRuleButton");
    public string PortableShimsHeader => HangarLocalizer.Get("Portable.ShimsHeader");
    public string PortablePersistHeader => HangarLocalizer.Get("Portable.PersistHeader");
    public string PortableRequireChecksum => HangarLocalizer.Get("Portable.RequireChecksum");
    public string PortableRunDefender => HangarLocalizer.Get("Portable.RunDefender");
    public string PortableInstallButton => HangarLocalizer.Get("Portable.InstallButton");
    public string PortableScorerPreviewTitle => HangarLocalizer.Get("Portable.ScorerPreviewTitle");

    // Rehydration Page
    public string RehydrationTitle => HangarLocalizer.Get("Rehydration.Title");
    public string RehydrationSubtitle => HangarLocalizer.Get("Rehydration.Subtitle");
    public string RehydrationPathPlaceholder => HangarLocalizer.Get("Rehydration.PathPlaceholder");
    public string RehydrationExportButton => HangarLocalizer.Get("Rehydration.ExportButton");
    public string RehydrationDiffButton => HangarLocalizer.Get("Rehydration.DiffButton");
    public string RehydrationApplyButton => HangarLocalizer.Get("Rehydration.ApplyButton");
    public string RehydrationPlannedActionsTitle => HangarLocalizer.Get("Rehydration.PlannedActionsTitle");
    public string RehydrationExecutionLogTitle => HangarLocalizer.Get("Rehydration.ExecutionLogTitle");

    // Settings Page
    public string SettingsTitle => HangarLocalizer.Get("Settings.Title");
    public string SettingsSubtitle => HangarLocalizer.Get("Settings.Subtitle");
    public string SettingsLanguageCardTitle => HangarLocalizer.Get("Settings.LanguageCardTitle");
    public string SettingsLanguageCardDescription => HangarLocalizer.Get("Settings.LanguageCardDescription");
    public string SettingsAppUpdateTitle => HangarLocalizer.Get("Settings.AppUpdateTitle");
    public string SettingsCheckAppUpdateButton => HangarLocalizer.Get("Settings.CheckAppUpdateButton");
    public string SettingsApplyAppUpdateButton => HangarLocalizer.Get("Settings.ApplyAppUpdateButton");
    public string SettingsEnvCardTitle => HangarLocalizer.Get("Settings.EnvCardTitle");
    public string SettingsEnsurePathButton => HangarLocalizer.Get("Settings.EnsurePathButton");
    public string SettingsVaultCardTitle => HangarLocalizer.Get("Settings.VaultCardTitle");
    public string SettingsGitHubTokenPlaceholder => HangarLocalizer.Get("Settings.GitHubTokenPlaceholder");
    public string SettingsGitLabTokenPlaceholder => HangarLocalizer.Get("Settings.GitLabTokenPlaceholder");
    public string SettingsStoreInVaultButton => HangarLocalizer.Get("Settings.StoreInVaultButton");
    public string SettingsNetworkCardTitle => HangarLocalizer.Get("Settings.NetworkCardTitle");
    public string SettingsProxyHeader => HangarLocalizer.Get("Settings.ProxyHeader");
    public string SettingsMirrorHeader => HangarLocalizer.Get("Settings.MirrorHeader");
    public string SettingsSaveNetworkButton => HangarLocalizer.Get("Settings.SaveNetworkButton");
    public string SettingsAuditCardTitle => HangarLocalizer.Get("Settings.AuditCardTitle");

    // On-Demand UAC Elevation
    public string PrivilegeAdminBadge => HangarLocalizer.Get("Privilege.AdminBadge");
    public string PrivilegeRestartAsAdmin => HangarLocalizer.Get("Privilege.RestartAsAdmin");
    public string PrivilegeRestartAsAdminTooltip => HangarLocalizer.Get("Privilege.RestartAsAdminTooltip");
    public string PrivilegeElevatedBannerTitle => HangarLocalizer.Get("Privilege.ElevatedBannerTitle");
    public string PrivilegeElevatedBannerMessage => HangarLocalizer.Get("Privilege.ElevatedBannerMessage");

    // Portable Adoption & Custom Directory
    public string PortableAdoptCardTitle => HangarLocalizer.Get("Portable.AdoptCardTitle");
    public string PortableAdoptCardSubtitle => HangarLocalizer.Get("Portable.AdoptCardSubtitle");
    public string PortableAdoptScanDirHeader => HangarLocalizer.Get("Portable.AdoptScanDirHeader");
    public string PortableAdoptScanDirPlaceholder => HangarLocalizer.Get("Portable.AdoptScanDirPlaceholder");
    public string PortableAdoptScanButton => HangarLocalizer.Get("Portable.AdoptScanButton");
    public string PortableAdoptFolderHeader => HangarLocalizer.Get("Portable.AdoptFolderHeader");
    public string PortableAdoptFolderPlaceholder => HangarLocalizer.Get("Portable.AdoptFolderPlaceholder");
    public string PortableAdoptRepoHeader => HangarLocalizer.Get("Portable.AdoptRepoHeader");
    public string PortableAdoptRepoPlaceholder => HangarLocalizer.Get("Portable.AdoptRepoPlaceholder");
    public string PortableAdoptVersionHeader => HangarLocalizer.Get("Portable.AdoptVersionHeader");
    public string PortableAdoptVersionPlaceholder => HangarLocalizer.Get("Portable.AdoptVersionPlaceholder");
    public string PortableAdoptButton => HangarLocalizer.Get("Portable.AdoptButton");
    public string SettingsPortableDirHeader => HangarLocalizer.Get("Settings.PortableDirHeader");
    public string SettingsPortableDirPlaceholder => HangarLocalizer.Get("Settings.PortableDirPlaceholder");
    public string SettingsSavePortableDirButton => HangarLocalizer.Get("Settings.SavePortableDirButton");
    public string SettingsResetPortableDirButton => HangarLocalizer.Get("Settings.ResetPortableDirButton");

    // T8: app core
    public string UpdatesRetryInteractively => HangarLocalizer.Get("Updates.RetryInteractively");
    public string InstalledUpdateWaiting => HangarLocalizer.Get("Installed.UpdateWaiting");
    public string InstalledFinishUpdate => HangarLocalizer.Get("Installed.FinishUpdate");
    public string InstalledActiveVersion => HangarLocalizer.Get("Installed.ActiveVersion");
    public string SettingsGitLabHostHeader => HangarLocalizer.Get("Settings.GitLabHostHeader");
}
