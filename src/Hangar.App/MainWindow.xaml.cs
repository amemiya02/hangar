using System.Globalization;
using Hangar.App.Services;
using Hangar.App.ViewModels;
using Hangar.App.Views;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Win32;
using Windows.Win32.Foundation;
using WinRT.Interop;

namespace Hangar.App;

public sealed partial class MainWindow : Window
{
    private const string CloseNoticeShownKey = "close_notice_shown";

    private readonly SystemTrayService _trayService;
    private readonly DialogService _dialogService;
    private readonly SelfUpdateService _selfUpdateService;
    private readonly HangarPaths _paths;
    private readonly HangarRepository _repository;
    private readonly UpdatesViewModel _updatesViewModel;
    private readonly PackageOperations _operations;
    private readonly ExitCommands _exitCommands;
    private SelfUpdateCheckResult? _pendingAppUpdate;
    private string _currentPageTag = "catalog";
    private bool _postElevationResumeHandled;
    private bool _allowClose;
    private bool _closeNoticeHandled;

    public LocalizationProvider Loc { get; } = LocalizationProvider.Instance;
    public bool IsElevated => PrivilegeService.IsCurrentProcessElevated();
    public bool CanRestartAsAdmin => !IsElevated;

    /// <param name="startupWarning">What was wrong with the saved settings, if anything.</param>
    public MainWindow(string? startupWarning = null)
    {
        Loc.AttachDispatcher(DispatcherQueue);
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        VersionBadgeText.Text = $"v{SelfUpdateService.GetCurrentVersion()}";
        ApplyShellLocalization();

        _trayService = App.Services.GetRequiredService<SystemTrayService>();
        _dialogService = App.Services.GetRequiredService<DialogService>();
        _selfUpdateService = App.Services.GetRequiredService<SelfUpdateService>();
        _paths = App.Services.GetRequiredService<HangarPaths>();
        _repository = App.Services.GetRequiredService<HangarRepository>();
        _updatesViewModel = App.Services.GetRequiredService<UpdatesViewModel>();
        _operations = App.Services.GetRequiredService<PackageOperations>();
        _exitCommands = new ExitCommands(_operations, () => TryRestartAsAdministrator(), ExitApplication);
        _updatesViewModel.UpdateCountChanged += OnUpdateCountChanged;

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hangar.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        nint hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.MoveAndResize(WindowSizing.InitialBounds(AppWindow.Position, GetDpi(), GetWorkArea()));
        UpdateMinimumSize();
        AppWindow.Changed += (_, args) =>
        {
            // Also raised when the window reaches a monitor with another scaling or work area.
            if (args.DidPositionChange || args.DidSizeChange)
            {
                UpdateMinimumSize();
            }
        };

        _trayService.Initialize(hwnd);
        _trayService.ShowWindowRequested += () => DispatcherQueue.TryEnqueue(RestoreWindow);
        _trayService.ExitRequested += () => DispatcherQueue.TryEnqueue(() => _ = _exitCommands.ExitAsync(TellFromTray));
        _trayService.CheckAppUpdateRequested += () => DispatcherQueue.TryEnqueue(() => _ = CheckForAppUpdateAsync(userInitiated: true));
        _trayService.RestartAsAdminRequested += () => DispatcherQueue.TryEnqueue(() => _ = _exitCommands.RestartAsAdministratorAsync(TellFromTray));
        _trayService.BalloonClicked += page => DispatcherQueue.TryEnqueue(() =>
        {
            RestoreWindow();
            if (page is not null)
            {
                NavigateToTag(page);
            }
        });
        _trayService.UpdatesDiscovered += found => DispatcherQueue.TryEnqueue(() => ShowDiscoveredUpdates(found));

        HangarLocalizer.LanguageChanged += OnLanguageChanged;

        AppWindow.Closing += OnAppWindowClosing;

        string initialTag = ParseInitialPageTag();
        NavigateToTag(initialTag);
        ContentFrame.Loaded += (_, _) =>
        {
            _dialogService.XamlRoot = ContentFrame.XamlRoot;
            ApplyShellLocalization();
            _ = CheckForAppUpdateAsync(userInitiated: false);
            if (startupWarning is not null)
            {
                _ = _dialogService.ShowMessageAsync("Hangar", startupWarning);
                startupWarning = null;
            }

            if (!_postElevationResumeHandled &&
                IsElevated &&
                PrivilegeService.HasCommandLineFlag(Environment.GetCommandLineArgs(), PrivilegeService.AutoUpgradeWinGetFlag))
            {
                _postElevationResumeHandled = true;
                NavigateToTag("updates");
                var updatesVm = App.Services.GetRequiredService<UpdatesViewModel>();
                _ = updatesVm.RunPostElevationUpgradeAllAsync();
            }
        };
    }

    /// <summary>The caller has made sure that no package operation runs, see <see cref="PackageOperations.TryBegin"/>.</summary>
    public ElevationLaunchResult TryRestartAsAdministrator(string? targetPageTag = null, bool autoUpgradeWinGet = false)
    {
        if (IsElevated)
        {
            return new ElevationLaunchResult(ElevationLaunchOutcome.AlreadyElevated);
        }

        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Hangar.App.exe");
        string? explicitCliLang = PrivilegeService.ParseCommandLineOption(
            Environment.GetCommandLineArgs(),
            PrivilegeService.LangArgName);

        string args = PrivilegeService.BuildRelaunchArguments(
            pageTag: string.IsNullOrWhiteSpace(targetPageTag) ? _currentPageTag : targetPageTag,
            autoUpgradeWinGet: autoUpgradeWinGet,
            hangarRoot: _paths.RootDirectory,
            explicitLanguage: explicitCliLang);
        args += string.Create(CultureInfo.InvariantCulture, $" {SingleInstance.ReplacesArgName} {Environment.ProcessId}");

        var result = PrivilegeService.TryRelaunchElevated(exePath, args, AppContext.BaseDirectory);
        if (result.Outcome == ElevationLaunchOutcome.Launched)
        {
            DispatcherQueue.TryEnqueue(ExitApplication);
        }

        return result;
    }

    private async void TitleBarElevateButton_Click(object sender, RoutedEventArgs e) =>
        await _exitCommands.RestartAsAdministratorAsync(_dialogService.ShowMessageAsync);

    /// <summary>The window may be hidden, and a dialog with it.</summary>
    private Task TellFromTray(string title, string message)
    {
        _trayService.ShowBalloonNotification(title, message);
        return Task.CompletedTask;
    }

    public void RequestRestartForSelfUpdate()
    {
        DispatcherQueue.TryEnqueue(ExitApplication);
    }

    private void OnLanguageChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyShellLocalization();
            _trayService.RefreshLocalizedTooltip();
        });
    }

    private void ApplyShellLocalization()
    {
        Title = Loc.AppWindowTitle;
        if (NavView.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.Content = Loc.NavSettings;
        }
    }

    private async Task CheckForAppUpdateAsync(bool userInitiated)
    {
        // The window may be hidden, so a check started from the tray answers there too.
        if (userInitiated)
        {
            _trayService.ShowBalloonNotification("Hangar", HangarLocalizer.Format("Settings.AppUpdateChecking", SelfUpdateService.DefaultRepository));
        }

        try
        {
            var check = await _selfUpdateService.CheckForUpdateAsync();
            if (check.IsUpdateAvailable)
            {
                _pendingAppUpdate = check;
                AppUpdateInfoBar.Severity = InfoBarSeverity.Informational;
                AppUpdateInfoBar.Title = HangarLocalizer.Format("Banner.UpdateAvailableTitle", check.LatestVersion);
                AppUpdateInfoBar.Message = HangarLocalizer.Format("Banner.UpdateAvailableMessage", check.CurrentVersion);
                BannerUpdateButton.IsEnabled = true;
                AppUpdateInfoBar.IsOpen = true;
                _trayService.ShowBalloonNotification(
                    HangarLocalizer.Format("Tray.AppUpdateBalloonTitle", check.LatestVersion),
                    HangarLocalizer.Get("Tray.AppUpdateBalloonMessage"));
            }
            else if (userInitiated)
            {
                AppUpdateInfoBar.Severity = InfoBarSeverity.Success;
                AppUpdateInfoBar.Title = HangarLocalizer.Get("Banner.UpToDateTitle");
                AppUpdateInfoBar.Message = HangarLocalizer.Format("Banner.UpToDateMessage", check.CurrentVersion);
                BannerUpdateButton.IsEnabled = false;
                AppUpdateInfoBar.IsOpen = true;
                _trayService.ShowBalloonNotification(AppUpdateInfoBar.Title, AppUpdateInfoBar.Message);
            }
        }
        catch (Exception ex) when (userInitiated)
        {
            AppUpdateInfoBar.Severity = InfoBarSeverity.Error;
            AppUpdateInfoBar.Title = "Hangar";
            AppUpdateInfoBar.Message = HangarLocalizer.Format("Settings.AppUpdateCheckFailed", PackageUpdateMonitor.WithoutCredentials(ex.Message));
            BannerUpdateButton.IsEnabled = _pendingAppUpdate is not null;
            AppUpdateInfoBar.IsOpen = true;
            _trayService.ShowBalloonNotification(AppUpdateInfoBar.Title, AppUpdateInfoBar.Message);
        }
        catch
        {
            // Offline or unreleased repo: the check at start-up stays quiet
        }
    }

    private async void BannerUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingAppUpdate is null)
        {
            return;
        }

        if (!_operations.TryBegin())
        {
            AppUpdateInfoBar.Message = HangarLocalizer.Get("Common.OperationRunning");
            return;
        }

        bool restarting = false;
        BannerUpdateButton.IsEnabled = false;
        AppUpdateInfoBar.Message = HangarLocalizer.Format("Banner.Downloading", _pendingAppUpdate.LatestVersion);
        try
        {
            var progress = new Progress<OperationProgress>(p =>
                DispatcherQueue.TryEnqueue(() => AppUpdateInfoBar.Message = $"[{p.Stage}] {p.Message}"));

            var result = await _selfUpdateService.DownloadStageAndLaunchUpdaterAsync(
                _pendingAppUpdate,
                relaunchExecutableOverride: Environment.ProcessPath,
                progress: progress);

            if (result.Succeeded && result.RestartRequired)
            {
                restarting = true;
                RequestRestartForSelfUpdate();
            }
            else
            {
                AppUpdateInfoBar.Severity = InfoBarSeverity.Error;
                AppUpdateInfoBar.Message = result.Message;
                BannerUpdateButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            AppUpdateInfoBar.Severity = InfoBarSeverity.Error;
            AppUpdateInfoBar.Message = HangarLocalizer.Format("Banner.SelfUpdateFailed", ex.Message);
            BannerUpdateButton.IsEnabled = true;
        }
        finally
        {
            if (!restarting)
            {
                _operations.End();
            }
        }
    }

    private void NavigateToTag(string tag)
    {
        _currentPageTag = tag;
        if (string.Equals(tag, "settings", StringComparison.OrdinalIgnoreCase))
        {
            NavView.SelectedItem = NavView.SettingsItem;
            ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }

        int idx = tag.ToLowerInvariant() switch
        {
            "installed" => 1,
            "updates" => 2,
            "portable" => 4,
            "rehydration" => 5,
            _ => 0
        };

        NavView.SelectedItem = NavView.MenuItems[idx];
        NavigateByTag(tag);
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            _currentPageTag = "settings";
            ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }

        if (args.SelectedItemContainer?.Tag is string tag)
        {
            _currentPageTag = tag;
            NavigateByTag(tag);
        }
    }

    private void NavigateByTag(string tag)
    {
        Type pageType = tag.ToLowerInvariant() switch
        {
            "catalog" => typeof(CatalogPage),
            "installed" => typeof(InstalledPage),
            "updates" => typeof(UpdatesPage),
            "portable" => typeof(PortablePage),
            "rehydration" => typeof(RehydrationPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(CatalogPage)
        };

        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType);
        }
    }

    private static string ParseInitialPageTag()
    {
        return PrivilegeService.ParseCommandLineOption(
            Environment.GetCommandLineArgs(),
            PrivilegeService.PageArgName) ?? "catalog";
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose)
        {
            // Keep background tray update monitor alive when user closes window.
            args.Cancel = true;
            AppWindow.Hide();
            _ = ShowCloseNoticeOnceAsync();
        }
    }

    /// <summary>Says, the first time ever, that closing the window does not end Hangar.</summary>
    private async Task ShowCloseNoticeOnceAsync()
    {
        if (_closeNoticeHandled)
        {
            return;
        }

        _closeNoticeHandled = true;
        try
        {
            if (await _repository.GetProviderSettingAsync(HangarLocalizer.SettingsProviderKey, CloseNoticeShownKey) is null)
            {
                _trayService.ShowBalloonNotification(HangarLocalizer.Get("Tray.StillRunningTitle"), HangarLocalizer.Get("Tray.StillRunningMessage"));
                await _repository.SetProviderSettingAsync(HangarLocalizer.SettingsProviderKey, CloseNoticeShownKey, bool.TrueString);
            }
        }
        catch
        {
            // The notice is not worth an error
        }
    }

    private uint GetDpi() => PInvoke.GetDpiForWindow(new HWND(WindowNative.GetWindowHandle(this)));

    private Windows.Graphics.RectInt32 GetWorkArea() =>
        DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;

    private void UpdateMinimumSize()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var minimum = WindowSizing.MinimumSize(GetDpi(), GetWorkArea());
            if (presenter.PreferredMinimumWidth != minimum.Width || presenter.PreferredMinimumHeight != minimum.Height)
            {
                presenter.PreferredMinimumWidth = minimum.Width;
                presenter.PreferredMinimumHeight = minimum.Height;
            }
        }
    }

    public void RestoreWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
        PInvoke.SetForegroundWindow(new HWND(WindowNative.GetWindowHandle(this)));
    }

    /// <summary>The badge follows the list, see <see cref="OnUpdateCountChanged"/>.</summary>
    private void ShowDiscoveredUpdates(ProviderResults<PackageUpdateInfo> found) => _updatesViewModel.ApplyDiscoveredUpdates(
        PackageUpdateMonitor.KeepUnchecked(found, _updatesViewModel.Updates.Select(u => u.Info)));

    private void OnUpdateCountChanged(int count)
    {
        DispatcherQueue.TryEnqueue(() => UpdateBadge(count));
    }

    private void ExitApplication()
    {
        HangarLocalizer.LanguageChanged -= OnLanguageChanged;
        _updatesViewModel.UpdateCountChanged -= OnUpdateCountChanged;
        _allowClose = true;
        App.ReleaseSingleInstance();
        _trayService.Dispose();
        Close();
        Application.Current.Exit();
    }

    private void UpdateBadge(int updateCount)
    {
        UpdatesNavItem.InfoBadge = updateCount > 0
            ? new InfoBadge { Value = updateCount }
            : null;
    }
}
