using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;
using Hangar.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Hangar.App.Services;

public static class AppHost
{
    public static ServiceProvider BuildServices()
    {
        string? cliRoot = PrivilegeService.ParseCommandLineOption(
            Environment.GetCommandLineArgs(),
            PrivilegeService.RootArgName);
        var paths = new HangarPaths(cliRoot ?? Environment.GetEnvironmentVariable("HANGAR_ROOT"));
        paths.EnsureDirectoriesExist();

        var services = new ServiceCollection();
        services.AddHangarServices(paths);

        services.AddSingleton<DialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<DialogService>());
        services.AddSingleton<IShellService, ShellService>();
        services.AddSingleton<ITokenStore, CredentialTokenStore>();
        services.AddSingleton<SystemTrayService>();

        // ViewModels
        services.AddSingleton<PackageOperations>();
        services.AddSingleton<PackageUpgrader>();
        services.AddSingleton<CatalogViewModel>();
        services.AddSingleton<InstalledViewModel>();
        services.AddSingleton<UpdatesViewModel>();
        services.AddSingleton<PortableViewModel>();
        services.AddSingleton<RehydrationViewModel>();
        services.AddSingleton<SettingsViewModel>();

        return services.BuildServiceProvider();
    }
}
