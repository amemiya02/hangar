using Hangar.App.ViewModels;
using Hangar.Core.Domain;
using Hangar.Core.Localization;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Providers;
using Hangar.Providers.Portable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

// HangarLocalizer is static, and every view model follows it.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Hangar.App.Tests;

/// <summary>The app's own services over a temp folder; providers, dialogs, network, tokens and shell are fakes.</summary>
public abstract class AppTestBase : IAsyncLifetime
{
    private ServiceProvider _services = null!;

    protected string TempRoot { get; } = Path.Combine(Path.GetTempPath(), $"hangar-app-test-{Guid.NewGuid():N}");
    protected HangarPaths Paths { get; private set; } = null!;
    protected FakeProvider WinGet { get; } = new(PackageProviderKind.WinGet);
    protected FakeProvider Scoop { get; } = new(PackageProviderKind.Scoop);
    protected FakePortableProvider Portable { get; } = new();
    protected FakeDialogs Dialogs { get; } = new();
    protected FakeShell Shell { get; } = new();
    protected FakeTokens Tokens { get; } = new();
    private protected StubHttp Http { get; } = new();
    protected HangarRepository Repository => Get<HangarRepository>();
    protected virtual bool UseRealPortableProvider => false;

    public async Task InitializeAsync()
    {
        HangarLocalizer.SetLanguage(HangarLocalizer.EnglishLanguage);
        Paths = new HangarPaths(Path.Combine(TempRoot, "hangar"));
        Paths.EnsureDirectoriesExist();

        var services = new ServiceCollection();
        services.AddHangarServices(Paths, new NetworkOptions { MaxRetries = 0 }, Path.Combine(TempRoot, "scoop"));
        services.AddSingleton(new HttpClient(Http));
        services.RemoveAll<IPackageProvider>();
        services.AddSingleton<IPackageProvider>(WinGet);
        services.AddSingleton<IPackageProvider>(Scoop);
        if (UseRealPortableProvider)
        {
            services.AddSingleton<IPackageProvider>(sp => sp.GetRequiredService<PortableReleaseProvider>());
        }
        else
        {
            services.AddSingleton<IPackageProvider>(Portable);
            services.AddSingleton<IPortableReleaseProvider>(Portable);
        }

        services.AddSingleton<IDialogService>(Dialogs);
        services.AddSingleton<IShellService>(Shell);
        services.AddSingleton<ITokenStore>(Tokens);
        services.AddSingleton<PackageOperations>();
        services.AddSingleton<PackageUpgrader>();
        services.AddSingleton<CatalogViewModel>();
        services.AddSingleton<InstalledViewModel>();
        services.AddSingleton<UpdatesViewModel>();
        services.AddSingleton<PortableViewModel>();
        services.AddSingleton<RehydrationViewModel>();
        services.AddSingleton<SettingsViewModel>();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();
        await Get<HangarDatabase>().InitializeAsync();
    }

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    protected T Get<T>()
        where T : notnull => _services.GetRequiredService<T>();

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        try
        {
            ReparsePointManager.SafeDeleteDirectory(TempRoot);
        }
        catch
        {
            // Best effort
        }
    }
}
