using Hangar.App.ViewModels;
using Hangar.Core.Declarative;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Portable;
using Hangar.Providers.Scoop;
using Hangar.Providers.WinGet;
using Microsoft.Extensions.DependencyInjection;

namespace Hangar.App.Services;

public static class AppHost
{
    public static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();

        string? cliRoot = PrivilegeService.ParseCommandLineOption(
            Environment.GetCommandLineArgs(),
            PrivilegeService.RootArgName);
        var paths = new HangarPaths(cliRoot ?? Environment.GetEnvironmentVariable("HANGAR_ROOT"));
        paths.EnsureDirectoriesExist();
        var netOpts = new NetworkOptions();

        services.AddSingleton(paths);
        services.AddSingleton(netOpts);
        services.AddSingleton(_ => HangarHttpClientFactory.CreateClient(netOpts));

        services.AddSingleton(sp => new HangarDatabase(sp.GetRequiredService<HangarPaths>().DatabasePath));
        services.AddSingleton<HangarRepository>();
        services.AddSingleton<AuditLogger>();

        services.AddSingleton<HeuristicAssetScorer>();
        services.AddSingleton<MachineStateDiffEngine>();

        services.AddSingleton(sp => new ResumableDownloader(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<NetworkOptions>()));
        services.AddSingleton(_ => new ArchiveExtractor());
        services.AddSingleton<RestartManagerService>();
        services.AddSingleton<ShellLinkService>();
        services.AddSingleton(sp => new ShimManager(
            sp.GetRequiredService<HangarPaths>(),
            sp.GetRequiredService<HangarRepository>()));
        services.AddSingleton<PortableRuntimeService>();
        services.AddSingleton<PortableAdoptionService>();

        services.AddSingleton<CredentialVaultService>();
        services.AddSingleton(sp => new ChecksumVerifier(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<NetworkOptions>()));
        services.AddSingleton<AuthenticodeInspector>();
        services.AddSingleton(_ => new DefenderScanner());
        services.AddSingleton<ISupplyChainVerifier, SupplyChainPipeline>();

        services.AddSingleton(_ => new ScoopBucketReader());
        services.AddSingleton<GitHubReleaseClient>();
        services.AddSingleton<GitLabReleaseClient>();

        services.AddSingleton<WinGetPackageProvider>();
        services.AddSingleton<ScoopPackageProvider>();
        services.AddSingleton<PortableReleaseProvider>();
        services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<WinGetPackageProvider>());
        services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<ScoopPackageProvider>());
        services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<PortableReleaseProvider>());
        services.AddSingleton<IPortableReleaseProvider>(sp => sp.GetRequiredService<PortableReleaseProvider>());

        services.AddSingleton<PackageOrchestrator>();
        services.AddSingleton<RehydrationEngine>();
        services.AddSingleton<SelfUpdateService>();

        services.AddSingleton<DialogService>();
        services.AddSingleton<SystemTrayService>();

        // ViewModels
        services.AddSingleton<CatalogViewModel>();
        services.AddSingleton<InstalledViewModel>();
        services.AddSingleton<UpdatesViewModel>();
        services.AddSingleton<PortableViewModel>();
        services.AddSingleton<RehydrationViewModel>();
        services.AddSingleton<SettingsViewModel>();

        return services.BuildServiceProvider();
    }
}
