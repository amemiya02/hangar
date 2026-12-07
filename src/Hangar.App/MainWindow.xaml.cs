using Hangar.App.Services;
using Hangar.App.Views;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace Hangar.App;

public sealed partial class MainWindow : Window
{
    private readonly SystemTrayService _trayService;
    private readonly DialogService _dialogService;
    private readonly SelfUpdateService _selfUpdateService;
    private SelfUpdateCheckResult? _pendingAppUpdate;
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        VersionBadgeText.Text = $"v{SelfUpdateService.GetCurrentVersion()}";

        _trayService = App.Services.GetRequiredService<SystemTrayService>();
        _dialogService = App.Services.GetRequiredService<DialogService>();
        _selfUpdateService = App.Services.GetRequiredService<SelfUpdateService>();

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hangar.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        nint hwnd = WindowNative.GetWindowHandle(this);
        _trayService.Initialize(hwnd);
        _trayService.ShowWindowRequested += () => DispatcherQueue.TryEnqueue(RestoreWindow);
        _trayService.ExitRequested += () => DispatcherQueue.TryEnqueue(ExitApplication);
        _trayService.CheckAppUpdateRequested += () => DispatcherQueue.TryEnqueue(() => _ = CheckForAppUpdateAsync(showUpToDateBanner: true));
        _trayService.UpdatesDiscovered += count => DispatcherQueue.TryEnqueue(() => UpdateBadge(count));

        AppWindow.Resize(new Windows.Graphics.SizeInt32(1260, 840));
        AppWindow.Closing += OnAppWindowClosing;

        string initialTag = ParseInitialPageTag();
        NavigateToTag(initialTag);
        ContentFrame.Loaded += (_, _) =>
        {
            _dialogService.XamlRoot = ContentFrame.XamlRoot;
            _ = CheckForAppUpdateAsync(showUpToDateBanner: false);
        };
    }

    public void RequestRestartForSelfUpdate()
    {
        DispatcherQueue.TryEnqueue(ExitApplication);
    }

    private async Task CheckForAppUpdateAsync(bool showUpToDateBanner)
    {
        try
        {
            var check = await _selfUpdateService.CheckForUpdateAsync();
            if (check.IsUpdateAvailable)
            {
                _pendingAppUpdate = check;
                AppUpdateInfoBar.Severity = InfoBarSeverity.Informational;
                AppUpdateInfoBar.Title = $"Hangar v{check.LatestVersion} is available";
                AppUpdateInfoBar.Message = $"You are running v{check.CurrentVersion}. Download, verify SHA-256, and automatically restart to update.";
                BannerUpdateButton.IsEnabled = true;
                AppUpdateInfoBar.IsOpen = true;
                _trayService.ShowBalloonNotification(
                    $"Hangar v{check.LatestVersion} available",
                    "Open Hangar to update and restart automatically.");
            }
            else if (showUpToDateBanner)
            {
                AppUpdateInfoBar.Severity = InfoBarSeverity.Success;
                AppUpdateInfoBar.Title = "Hangar is up to date";
                AppUpdateInfoBar.Message = $"Running latest release v{check.CurrentVersion}.";
                BannerUpdateButton.IsEnabled = false;
                AppUpdateInfoBar.IsOpen = true;
            }
        }
        catch
        {
            // Offline or unreleased repo — fail silently on background startup check
        }
    }

    private async void BannerUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingAppUpdate is null)
        {
            return;
        }

        BannerUpdateButton.IsEnabled = false;
        AppUpdateInfoBar.Message = $"Downloading and verifying Hangar v{_pendingAppUpdate.LatestVersion}...";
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
            AppUpdateInfoBar.Message = $"Self-update failed: {ex.Message}";
            BannerUpdateButton.IsEnabled = true;
        }
    }

    private void NavigateToTag(string tag)
    {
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
            ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }

        if (args.SelectedItemContainer?.Tag is string tag)
        {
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
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--page", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return "catalog";
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose)
        {
            // Keep background tray update monitor alive when user closes window.
            args.Cancel = true;
            AppWindow.Hide();
        }
    }

    private void RestoreWindow()
    {
        AppWindow.Show();
        Activate();
    }

    private void ExitApplication()
    {
        _allowClose = true;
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
