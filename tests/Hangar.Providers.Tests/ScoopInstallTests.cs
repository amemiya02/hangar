using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Hangar.Core.Domain;
using Hangar.Core.Persistence;
using Hangar.Providers.Scoop;

namespace Hangar.Providers.Tests;

public sealed class ScoopInstallTests : ProviderTestBase
{
    private const string Url = "https://example.com/files/";
    private static readonly byte[] Tool = "tool"u8.ToArray();

    private readonly ScoopPackageProvider _provider;

    public ScoopInstallTests() => _provider = CreateScoop();

    [Fact]
    public async Task UrlFragmentNamesTheDownloadSoAnArchiveIsExtracted()
    {
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}setup.exe#/dl.zip", "bin": "tool.exe" }""");
        Serve(("setup.exe", Zip(("tool.exe", Tool), ("readme.txt", Tool))));

        var result = await InstallAsync("app");

        Assert.True(result.Succeeded, result.Message);
        Assert.True(File.Exists(Path.Combine(Current("app"), "tool.exe")));
        Assert.True(File.Exists(Path.Combine(Current("app"), "readme.txt")));
        Assert.Equal(Url + "setup.exe", Assert.Single(Handler.RequestedUrls));
    }

    [Fact]
    public async Task UrlFragmentNeverDecidesWhereTheDownloadIsWritten()
    {
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}a.zip#/x/../../../../evil.zip", "bin": "tool.exe" }""");
        Serve(("a.zip", Zip(("tool.exe", Tool))));

        var result = await InstallAsync("app");

        Assert.True(result.Succeeded, result.Message);
        string zip = Assert.Single(Directory.GetFiles(TempRoot, "*.zip", SearchOption.AllDirectories));
        Assert.Equal(Paths.DownloadsDirectory, Path.GetDirectoryName(zip));
    }

    [Theory]
    [InlineData("""{ "version": "1.0", "url": "U/setup.exe", "innosetup": true, "bin": "tool.exe" }""", "Inno Setup")]
    [InlineData("""{ "version": "1.0", "url": "U/setup.exe", "installer": { "args": "/S" }, "bin": "tool.exe" }""", "installer")]
    [InlineData("""{ "version": "1.0", "architecture": { "64bit": { "url": "U/setup.exe", "installer": { "script": "x" } } } }""", "installer")]
    [InlineData("""{ "version": "1.0", "url": ["U/a.zip", "U/b.zip"], "bin": "tool.exe" }""", "2 files")]
    [InlineData("""{ "version": "1.0", "url": "U/setup.msi", "bin": "tool.exe" }""", "setup.msi")]
    [InlineData("""{ "version": "1.0", "url": "U/a.zip", "hash": "crc32:00000000" }""", "crc32")]
    [InlineData("""{ "version": "1.0", "url": "U/a.zip", "hash": "sha512:1234" }""", "sha512")]
    [InlineData("""{ "version": "1.0", "url": "U/a.zip", "hash": "0123456789abcdef0123456789abcdef01234567" }""", "hash")]
    public async Task ManifestThatNeedsMoreThanHangarCanDoFailsBeforeTheDownload(string manifest, string expectedReason)
    {
        AddManifest("app", manifest.Replace("U/", Url, StringComparison.Ordinal));

        var result = await InstallAsync("app");

        Assert.False(result.Succeeded);
        Assert.True(result.IsPermanentFailure);
        Assert.Contains(expectedReason, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Handler.RequestedUrls);
        Assert.Empty(await _provider.GetInstalledAsync());
    }

    [Theory]
    [InlineData("bundle\\\\app", "bundle/app/tool.exe", "tool.exe", "tool.exe")]
    [InlineData("bundle/app", "bundle/app/tool.exe", "tool.exe", "tool.exe")]
    [InlineData("app", "app/tool.exe", "tool.exe", "tool.exe")]
    [InlineData("app-1.0", "app-1.0/tool.exe", "tool.exe", "tool.exe", "app-1.0/readme.txt")]
    [InlineData(null, "app/tool.exe", "app\\\\tool.exe", "app\\tool.exe", "app/readme.txt")]
    public async Task AppRootIsTheExtractDirOrElseTheWholeArchive(
        string? extractDir,
        string archiveEntry,
        string bin,
        string expectedFile,
        string otherEntry = "docs/readme.txt")
    {
        string declared = extractDir is null ? string.Empty : $$""" "extract_dir": "{{extractDir}}", """;
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip", {{declared}} "bin": "{{bin}}" }""");
        Serve(("app.zip", Zip((archiveEntry, Tool), (otherEntry, Tool))));

        var result = await InstallAsync("app");

        Assert.True(result.Succeeded, result.Message);
        Assert.True(File.Exists(Path.Combine(Current("app"), expectedFile)), string.Join(", ", Directory.EnumerateFileSystemEntries(Current("app"))));
        Assert.Equal(expectedFile, Assert.Single(await Repository.GetShimsAsync(RuntimeId("app"))).TargetRelativePath);
    }

    [Fact]
    public async Task ExtractDirThatTheArchiveLacksIsAFailure()
    {
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip", "extract_dir": "app-1.0", "bin": "tool.exe" }""");
        Serve(("app.zip", Zip(("other/tool.exe", Tool))));

        var result = await InstallAsync("app");

        Assert.False(result.Succeeded);
        Assert.Contains("app-1.0", result.Message, StringComparison.Ordinal);
        Assert.Empty(await _provider.GetInstalledAsync());
    }

    [Fact]
    public async Task InstallerBehindAnArchiveFragmentIsNamedAsUnsupportedFormat()
    {
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}setup.exe#/dl.7z", "bin": "tool.exe" }""");
        Serve(("setup.exe", RunnableExe()));

        var result = await InstallAsync("app");

        Assert.False(result.Succeeded);
        Assert.True(result.IsPermanentFailure);
        Assert.Contains("unsupported installer format", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _provider.GetInstalledAsync());
    }

    [Fact]
    public async Task MissingProgramsAndSkippedScriptsAreReported()
    {
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip", "bin": ["tool.exe", "gone.exe"], "pre_install": "Copy-Item a b", "post_install": ["x"] }""");
        Serve(("app.zip", Zip(("tool.exe", Tool), ("other.exe", Tool))));

        var result = await InstallAsync("app");

        Assert.True(result.Succeeded, result.Message);
        Assert.Contains("gone.exe", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tool.exe", result.Message, StringComparison.Ordinal);
        Assert.Contains("pre_install", result.Message, StringComparison.Ordinal);
        Assert.Contains("post_install", result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SHA512", "sha512:")]
    [InlineData("SHA1", "sha1:")]
    [InlineData("MD5", "md5:")]
    [InlineData("SHA256", "sha256:")]
    [InlineData("SHA256", "")]
    public async Task DeclaredHashIsCheckedWithItsOwnAlgorithm(string algorithm, string prefix)
    {
        byte[] archive = Zip(("tool.exe", Tool));
        Serve(("app.zip", archive));
        var name = new HashAlgorithmName(algorithm);

        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip", "hash": "{{prefix}}{{Hash(name, [1])}}" }""");
        var tampered = await InstallAsync("app");

        Assert.False(tampered.Succeeded);
        Assert.True(tampered.IsPermanentFailure);
        Assert.Contains("mismatch", tampered.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Paths.GetAppRoot("scoop-app")));

        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip", "hash": "{{prefix}}{{Hash(name, archive).ToUpperInvariant()}}" }""");
        var genuine = await InstallAsync("app");
        Assert.True(genuine.Succeeded, genuine.Message);
    }

    [Theory]
    [InlineData("SHA512", true)]
    [InlineData("SHA256", true)]
    [InlineData("SHA1", false)]
    [InlineData("MD5", false)]
    [InlineData(null, false)]
    public async Task OnlyAStrongHashSatisfiesARequiredChecksum(string? algorithm, bool expected)
    {
        byte[] archive = Zip(("tool.exe", Tool));
        Serve(("app.zip", archive));
        string hash = algorithm is null
            ? string.Empty
            : $$""", "hash": "{{algorithm.ToLowerInvariant()}}:{{Hash(new HashAlgorithmName(algorithm), archive)}}" """;
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip" {{hash}} }""");

        var installed = await _provider.InstallAsync(new PackageInstallRequest { PackageId = "app", RequireChecksumVerification = true });
        Assert.Equal(expected, installed.Succeeded);
        Assert.Equal(!expected, installed.IsPermanentFailure);

        var upgraded = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "app", RequireChecksumVerification = true });
        Assert.Equal(expected, upgraded.Succeeded);
    }

    [Fact]
    public async Task RequestedVersionThatTheBucketDoesNotHaveIsAFailure()
    {
        AddManifest("jq", $$"""{ "version": "1.8", "url": "{{Url}}jq.zip" }""");
        Serve(("jq.zip", Zip(("jq.txt", Tool))));

        foreach (var result in new[]
        {
            await _provider.InstallAsync(new PackageInstallRequest { PackageId = "jq", Version = "1.7.1" }),
            await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "jq", TargetVersion = "1.7.1" })
        })
        {
            Assert.False(result.Succeeded);
            Assert.True(result.IsPermanentFailure);
            Assert.Contains("1.7.1", result.Message, StringComparison.Ordinal);
            Assert.Contains("1.8", result.Message, StringComparison.Ordinal);
        }

        Assert.Empty(Handler.RequestedUrls);
        Assert.True((await _provider.InstallAsync(new PackageInstallRequest { PackageId = "jq", Version = "v1.8" })).Succeeded);
    }

    [Fact]
    public async Task UpgradeMovesThePinAndStaysInTheRecordedBucket()
    {
        Serve(("one.zip", Zip(("a.txt", Tool))), ("two.zip", Zip(("a.txt", Tool))));
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}one.zip" }""", "main");
        await _provider.InstallAsync(new PackageInstallRequest { PackageId = "app", Source = "main", Version = "1.0" });
        AddManifest("app", $$"""{ "version": "2.0", "url": "{{Url}}two.zip" }""", "main");
        AddManifest("app", $$"""{ "version": "9.0", "url": "{{Url}}two.zip" }""", "extras");

        var result = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "app" });

        Assert.True(result.Succeeded, result.Message);
        var row = Assert.Single(await _provider.GetInstalledAsync());
        Assert.Equal(("main", "2.0", "2.0"), (row.Source, row.CurrentVersion, row.PinnedVersion));
    }

    [Theory]
    [InlineData("2.0", "1.9", false)]
    [InlineData("1.4", "1.4.0", false)]
    [InlineData("1.9", "1.10", true)]
    public async Task UpdateIsOfferedOnlyForANewerManifest(string installed, string manifest, bool expected)
    {
        await TrackAsync("app", installed, "main");
        AddManifest("app", $$"""{ "version": "{{manifest}}" }""");

        Assert.Equal(expected, (await _provider.CheckUpdatesAsync()).Count == 1);
    }

    [Fact]
    public async Task RunningAppKeepsItsVersionUntilTheSwapAndItsRowUntilTheUninstall()
    {
        await InstallRunnableAsync("1.0");
        using (await RunningApp.StartAsync(Path.Combine(Current("app"), "tool.exe")))
        {
            AddRunnable("2.0");
            var deferred = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "app", TargetVersion = "2.0" });

            Assert.True(deferred.DeferredSwap, deferred.Message);
            var pending = Assert.Single(await _provider.GetInstalledAsync());
            Assert.Equal("1.0", pending.CurrentVersion);
            Assert.Null(pending.PinnedVersion);
            Assert.Equal(PackageInstallStatus.PendingSwap, pending.Status);
            Assert.Single(await _provider.CheckUpdatesAsync());

            var refused = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "app", DeferSwapIfLocked = false });
            Assert.False(refused.Succeeded);
            Assert.False(refused.IsPermanentFailure);

            var uninstall = await _provider.UninstallAsync(new PackageUninstallRequest { PackageId = "app" });
            Assert.False(uninstall.Succeeded);
            Assert.Equal("app", Assert.Single(await _provider.GetInstalledAsync()).PackageId);
        }
    }

    [Fact]
    public async Task UpgradeClosesTheRunningAppWhenAsked()
    {
        await InstallRunnableAsync("1.0");
        using var running = await RunningApp.StartAsync(Path.Combine(Current("app"), "tool.exe"));
        AddRunnable("2.0");

        var result = await _provider.UpgradeAsync(new PackageUpgradeRequest { PackageId = "app", ForceCloseLockingProcesses = true });

        Assert.True(result.Succeeded, result.Message);
        Assert.False(result.DeferredSwap);
        Assert.True(running.HasExited);
        Assert.Equal("2.0", Assert.Single(await _provider.GetInstalledAsync()).CurrentVersion);
    }

    [Fact]
    public async Task UninstallFindsTheAppByNameInAnyBucket()
    {
        AddManifest("app", $$"""{ "version": "1.0", "url": "{{Url}}app.zip" }""", "extras");
        Serve(("app.zip", Zip(("a.txt", Tool))));
        await InstallAsync("app");

        var result = await _provider.UninstallAsync(new PackageUninstallRequest { PackageId = "App" });

        Assert.True(result.Succeeded, result.Message);
        Assert.Empty(await _provider.GetInstalledAsync());
        Assert.Empty(await Repository.GetInstalledPackagesAsync());
    }

    [Fact]
    public async Task AppInstalledByScoopItselfIsNotReportedAsUninstalled()
    {
        string current = Path.Combine(ScoopRoot, "apps", "native", "current");
        Directory.CreateDirectory(current);
        await File.WriteAllTextAsync(Path.Combine(current, "manifest.json"), """{ "version": "1.0" }""");

        var result = await _provider.UninstallAsync(new PackageUninstallRequest { PackageId = "native" });

        Assert.False(result.Succeeded);
        Assert.Contains("scoop uninstall native", result.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(current));

        Assert.False((await _provider.UninstallAsync(new PackageUninstallRequest { PackageId = "nope" })).Succeeded);
    }

    [Fact]
    public async Task RowWithoutAnInstalledAppIsRemovedByUninstall()
    {
        await TrackAsync("ghost", "1.0", "extras");

        var result = await _provider.UninstallAsync(new PackageUninstallRequest { PackageId = "ghost" });

        Assert.True(result.Succeeded, result.Message);
        Assert.Empty(await _provider.GetInstalledAsync());
    }

    private async Task InstallRunnableAsync(string version)
    {
        AddRunnable(version);
        var result = await InstallAsync("app");
        Assert.True(result.Succeeded, result.Message);
    }

    private void AddRunnable(string version)
    {
        AddManifest("app", $$"""{ "version": "{{version}}", "url": "{{Url}}app-{{version}}.zip", "bin": "tool.exe" }""");
        Serve(($"app-{version}.zip", Zip(("tool.exe", RunnableExe()), ("ver.txt", Tool))));
    }

    private Task<PackageOperationResult> InstallAsync(string name) => _provider.InstallAsync(new PackageInstallRequest { PackageId = name });

    private string Current(string name) => Paths.GetAppCurrentJunction($"scoop-{name}");

    private static string RuntimeId(string name) => PackageKey.Create(PackageProviderKind.Portable, $"scoop-{name}", "main");

    private Task TrackAsync(string name, string version, string bucket) =>
        Repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = PackageKey.Create(PackageProviderKind.Scoop, name, bucket),
            Provider = PackageProviderKind.Scoop,
            PackageId = name,
            DisplayName = name,
            Source = bucket,
            CurrentVersion = version
        });

    private void AddManifest(string name, string json, string bucket = "main")
    {
        Assert.NotNull(JsonNode.Parse(json));
        string dir = Path.Combine(ScoopRoot, "buckets", bucket, "bucket");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".json"), json);
    }
}
