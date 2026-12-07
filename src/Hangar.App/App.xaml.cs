using Hangar.App.Services;
using Hangar.Core.Localization;
using Hangar.Core.Persistence;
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
                string logDir = Path.Combine(
                    Environment.GetEnvironmentVariable("HANGAR_ROOT")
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
        string? persistedLang = await repo.GetProviderSettingAsync(
            HangarLocalizer.SettingsProviderKey,
            HangarLocalizer.SettingsLanguageKey);
        string? cliLang = ParseCommandLineLanguage();
        HangarLocalizer.InitializeFromEnvironmentAndSetting(cliLang, persistedLang);

        MainWindowInstance = new MainWindow();
        MainWindowInstance.Activate();
    }

    private static string? ParseCommandLineLanguage()
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--lang", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
