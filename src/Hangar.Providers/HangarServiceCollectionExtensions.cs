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

namespace Hangar.Providers;

public static class HangarServiceCollectionExtensions
{
    /// <summary>
    /// Registers every service that the CLI and the desktop app share.
    /// Without <paramref name="networkOptions"/> the saved proxy and mirror are read when the first network service is resolved.
    /// </summary>
    public static IServiceCollection AddHangarServices(
        this IServiceCollection services,
        HangarPaths paths,
        NetworkOptions? networkOptions = null,
        string? scoopRootOverride = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(paths);

        services.AddSingleton(paths);

        // Task.Run: the app resolves services on its UI thread, which must not wait for continuations posted to itself.
        services.AddSingleton(sp => networkOptions
            ?? Task.Run(() => NetworkSettings.LoadAsync(sp.GetRequiredService<HangarRepository>())).GetAwaiter().GetResult());
        services.AddSingleton(sp => HangarHttpClientFactory.CreateClient(sp.GetRequiredService<NetworkOptions>()));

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
        services.AddSingleton(sp => new ChecksumVerifier(sp.GetRequiredService<HttpClient>()));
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
        return services;
    }
}
