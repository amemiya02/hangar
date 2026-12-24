using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Orchestration;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;

namespace Hangar.Integration.Tests;

public sealed class SelfUpdateTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-selfupd-test-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("0.2.0", "0.1.0", 1)]
    [InlineData("v0.1.1", "0.1.0", 1)]
    [InlineData("0.1.0", "0.1.0", 0)]
    [InlineData("0.1.0-rc.1", "0.1.0", -1)]
    [InlineData("1.0.0", "0.9.9", 1)]
    [InlineData("0.2.0-rc.10", "0.2.0-rc.2", 1)]
    [InlineData("1.0.0.2", "1.0.0.1", 1)]
    [InlineData("1.0.0+build.5", "v1.0.0", 0)]
    public void SemVerComparisonHandlesReleaseAndPrereleaseCorrectly(string a, string b, int expectedSign)
    {
        int actual = SelfUpdateService.CompareSemVer(a, b);
        Assert.Equal(expectedSign, Math.Sign(actual));
    }

    [Fact]
    public async Task SelfUpdateCheckDetectsNewerReleaseAndApplySwapsBinariesCleanly()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        using var audit = new AuditLogger(paths, repo);

        // Build a mock v0.2.0 zip payload and its SHA256SUMS
        string zipBytesPath = Path.Combine(_tempRoot, "Hangar-0.2.0-win-x64.zip");
        Directory.CreateDirectory(_tempRoot);
        using (var zip = ZipFile.Open(zipBytesPath, ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("Hangar-0.2.0-win-x64/version.marker");
            using var w = new StreamWriter(e1.Open(), new UTF8Encoding(false));
            w.Write("0.2.0");
        }

        byte[] zipBytes = await File.ReadAllBytesAsync(zipBytesPath);
        string realSha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        var mockProvider = new FakePortableReleaseProvider(new ReleaseDescriptor(
            Repository: "amemiya02/hangar",
            TagName: "v0.2.0",
            Version: "0.2.0",
            Name: "Hangar v0.2.0",
            HtmlUrl: "https://github.com/amemiya02/hangar/releases/tag/v0.2.0",
            IsPrerelease: false,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Assets:
            [
                new ReleaseAsset("Hangar-0.2.0-win-x64.zip", "https://dl.example/Hangar-0.2.0-win-x64.zip", zipBytes.Length),
                new ReleaseAsset("SHA256SUMS", "https://dl.example/SHA256SUMS")
            ]));

        using var http = HangarHttpClientFactory.CreateClient(customHandler: new StaticAssetHandler(zipBytes, $"{realSha}  Hangar-0.2.0-win-x64.zip\n"));
        var service = new SelfUpdateService(
            mockProvider,
            new HeuristicAssetScorer(),
            new ResumableDownloader(http),
            new ArchiveExtractor(),
            new ChecksumVerifier(http),
            paths,
            audit);

        var check = await service.CheckForUpdateAsync("amemiya02/hangar", currentVersionOverride: "0.1.0");
        Assert.True(check.IsUpdateAvailable);
        Assert.Equal("0.2.0", check.LatestVersion);
        Assert.NotNull(check.SelectedAsset);
        Assert.Equal("Hangar-0.2.0-win-x64.zip", check.SelectedAsset.Name);

        // Test ApplyStagedUpdateAsync directly against an isolated install directory
        string stagingDir = Path.Combine(_tempRoot, "staging");
        string targetDir = Path.Combine(_tempRoot, "install");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(targetDir);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "version.marker"), "0.1.0");
        await File.WriteAllTextAsync(Path.Combine(stagingDir, "version.marker"), "0.2.0");
        await File.WriteAllTextAsync(Path.Combine(stagingDir, "new-feature.txt"), "ready");

        int rc = await SelfUpdateService.ApplyStagedUpdateAsync(
            waitForPid: 0,
            sourceStagingDir: stagingDir,
            targetInstallDir: targetDir,
            relaunchExecutablePath: null,
            deleteStagingAfterCopy: true);

        Assert.Equal(0, rc);
        Assert.Equal("0.2.0", await File.ReadAllTextAsync(Path.Combine(targetDir, "version.marker")));
        Assert.Equal("ready", await File.ReadAllTextAsync(Path.Combine(targetDir, "new-feature.txt")));
        Assert.False(Directory.Exists(stagingDir));
    }

    internal sealed class FakePortableReleaseProvider(ReleaseDescriptor release) : IPortableReleaseProvider
    {
        public PackageProviderKind Kind => PackageProviderKind.Portable;
        public string Name => "Fake";
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PackageSearchResult>> SearchAsync(string q, int limit = 25, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PackageSearchResult>>([]);
        public Task<IReadOnlyList<InstalledPackageRecord>> GetInstalledAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<InstalledPackageRecord>>([]);
        public Task<IReadOnlyList<PackageUpdateInfo>> CheckUpdatesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PackageUpdateInfo>>([]);
        public Task<PackageOperationResult> InstallAsync(PackageInstallRequest r, IProgress<OperationProgress>? p = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PackageOperationResult> UpgradeAsync(PackageUpgradeRequest r, IProgress<OperationProgress>? p = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PackageOperationResult> UninstallAsync(PackageUninstallRequest r, IProgress<OperationProgress>? p = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ReleaseDescriptor> GetLatestReleaseAsync(string repo, bool inc = false, CancellationToken ct = default) => Task.FromResult(release);
        public Task<ReleaseDescriptor> GetReleaseByTagAsync(string repo, string tag, CancellationToken ct = default) => Task.FromResult(release);
        public Task<PackageOperationResult> RollbackAsync(string appId, string ver, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StaticAssetHandler(byte[] zipBytes, string checksumsText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(checksumsText, Encoding.UTF8, "text/plain")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            });
        }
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
