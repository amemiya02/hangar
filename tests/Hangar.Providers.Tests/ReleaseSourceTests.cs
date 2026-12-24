using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangar.Core.Discovery;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Portable;

namespace Hangar.Providers.Tests;

public sealed class ReleaseSourceTests : IAsyncLifetime, IDisposable
{
    // Nested so that a traversal of a few levels still lands inside the test's own temp folder.
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-source-test-{Guid.NewGuid():N}");
    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;
    private readonly HangarPaths _paths;
    private readonly HangarDatabase _db;
    private readonly HangarRepository _repository;
    private readonly AuditLogger _audit;
    private readonly PortableReleaseProvider _provider;

    public ReleaseSourceTests()
    {
        _http = HangarHttpClientFactory.CreateClient(customHandler: _handler);
        _paths = new HangarPaths(Path.Combine(_tempRoot, "a", "b", "hangar"));
        _db = new HangarDatabase(_paths.DatabasePath);
        _repository = new HangarRepository(_db);
        _audit = new AuditLogger(_paths, _repository);
        _provider = CreateProvider(TimeSpan.FromSeconds(30));
    }

    private PortableReleaseProvider CreateProvider(TimeSpan updateCheckTimeout) =>
        new(
            _paths,
            _repository,
            new GitHubReleaseClient(_http, _repository, new CredentialVaultService()),
            new GitLabReleaseClient(_http, _repository, _ => null),
            new HeuristicAssetScorer(),
            new ResumableDownloader(_http, new NetworkOptions { MaxRetries = 0 }),
            new PortableRuntimeService(
                _paths,
                _repository,
                _audit,
                new ArchiveExtractor(),
                new ShimManager(_paths, _repository),
                new ShellLinkService(_paths),
                new RestartManagerService()),
            new SupplyChainPipeline(new ChecksumVerifier(_http), new AuthenticodeInspector(), new DefenderScanner(), _audit))
        {
            UpdateCheckTimeout = updateCheckTimeout
        };

    public Task InitializeAsync() => _db.InitializeAsync();

    [Theory]
    [InlineData("https://git.corp.local/group/app", "gitlab", "https://git.corp.local/api/v4/projects/group%2Fapp/releases")]
    [InlineData("group/app", "gitlab", "https://gitlab.com/api/v4/projects/group%2Fapp/releases")]
    [InlineData("gitlab-org/cli", null, "https://gitlab.com/api/v4/projects/gitlab-org%2Fcli/releases")]
    [InlineData("https://gitlab.gnome.org/GNOME/app", null, "https://gitlab.gnome.org/api/v4/projects/GNOME%2Fapp/releases")]
    [InlineData("gitlab.com/group/app", null, "https://gitlab.com/api/v4/projects/group%2Fapp/releases")]
    [InlineData("someone/gitlab-tool", null, "https://api.github.com/repos/someone/gitlab-tool/releases/latest")]
    [InlineData("https://github.com/someone/gitlab-tool", null, "https://api.github.com/repos/someone/gitlab-tool/releases/latest")]
    [InlineData("https://gitlab.com/g/p/-/archive/v1/p-v1.zip", null, "https://gitlab.com/g/p/-/archive/v1/p-v1.zip")]
    public async Task InstallAsksTheServiceThatHostsTheRepository(string repoOrUrl, string? source, string expectedUrl)
    {
        await Record.ExceptionAsync(() => _provider.InstallAsync(new PackageInstallRequest { PackageId = repoOrUrl, Source = source }));

        Assert.StartsWith(expectedUrl, _handler.RequestedUrls.First(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchTreatsAnArchiveOnGitLabAsADirectDownload()
    {
        const string url = "https://gitlab.com/g/p/-/archive/v1/p-v1.zip";

        var result = Assert.Single(await _provider.SearchAsync(url));

        Assert.Equal("direct", result.Source);
        Assert.Empty(_handler.RequestedUrls);
    }

    [Fact]
    public async Task UpdateCheckUsesTheStoredSource()
    {
        await TrackAsync("corp-app", "1.0.0", "https://git.corp.local/group/app", "gitlab");
        _handler.Respond = _ => Json("""[{ "tag_name": "v1.1.0" }]""");

        var update = Assert.Single(await _provider.CheckUpdatesAsync());

        Assert.Equal("1.1.0", update.AvailableVersion);
        Assert.StartsWith("https://git.corp.local/", Assert.Single(_handler.RequestedUrls), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2.0.0", "v1.9.0", false)]
    [InlineData("2.0.0-rc1", "v1.9.0", false)]
    [InlineData("1.4", "1.4.0", false)]
    [InlineData("v1.2", "1.10", true)]
    [InlineData("1.0.0.1", "1.0.0.2", true)]
    [InlineData("nightly-a", "nightly-b", true)]
    [InlineData("nightly-a", "nightly-a", false)]
    public async Task UpdateIsOfferedOnlyForANewerRelease(string installed, string latestTag, bool expected)
    {
        await TrackAsync("app", installed, "owner/app");
        _handler.Respond = _ => Json(JsonSerializer.Serialize(new { tag_name = latestTag }));

        Assert.Equal(expected, (await _provider.CheckUpdatesAsync()).Count == 1);
    }

    [Fact]
    public async Task UpdateChecksRunWithBoundedParallelismInAStableOrder()
    {
        for (int i = 11; i >= 0; i--)
        {
            await TrackAsync($"app{i:D2}", "1.0.0", $"owner/app{i:D2}");
        }

        int active = 0;
        int peak = 0;
        _handler.RespondAsync = async (_, ct) =>
        {
            int now = Interlocked.Increment(ref active);
            InterlockedMax(ref peak, now);
            await Task.Delay(200, ct);
            Interlocked.Decrement(ref active);
            return Json("""{ "tag_name": "v2.0.0" }""");
        };

        var timer = Stopwatch.StartNew();
        var updates = await _provider.CheckUpdatesAsync();
        timer.Stop();

        Assert.Equal(Enumerable.Range(0, 12).Select(i => $"app{i:D2}"), updates.Select(u => u.PackageId));
        Assert.InRange(peak, 2, 6);
        Assert.True(timer.ElapsedMilliseconds < 2000, $"12 checks of 200 ms took {timer.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task ARepositoryThatNeverAnswersDoesNotBlockTheOthers()
    {
        await TrackAsync("good", "1.0.0", "owner/good");
        await TrackAsync("stuck", "1.0.0", "owner/stuck");
        _handler.RespondAsync = async (request, ct) =>
        {
            if (request.RequestUri!.AbsoluteUri.Contains("stuck", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return Json("""{ "tag_name": "v2.0.0" }""");
        };

        var updates = await CreateProvider(TimeSpan.FromMilliseconds(500)).CheckUpdatesAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("good", Assert.Single(updates).PackageId);
    }

    [Fact]
    public async Task ExplicitSourceOverloadsReachASelfHostedGitLab()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        const string repository = "https://git.corp.local/group/app";

        await Assert.ThrowsAsync<ReleaseSourceException>(() => _provider.GetLatestReleaseAsync(repository, "gitlab"));
        await Assert.ThrowsAsync<ReleaseSourceException>(() => _provider.GetReleaseByTagAsync(repository, "v1", "gitlab"));

        Assert.All(_handler.RequestedUrls, url => Assert.StartsWith("https://git.corp.local/api/v4/", url, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellingAnUpdateCheckIsNotMistakenForAFailedRepository()
    {
        await TrackAsync("app", "1.0.0", "owner/app");
        using var cts = new CancellationTokenSource();
        _handler.RespondAsync = async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.CheckUpdatesAsync(cts.Token));
    }

    [Theory]
    [InlineData(@"x\..\..\..\evil.zip")]
    [InlineData("x/../../../evil.zip")]
    [InlineData("Windows: x64")]
    [InlineData("Windows x64 build")]
    public async Task GitLabLinkTitleNeverDecidesWhereTheDownloadIsWritten(string linkTitle)
    {
        ServeGitLabRelease(linkTitle, checksums: null);

        var result = await _provider.InstallAsync(new PackageInstallRequest { PackageId = "https://gitlab.com/g/tool" });

        Assert.True(result.Succeeded, result.Message);
        string download = Assert.Single(Directory.GetFiles(_paths.DownloadsDirectory));
        Assert.EndsWith(".zip", download, StringComparison.Ordinal);
        Assert.Equal([download], Directory.GetFiles(_tempRoot, "*.zip", SearchOption.AllDirectories));
        Assert.True(File.Exists(Path.Combine(_paths.GetAppVersionDir("tool", "1.0.0"), "tool.txt")));

        var version = Assert.Single(await _repository.GetVersionHistoryAsync(PackageKey.Create(PackageProviderKind.Portable, "tool", "gitlab")));
        Assert.Equal(linkTitle, version.AssetName);
    }

    [Theory]
    [InlineData("tool-1.0.0-win64.zip")]
    [InlineData("Windows: x64")]
    public async Task ChecksumListedUnderTheLinkTitleOrTheRealFileNameIsEnforced(string listedName)
    {
        byte[] archive = ServeGitLabRelease("Windows: x64", $"{Sha256(ToolArchive())}  {listedName}\n");
        var request = new PackageInstallRequest { PackageId = "https://gitlab.com/g/tool", RequireChecksumVerification = true };

        var verified = await _provider.InstallAsync(request);
        Assert.True(verified.Succeeded, verified.Message);

        ServeGitLabRelease("Windows: x64", $"{Sha256([.. archive, 0])}  {listedName}\n");
        var tampered = await _provider.InstallAsync(request with { RequireChecksumVerification = false });
        Assert.False(tampered.Succeeded);
        Assert.Contains("MISMATCH", tampered.Message, StringComparison.Ordinal);
    }

    private byte[] ServeGitLabRelease(string linkTitle, string? checksums)
    {
        byte[] archive = ToolArchive();
        const string files = "https://gitlab.com/g/tool/-/releases/v1.0.0/downloads/";
        var links = new List<object> { new { name = linkTitle, direct_asset_url = files + "tool-1.0.0-win64.zip" } };
        if (checksums is not null)
        {
            links.Add(new { name = "SHA256SUMS", direct_asset_url = files + "SHA256SUMS" });
        }

        string release = JsonSerializer.Serialize(new[] { new { tag_name = "v1.0.0", assets = new { links } } });
        _handler.Respond = request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith(".zip", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
            var p when p.EndsWith("SHA256SUMS", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksums!) },
            _ => Json(release)
        };
        return archive;
    }

    private static byte[] ToolArchive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("tool.txt");
            entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var stream = entry.Open();
            stream.Write("tool"u8);
        }

        return buffer.ToArray();
    }

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private Task TrackAsync(string id, string version, string repoUrl, string source = "github") =>
        _repository.UpsertInstalledPackageAsync(new InstalledPackageRecord
        {
            Id = PackageKey.Create(PackageProviderKind.Portable, id, source),
            Provider = PackageProviderKind.Portable,
            PackageId = id,
            DisplayName = id,
            Source = source,
            CurrentVersion = version,
            RepoUrl = repoUrl
        });

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    public void Dispose()
    {
        _audit.Dispose();
        _http.Dispose();
        _handler.Dispose();
        try
        {
            ReparsePointManager.SafeDeleteDirectory(_tempRoot);
        }
        catch
        {
            // Best effort
        }
    }
}
