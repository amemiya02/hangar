using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangar.Core.Domain;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Portable;

namespace Hangar.Providers.Tests;

public sealed class PortableProviderTests : ProviderTestBase
{
    private readonly PortableReleaseProvider _provider;

    public PortableProviderTests() => _provider = CreatePortable();

    [Fact]
    public async Task UpgradeClosesTheRunningAppWhenAsked()
    {
        Release("o/tool", "1.0", ("tool-win64.zip", RunnableZip("1.0")));
        await InstallAsync("o/tool");
        using var running = await RunningApp.StartAsync(Path.Combine(Current("tool"), "tool.exe"));
        Release("o/tool", "2.0", ("tool-win64.zip", RunnableZip("2.0")));

        var refused = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "tool", DeferSwapIfLocked = false });
        Assert.False(refused.Succeeded);
        Assert.False(refused.DeferredSwap);

        var result = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "tool", ForceCloseLockingProcesses = true });

        Assert.True(result.Succeeded, result.Message);
        Assert.False(result.DeferredSwap);
        Assert.True(running.HasExited);
        Assert.Equal("2.0", await File.ReadAllTextAsync(Path.Combine(Current("tool"), "ver.txt")));
    }

    [Fact]
    public async Task InstallHonoursTheLockOptions()
    {
        Release("o/tool", "1.0", ("tool-win64.zip", RunnableZip("1.0")));
        await InstallAsync("o/tool");
        using var running = await RunningApp.StartAsync(Path.Combine(Current("tool"), "tool.exe"));
        Release("o/tool", "2.0", ("tool-win64.zip", RunnableZip("2.0")));

        var refused = await _provider.InstallAsync(new PackageInstallRequest { PackageId = "o/tool", DeferSwapIfLocked = false });

        Assert.False(refused.Succeeded);
        Assert.False(refused.IsPermanentFailure);
        Assert.False(running.HasExited);
    }

    [Fact]
    public async Task UpgradeKeepsTheRequiredChecksumPolicy()
    {
        Release("o/tool", "1.0", ("tool-win64.zip", Archive("1.0")));
        await InstallAsync("o/tool");
        Release("o/tool", "2.0", ("tool-win64.zip", Archive("2.0")));

        var result = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "tool", RequireChecksumVerification = true });

        Assert.False(result.Succeeded);
        Assert.True(result.IsPermanentFailure);
        Assert.Equal("1.0", Assert.Single(await _provider.GetInstalledAsync()).CurrentVersion);
    }

    [Fact]
    public async Task FailuresThatARetryCannotFixAreMarked()
    {
        Release("o/linux", "1.0", ("tool-linux-x64.tar.gz", [1]));
        var noAsset = await InstallAsync("o/linux");
        Assert.False(noAsset.Succeeded);
        Assert.True(noAsset.IsPermanentFailure);

        string wrong = Hash(HashAlgorithmName.SHA256, [1]) + "  tool-win64.zip";
        Release("o/tool", "1.0", ("tool-win64.zip", Archive("1.0")), ("SHA256SUMS", Encoding.ASCII.GetBytes(wrong)));
        var tampered = await InstallAsync("o/tool");
        Assert.False(tampered.Succeeded);
        Assert.True(tampered.IsPermanentFailure);

        const string direct = "https://example.com/dl/direct.zip";
        Serve(("direct.zip", Archive("1.0")));
        var unchecked_ = await _provider.InstallAsync(new PackageInstallRequest { PackageId = direct, RequireChecksumVerification = true });
        Assert.False(unchecked_.Succeeded);
        Assert.True(unchecked_.IsPermanentFailure);
    }

    [Theory]
    [InlineData("o/tool", "b/tool", null)]
    [InlineData("o/tool", "https://github.com/b/tool", null)]
    [InlineData("o/tool", "https://gitlab.com/o/tool", null)]
    [InlineData("o/tool", "o/tool", "gitlab")]
    [InlineData("o/tool", "https://example.com/dl/tool.zip", null)]
    public async Task ARepositoryWithTheSameLeafNameDoesNotReplaceTheInstalledApp(string installed, string other, string? source)
    {
        Release(installed, "1.0", ("tool-win64.zip", Archive("1.0")));
        await InstallAsync(installed);
        int requests = Handler.RequestedUrls.Count();
        var before = Assert.Single(await _provider.GetInstalledAsync());

        var conflict = await _provider.InstallAsync(new PackageInstallRequest { PackageId = other, Source = source });

        Assert.False(conflict.Succeeded);
        Assert.True(conflict.IsPermanentFailure);
        Assert.Contains(installed, conflict.Message, StringComparison.Ordinal);
        Assert.Contains("--repo", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(requests, Handler.RequestedUrls.Count());
        Assert.Equal(before, Assert.Single(await _provider.GetInstalledAsync()));
        Assert.Equal("1.0", await File.ReadAllTextAsync(Path.Combine(Current("tool"), "ver.txt")));
    }

    [Fact]
    public async Task AnExplicitIdInstallsSideBySideOrSwitchesToAFork()
    {
        Release("a/tool", "1.0", ("tool-win64.zip", Archive("1.0")));
        await InstallAsync("a/tool");
        Release("b/tool", "2.0", ("tool-win64.zip", Archive("2.0")));

        var sideBySide = await _provider.InstallAsync(new PackageInstallRequest { PackageId = "tool-b", RepoUrl = "b/tool" });
        Assert.True(sideBySide.Succeeded, sideBySide.Message);
        Assert.Equal(["tool", "tool-b"], (await _provider.GetInstalledAsync()).Select(p => p.PackageId));

        var fork = await _provider.InstallAsync(new PackageInstallRequest { PackageId = "tool", RepoUrl = "b/tool" });
        Assert.True(fork.Succeeded, fork.Message);
        Assert.Equal("b/tool", (await _provider.GetInstalledAsync())[0].RepoUrl);
    }

    [Theory]
    [InlineData("o/tool", "https://github.com/O/Tool")]
    [InlineData("https://github.com/o/tool.git", "o/tool")]
    [InlineData("o/tool", "https://www.github.com/o/tool/")]
    [InlineData(null, "o/tool")]
    public async Task TheSameRepositoryInAnotherSpellingIsNoConflict(string? recorded, string requested)
    {
        await TrackAsync("tool", "0.9", recorded);
        Release("o/tool", "1.0", ("tool-win64.zip", Archive("1.0")));

        var result = await InstallAsync(requested);

        Assert.True(result.Succeeded, result.Message);
    }

    [Fact]
    public async Task ADirectDownloadMayBeReplacedByAnotherFileOfTheSameHost()
    {
        Serve(("tool.zip", Archive("1.0")));
        await InstallAsync("https://example.com/v1/tool.zip");

        Assert.True((await InstallAsync("https://example.com/v2/tool.zip")).Succeeded);
        Assert.False((await InstallAsync("https://example.org/v2/tool.zip")).Succeeded);
    }

    [Fact]
    public async Task RepositoriesThatCannotBeCheckedAreReported()
    {
        await TrackAsync("bad", "1.0", "o/bad");
        await TrackAsync("good", "1.0", "o/good");
        await TrackAsync("slow", "1.0", "o/slow");
        Handler.RespondAsync = async (request, ct) =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("slow", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return url.Contains("bad", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "tag_name": "v2.0" }""") };
        };

        IPackageProvider provider = CreatePortable(updateCheckTimeout: TimeSpan.FromMilliseconds(500));
        var check = await provider.CheckUpdatesDetailedAsync();

        Assert.Equal("good", Assert.Single(check.Updates).PackageId);
        Assert.Equal(["bad", "slow"], check.Failures.Select(f => f.PackageId));
        Assert.All(check.Failures, f => Assert.Equal(PackageProviderKind.Portable, f.Provider));
        Assert.Contains("0.5 s", check.Failures[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpgradePrefersTheRowThatKnowsItsRepository()
    {
        await TrackAsync("tool", "1.0", null, "local");
        await TrackAsync("tool", "1.0", "o/tool");
        Release("o/tool", "2.0", ("tool-win64.zip", Archive("2.0")));

        foreach (string? source in new[] { null, "local" })
        {
            var result = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "tool", Source = source });
            Assert.True(result.Succeeded, result.Message);
        }
    }

    [Fact]
    public async Task CancellingAfterTheSwapStillRecordsTheInspectedVersion()
    {
        using var cts = new CancellationTokenSource();
        var provider = CreatePortable(new CancellingVerifier(Verifier, cts));
        Release("o/tool", "1.0", ("tool-win64.zip", Archive("1.0")));

        var result = await provider.InstallAsync(new PackageInstallRequest { PackageId = "o/tool" }, cancellationToken: cts.Token);

        Assert.True(result.Succeeded, result.Message);
        var version = Assert.Single(await Repository.GetVersionHistoryAsync(PackageKey.Create(PackageProviderKind.Portable, "tool", "github")));
        Assert.Equal("Test Publisher", version.AuthenticodePublisher);
        Assert.Equal(ReparsePointManager.GetJunctionTarget(Current("tool")), version.InstallPath);
    }

    [Fact]
    public async Task ShimOfAStandaloneExecutableStillResolvesAfterAnUpgrade()
    {
        foreach (string version in new[] { "1.0", "2.0" })
        {
            Release("o/tool", version, ("tool.exe", RunnableExe()));
            var result = version == "1.0"
                ? await _provider.InstallAsync(new PackageInstallRequest { PackageId = "o/tool", Shims = [new ShimDefinition("tool", "tool.exe")] })
                : await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "tool" });

            Assert.True(result.Succeeded, result.Message);
            var shim = Assert.Single(await Repository.GetShimsAsync(PackageKey.Create(PackageProviderKind.Portable, "tool", "github")));
            Assert.Equal("tool", shim.ShimName);
            Assert.True(File.Exists(Path.Combine(Current("tool"), shim.TargetRelativePath)), shim.TargetRelativePath);
        }
    }

    private Task<PackageOperationResult> InstallAsync(string packageId) =>
        _provider.InstallAsync(new PackageInstallRequest { PackageId = packageId });

    private string Current(string appId) => Paths.GetAppCurrentJunction(appId);

    private static byte[] Archive(string version) => Zip(("ver.txt", Encoding.ASCII.GetBytes(version)));

    private static byte[] RunnableZip(string version) => Zip(("tool.exe", RunnableExe()), ("ver.txt", Encoding.ASCII.GetBytes(version)));

    private void Release(string repository, string version, params (string Name, byte[] Body)[] assets)
    {
        string files = $"https://github.com/{repository}/releases/download/v{version}/";
        byte[] release = JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = "v" + version,
            assets = assets.Select(a => new { name = a.Name, browser_download_url = files + a.Name })
        });
        Serve([("/releases/latest", release), .. assets.Select(a => ("/" + a.Name, a.Body))]);
    }

    private Task TrackAsync(string id, string version, string? repoUrl, string source = "github") =>
        Repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = PackageKey.Create(PackageProviderKind.Portable, id, source),
            Provider = PackageProviderKind.Portable,
            PackageId = id,
            DisplayName = id,
            Source = source,
            CurrentVersion = version,
            RepoUrl = repoUrl
        });

    private sealed class CancellingVerifier(ISupplyChainVerifier inner, CancellationTokenSource cts) : ISupplyChainVerifier
    {
        public Task<SupplyChainVerificationResult> VerifyArchiveAsync(
            SupplyChainVerificationRequest request,
            IProgress<OperationProgress>? progress = null,
            CancellationToken cancellationToken = default) => inner.VerifyArchiveAsync(request, progress, cancellationToken);

        public BinaryInspectionResult InspectExtractedBinaries(string extractedDirectory)
        {
            cts.Cancel();
            return new BinaryInspectionResult(AuthenticodeStatus.NotApplicable, "Test Publisher", null, null);
        }

        public bool ClearMotwIfConfirmed(string path, bool userConfirmed) => inner.ClearMotwIfConfirmed(path, userConfirmed);
    }
}
