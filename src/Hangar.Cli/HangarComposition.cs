using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Providers;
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

        var paths = new HangarPaths(effectiveRoot);
        paths.EnsureDirectoriesExist();

        return new ServiceCollection()
            .AddHangarServices(paths, networkOptions, scoopRootOverride)
            .BuildServiceProvider();
    }
}
