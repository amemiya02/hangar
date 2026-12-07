using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Providers.Scoop;

namespace Hangar.Providers.Tests;

public sealed class ScoopNativeProviderTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-scoop-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task NativeScoopProviderSearchesListsInstalledAndDetectsUpdatesWithoutPowerShell()
    {
        string scoopRoot = Path.Combine(_tempRoot, "scoop");
        string mainBucket = Path.Combine(scoopRoot, "buckets", "main", "bucket");
        string extrasBucket = Path.Combine(scoopRoot, "buckets", "extras", "bucket");
        string installedCurrent = Path.Combine(scoopRoot, "apps", "ripgrep", "current");

        Directory.CreateDirectory(mainBucket);
        Directory.CreateDirectory(extrasBucket);
        Directory.CreateDirectory(installedCurrent);

        await File.WriteAllTextAsync(Path.Combine(mainBucket, "ripgrep.json"),
            """
            {
              "version": "14.1.1",
              "description": "Fast regex search tool",
              "homepage": "https://github.com/BurntSushi/ripgrep",
              "architecture": {
                "64bit": {
                  "url": "https://example.com/ripgrep-14.1.1-x64.zip#/dl.zip",
                  "hash": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                }
              },
              "bin": "rg.exe",
              "persist": "config"
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(extrasBucket, "lazygit.json"),
            """
            {
              "version": "0.44.1",
              "description": "Simple terminal UI for git commands",
              "url": "https://example.com/lazygit.zip",
              "bin": [["lazygit.exe", "lg"]]
            }
            """);

        // Simulate older version installed natively in Scoop
        await File.WriteAllTextAsync(Path.Combine(installedCurrent, "manifest.json"),
            """
            {
              "version": "14.0.0",
              "description": "Fast regex search tool"
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(installedCurrent, "install.json"),
            """
            {
              "bucket": "main",
              "architecture": "64bit"
            }
            """);

        var paths = new HangarPaths(Path.Combine(_tempRoot, "hangar"));
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);
        using var http = HangarHttpClientFactory.CreateClient();

        var reader = new ScoopBucketReader(scoopRoot);
        var provider = new ScoopPackageProvider(
            reader,
            paths,
            repo,
            new ResumableDownloader(http),
            new PortableRuntimeService(
                paths,
                repo,
                audit,
                new ArchiveExtractor(),
                new ShimManager(paths, repo),
                new ShellLinkService(paths),
                new RestartManagerService()));

        Assert.True(await provider.IsAvailableAsync());

        var search = await provider.SearchAsync("ripgrep");
        Assert.Single(search);
        Assert.Equal("14.1.1", search[0].LatestVersion);
        Assert.Equal("main", search[0].Source);

        var installed = await provider.GetInstalledAsync();
        Assert.Single(installed);
        Assert.Equal("14.0.0", installed[0].CurrentVersion);

        var updates = await provider.CheckUpdatesAsync();
        Assert.Single(updates);
        Assert.Equal("ripgrep", updates[0].PackageId);
        Assert.Equal("14.0.0", updates[0].InstalledVersion);
        Assert.Equal("14.1.1", updates[0].AvailableVersion);

        // Verify architecture payload resolution strips "#/dl.zip" fragment and normalizes SHA-256 + bin + persist.
        var entry = await reader.FindManifestAsync("ripgrep", "main");
        Assert.NotNull(entry);
        var payload = ScoopBucketReader.ResolveManifestPayload(entry.Manifest, PackageArchitecture.X64);
        Assert.Equal("https://example.com/ripgrep-14.1.1-x64.zip", payload.Url);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", payload.Sha256);
        Assert.Single(payload.Shims);
        Assert.Equal("rg", payload.Shims[0].Name);
        Assert.Single(payload.Persist);
        Assert.Equal("config", payload.Persist[0]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort
        }
    }
}
