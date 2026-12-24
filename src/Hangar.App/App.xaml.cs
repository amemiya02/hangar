using System.Globalization;
using Hangar.App.Services;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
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

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try
            {
                string? cliRoot = PrivilegeService.ParseCommandLineOption(
                    Environment.GetCommandLineArgs(),
                    PrivilegeService.RootArgName);
                string logDir = Path.Combine(
                    cliRoot
                    ?? Environment.GetEnvironmentVariable("HANGAR_ROOT")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hangar"),
                    "logs");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(
                    Path.Combine(logDir, "ui-unhandled.log"),
                    $"[{DateTimeOffset.UtcNow:O}] {e.Message}\n{e.Exception}\n---\n");
            }
            catch
            {
                // Best effort crash log
            }
        };

        string[] args = Environment.GetCommandLineArgs();
        HangarLocalizer.InitializeFromEnvironmentAndSetting(PrivilegeService.ParseCommandLineOption(args, PrivilegeService.LangArgName));
        var paths = new HangarPaths(
            PrivilegeService.ParseCommandLineOption(args, PrivilegeService.RootArgName)
            ?? Environment.GetEnvironmentVariable("HANGAR_ROOT"));
        ExitUnlessFirstInstance(args, paths);
        Services = AppHost.BuildServices(paths);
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

    /// <summary>Works without a XAML window, which may not exist yet.</summary>
    private static void ShowError(string message) =>
        PInvoke.MessageBox(HWND.Null, message, "Hangar", MESSAGEBOX_STYLE.MB_ICONERROR | MESSAGEBOX_STYLE.MB_SETFOREGROUND);

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources["Loc"] = LocalizationProvider.Instance;

        await Services.GetRequiredService<HangarDatabase>().InitializeAsync();

        var repo = Services.GetRequiredService<HangarRepository>();
        var paths = Services.GetRequiredService<HangarPaths>();
        string? persistedAppsDir = await repo.GetProviderSettingAsync(
            HangarPaths.SettingsProviderKey,
            HangarPaths.SettingsAppsDirectoryKey);
        paths.SetCustomAppsDirectory(persistedAppsDir);

        string? persistedLang = await repo.GetProviderSettingAsync(
            HangarLocalizer.SettingsProviderKey,
            HangarLocalizer.SettingsLanguageKey);
        string? cliLang = PrivilegeService.ParseCommandLineOption(
            Environment.GetCommandLineArgs(),
            PrivilegeService.LangArgName);
        HangarLocalizer.InitializeFromEnvironmentAndSetting(cliLang, persistedLang);

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
        _singleInstance!.Listen(() => MainWindowInstance.DispatcherQueue.TryEnqueue(MainWindowInstance.RestoreWindow));
    }
}
