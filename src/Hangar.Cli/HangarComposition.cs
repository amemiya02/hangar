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

namespace Hangar.Cli;

public static class HangarComposition
{
    public static ServiceProvider BuildServiceProvider(
        string? rootDirectory = null,
        NetworkOptions? networkOptions = null,
        string? scoopRootOverride = null)
    {
        string? effectiveRoot = !string.IsNullOrWhiteSpace(rootDirectory)
            ? rootDirectory
            : Environment.GetEnvironmentVariable("HANGAR_ROOT");

        var services = new ServiceCollection();

        var paths = new HangarPaths(effectiveRoot);
        paths.EnsureDirectoriesExist();
        var netOpts = networkOptions ?? new NetworkOptions();

        services.AddSingleton(paths);
        services.AddSingleton(netOpts);
        services.AddSingleton(_ => HangarHttpClientFactory.CreateClient(netOpts));

        // Persistence & observability
        services.AddSingleton(sp => new HangarDatabase(sp.GetRequiredService<HangarPaths>().DatabasePath));
        services.AddSingleton<HangarRepository>();
        services.AddSingleton<AuditLogger>();

        // Discovery & Declarative Core
        services.AddSingleton<HeuristicAssetScorer>();
        services.AddSingleton<MachineStateDiffEngine>();

        // Networking & Portable Runtime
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

        // Supply-Chain Security
        services.AddSingleton<CredentialVaultService>();
        services.AddSingleton(sp => new ChecksumVerifier(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<NetworkOptions>()));
        services.AddSingleton<AuthenticodeInspector>();
        services.AddSingleton(_ => new DefenderScanner());
        services.AddSingleton<ISupplyChainVerifier, SupplyChainPipeline>();

        // Providers
        services.AddSingleton(_ => new ScoopBucketReader(scoopRootOverride));
        services.AddSingleton<GitHubReleaseClient>();
        services.AddSingleton<GitLabReleaseClient>();

        services.AddSingleton<WinGetPackageProvider>();
        services.AddSingleton<ScoopPackageProvider>();
        services.AddSingleton<PortableReleaseProvider>();
        services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<WinGetPackageProvider>());
        services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<ScoopPackageProvider>());
        services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<PortableReleaseProvider>());
        services.AddSingleton<IPortableReleaseProvider>(sp => sp.GetRequiredService<PortableReleaseProvider>());

        // Orchestration & Rehydration
        services.AddSingleton<PackageOrchestrator>();
        services.AddSingleton<RehydrationEngine>();
        services.AddSingleton<SelfUpdateService>();

        return services.BuildServiceProvider();
    }
}
