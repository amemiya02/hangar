using System.Diagnostics;
using System.Globalization;
using Hangar.App.Services;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Hangar.App;

public partial class App : Application
{
    public static ServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

    private static SingleInstance? _singleInstance;

    private static string _rootDirectory = string.Empty;

    public App()
    {
        try
        {
            InitializeComponent();
            UnhandledException += (_, e) => ErrorLog.Write(_rootDirectory, $"{e.Message}\n{e.Exception}");

            string[] args = Environment.GetCommandLineArgs();
            HangarLocalizer.InitializeFromEnvironmentAndSetting(PrivilegeService.ParseCommandLineOption(args, PrivilegeService.LangArgName));
            string? requestedRoot = PrivilegeService.ParseCommandLineOption(args, PrivilegeService.RootArgName)
                ?? Environment.GetEnvironmentVariable("HANGAR_ROOT");
            _rootDirectory = requestedRoot ?? string.Empty;
            var paths = new HangarPaths(requestedRoot);
            _rootDirectory = paths.RootDirectory;
            ExitUnlessFirstInstance(args, paths);
            Services = AppHost.BuildServices(paths);
        }
        catch (Exception ex)
        {
            ExitAfterFailedStart(ex);
        }
    }

    /// <summary>Lets another process become the one instance for this root. UI thread only.</summary>
    public static void ReleaseSingleInstance()
    {
        _singleInstance?.Dispose();
        _singleInstance = null;
    }

    private static void ExitUnlessFirstInstance(string[] args, HangarPaths paths)
    {
        // This process was started by the user, so it may pass on the right to come to the front.
        PInvoke.AllowSetForegroundWindow(uint.MaxValue);

        int? replaced = int.TryParse(
            PrivilegeService.ParseCommandLineOption(args, SingleInstance.ReplacesArgName),
            CultureInfo.InvariantCulture,
            out int processId) ? processId : null;
        switch (SingleInstance.Claim(paths.RootDirectory, replaced, TimeSpan.FromSeconds(30), out _singleInstance))
        {
            case InstanceClaim.HandedOver:
                Environment.Exit(0);
                break;
            case InstanceClaim.Unreachable:
                ShowError(HangarLocalizer.Get("Startup.RunningElsewhere"));
                Environment.Exit(1);
                break;
            case InstanceClaim.PreviousStillRunning:
                ShowError(HangarLocalizer.Get("Startup.PreviousStillRunning"));
                Environment.Exit(1);
                break;
        }
    }

    private static void ExitAfterFailedStart(Exception exception)
    {
        // Hangar can be started again while the message is open.
        ReleaseSingleInstance();

        string message = HangarLocalizer.Format("Startup.Failed", _rootDirectory, exception.Message);
        if (ErrorLog.Write(_rootDirectory, exception.ToString()) is { } logPath)
        {
            message += "\n\n" + HangarLocalizer.Format("Startup.FailedLog", logPath);
        }

        if (!Directory.Exists(_rootDirectory))
        {
            ShowError(message);
        }
        else if (ShowError(message + "\n\n" + HangarLocalizer.Get("Startup.OpenFolder"), MESSAGEBOX_STYLE.MB_YESNO | MESSAGEBOX_STYLE.MB_DEFBUTTON2) == MESSAGEBOX_RESULT.IDYES)
        {
            using var _ = Process.Start(new ProcessStartInfo(_rootDirectory) { UseShellExecute = true });
        }

        Environment.Exit(1);
    }

    /// <summary>Works without a XAML window, which may not exist yet.</summary>
    private static MESSAGEBOX_RESULT ShowError(string message, MESSAGEBOX_STYLE buttons = MESSAGEBOX_STYLE.MB_OK) =>
        PInvoke.MessageBox(HWND.Null, message, "Hangar", buttons | MESSAGEBOX_STYLE.MB_ICONERROR | MESSAGEBOX_STYLE.MB_SETFOREGROUND);

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            await OpenMainWindowAsync();

            // An update cannot delete the folder it was applied from.
            _ = Task.Run(() => Services.GetRequiredService<SelfUpdateService>().DeleteFinishedStagingDirectories());
        }
        catch (Exception ex)
        {
            ExitAfterFailedStart(ex);
        }
    }

    private async Task OpenMainWindowAsync()
    {
        Resources["Loc"] = LocalizationProvider.Instance;

        await Services.GetRequiredService<HangarDatabase>().InitializeAsync();

        var repo = Services.GetRequiredService<HangarRepository>();
        var paths = Services.GetRequiredService<HangarPaths>();
        string? persistedAppsDir = await repo.GetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey);
        bool invalidAppsDir = false;
        try
        {
            paths.SetCustomAppsDirectory(persistedAppsDir);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            // Not usable as a path at all; the default folder stays in effect.
            invalidAppsDir = true;
        }

        string? persistedLang = await repo.GetProviderSettingAsync(
            HangarLocalizer.SettingsProviderKey,
            HangarLocalizer.SettingsLanguageKey);
        string? cliLang = PrivilegeService.ParseCommandLineOption(
            Environment.GetCommandLineArgs(),
            PrivilegeService.LangArgName);
        HangarLocalizer.InitializeFromEnvironmentAndSetting(cliLang, persistedLang);

        MainWindowInstance = new MainWindow(
            invalidAppsDir ? HangarLocalizer.Format("Startup.AppsDirectoryInvalid", paths.AppsDirectory) : null);
        MainWindowInstance.Activate();
        _singleInstance!.Listen(() => MainWindowInstance.DispatcherQueue.TryEnqueue(MainWindowInstance.RestoreWindow));
    }
}
