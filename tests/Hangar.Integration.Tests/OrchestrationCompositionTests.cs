using System.Net;
using System.Net.Sockets;
using System.Text;
using Hangar.Cli;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Hangar.Integration.Tests;

public sealed class OrchestrationCompositionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hangar-comp-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task SavedProxyAndMirrorAreUsedByTheHttpClient()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string proxyUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        await SaveAsync(proxyUrl, "https://mirror.example/");
        await using var sp = HangarComposition.BuildServiceProvider(_root);

        var options = sp.GetRequiredService<NetworkOptions>();
        Assert.Equal((proxyUrl, "https://mirror.example/"), (options.ProxyUrl, options.MirrorPrefix));
        Assert.Empty(options.IgnoredSettings);

        Task<string> requestLine = AnswerOneRequestAsync(listener);
        string body = await sp.GetRequiredService<HttpClient>().GetStringAsync(new Uri("http://hangar.invalid/file"));

        Assert.Equal("ok", body);
        Assert.Equal("GET http://hangar.invalid/file HTTP/1.1", await requestLine);
    }

    [Theory]
    [InlineData("127.0.0.1:7890")]
    [InlineData("not a url")]
    [InlineData("ftp://proxy.example:21")]
    public async Task InvalidSavedNetworkSettingsAreIgnoredAndNamed(string proxyUrl)
    {
        await SaveAsync(proxyUrl, "mirror.example");
        await using var sp = HangarComposition.BuildServiceProvider(_root);

        Assert.NotNull(sp.GetRequiredService<HttpClient>());
        var options = sp.GetRequiredService<NetworkOptions>();
        Assert.Null(options.ProxyUrl);
        Assert.Null(options.MirrorPrefix);
        Assert.Equal(["proxy_url", "mirror_prefix"], options.IgnoredSettings);
    }

    [Fact]
    public async Task EverySharedServiceCanBeCreated()
    {
        var services = new ServiceCollection();
        services.AddHangarServices(new HangarPaths(_root), scoopRootOverride: Path.Combine(_root, "scoop"));
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.All(services, d => Assert.NotNull(sp.GetRequiredService(d.ServiceType)));
        Assert.Equal(Enum.GetValues<PackageProviderKind>().Order(), sp.GetServices<IPackageProvider>().Select(p => p.Kind).Order());
    }

    [Fact]
    public void SharedServicesAreRegisteredInOnePlace()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Hangar.sln")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        string registration = Assert.Single(
            Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories),
            f => File.ReadAllText(f).Contains("AddSingleton<PackageOrchestrator>", StringComparison.Ordinal));
        Assert.Equal("HangarServiceCollectionExtensions.cs", Path.GetFileName(registration));
    }

    private async Task SaveAsync(string proxyUrl, string mirrorPrefix)
    {
        await using var sp = HangarComposition.BuildServiceProvider(_root);
        var repo = sp.GetRequiredService<HangarRepository>();
        await repo.SetProviderSettingAsync("network", "proxy_url", proxyUrl);
        await repo.SetProviderSettingAsync("network", "mirror_prefix", mirrorPrefix);
    }

    private static async Task<string> AnswerOneRequestAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string requestLine = (await reader.ReadLineAsync())!;
        while (await reader.ReadLineAsync() is { Length: > 0 })
        {
        }

        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
        return requestLine;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup
        }
    }
}
