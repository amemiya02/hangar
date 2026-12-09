using Hangar.App.Services;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace Hangar.App;

public partial class App : Application
{
    public static ServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindowInstance { get; private set; }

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
        Services = AppHost.BuildServices();
    }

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
    }
}
