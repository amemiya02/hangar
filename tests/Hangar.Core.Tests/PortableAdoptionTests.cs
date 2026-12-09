using System.IO.Compression;
using Hangar.Core.Domain;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;

namespace Hangar.Core.Tests;

public sealed class PortableAdoptionTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-adopt-test-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("0.1.2.0", "0.1.2")]
    [InlineData("v1.4.2+abc123", "1.4.2")]
    [InlineData("14.1.1.0 (build 42)", "14.1.1")]
    [InlineData("0.0.0.0", null)]
    [InlineData("", null)]
    public void NormalizeVersionString_CleansWindowsPeVersions(string input, string? expected)
    {
        Assert.Equal(expected, PortableAdoptionService.NormalizeVersionString(input));
    }

    [Fact]
    public async Task ScanAdoptInPlaceUpgradeAndUntrack_PreservesExternalFolderSafely()
    {
        string hangarRoot = Path.Combine(_tempRoot, "hangar-data");
        string toolsDir = Path.Combine(_tempRoot, "Tools");
        string appDir = Path.Combine(toolsDir, "pdf-x");
        Directory.CreateDirectory(Path.Combine(appDir, "config"));

        // Seed existing manually extracted portable app v0.1.1
        await File.WriteAllTextAsync(Path.Combine(appDir, "pdf-x.exe"), "v0.1.1-binary");
        await File.WriteAllTextAsync(Path.Combine(appDir, "config", "user.json"), "{\"theme\":\"dark\"}");

        // Also seed a Hangar folder inside Tools that should be ignored by scan
        string fakeHangar = Path.Combine(toolsDir, "Hangar");
        Directory.CreateDirectory(fakeHangar);
        await File.WriteAllTextAsync(Path.Combine(fakeHangar, "Hangar.App.exe"), "hangar");

        var paths = new HangarPaths(hangarRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        var audit = new AuditLogger(paths, repo);
        var shims = new ShimManager(paths, repo);
        var adoption = new PortableAdoptionService(paths, repo, shims, audit);
        var runtime = new PortableRuntimeService(
            paths,
            repo,
            audit,
            new ArchiveExtractor(),
            shims,
            new ShellLinkService(paths),
            new RestartManagerService());

        // 1. Scan Tools directory
        var scanned = adoption.ScanDirectory(toolsDir, []);
        var discovered = Assert.Single(scanned);
        Assert.Equal("pdf-x", discovered.SuggestedAppId);
        Assert.Equal("pdf-x.exe", discovered.MainExecutableRelativePath);
        Assert.False(discovered.IsAlreadyManaged);

        // 2. Adopt non-destructively and link to GitHub repo
        var adoptRes = await adoption.AdoptExistingDirectoryAsync(new PortableAdoptRequest
        {
            FolderPath = appDir,
            RepoUrl = "https://github.com/amemiya02/pdf-x/",
            Version = "0.1.1"
        });
        Assert.True(adoptRes.Succeeded);

        var installed = await repo.GetInstalledPackagesAsync(PackageProviderKind.Portable);
        var pkg = Assert.Single(installed);
        Assert.Equal("amemiya02/pdf-x", pkg.RepoUrl);
        Assert.Equal("0.1.1", pkg.CurrentVersion);
        Assert.Equal(Path.GetFullPath(appDir), pkg.InstallDir);
        Assert.True(PortableRuntimeService.IsExternalInPlaceInstall(pkg));

        // 3. Search result enrichment detects Installed + Update available
        var searchResults = new[]
        {
            new PackageSearchResult(PackageProviderKind.Portable, "amemiya02/pdf-x", "pdf-x", "github", "0.1.2")
        };
        var enriched = PackageOrchestrator.EnrichSearchResultsWithInstalledState(searchResults, installed);
        var hit = Assert.Single(enriched);
        Assert.True(hit.IsInstalled);
        Assert.Equal("0.1.1", hit.InstalledVersion);
        Assert.True(hit.HasUpdateAvailable);

        // 4. Atomic in-place upgrade from v0.1.2 zip (single-root stripped) preserves user persist config
        string zipPath = Path.Combine(_tempRoot, "pdf-x-0.1.2-win-x64.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("pdf-x-0.1.2-win-x64/pdf-x.exe");
            await using var sw = new StreamWriter(entry.Open());
            await sw.WriteAsync("v0.1.2-new-binary");
        }

        var upgradeRes = await runtime.InstallOrUpgradeFromArchiveAsync(new PortableInstallPayload
        {
            AppId = "pdf-x",
            DisplayName = "pdf-x",
            Version = "0.1.2",
            ArchiveFilePath = zipPath,
            Source = "github",
            RepoUrl = "amemiya02/pdf-x",
            PersistPaths = ["config"]
        });

        Assert.True(upgradeRes.Succeeded);
        Assert.Equal("v0.1.2-new-binary", await File.ReadAllTextAsync(Path.Combine(appDir, "pdf-x.exe")));
        Assert.Equal("{\"theme\":\"dark\"}", await File.ReadAllTextAsync(Path.Combine(appDir, "config", "user.json")));
        Assert.False(Directory.Exists(appDir + ".__hangar_new"));
        Assert.False(Directory.Exists(appDir + ".__hangar_prev"));

        // 5. Untracking an adopted external app removes SQLite state WITHOUT deleting the external folder
        var untrackRes = await runtime.UninstallAsync("pdf-x", "github");
        Assert.True(untrackRes.Succeeded);
        Assert.Empty(await repo.GetInstalledPackagesAsync(PackageProviderKind.Portable));
        Assert.True(Directory.Exists(appDir));
        Assert.True(File.Exists(Path.Combine(appDir, "pdf-x.exe")));
    }

    [Fact]
    public void HangarPaths_CustomAppsDirectoryUpdatesDerivedAppRoots()
    {
        var paths = new HangarPaths(Path.Combine(_tempRoot, "root"));
        Assert.False(paths.HasCustomAppsDirectory);

        string custom = Path.Combine(_tempRoot, "CustomTools");
        paths.SetCustomAppsDirectory(custom);
        Assert.True(paths.HasCustomAppsDirectory);
        Assert.Equal(Path.GetFullPath(custom), paths.AppsDirectory);
        Assert.Equal(Path.Combine(Path.GetFullPath(custom), "ripgrep", "current"), paths.GetAppCurrentJunction("ripgrep"));

        paths.SetCustomAppsDirectory(null);
        Assert.False(paths.HasCustomAppsDirectory);
        Assert.Equal(paths.DefaultAppsDirectory, paths.AppsDirectory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                ReparsePointManager.SafeDeleteDirectory(_tempRoot);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
