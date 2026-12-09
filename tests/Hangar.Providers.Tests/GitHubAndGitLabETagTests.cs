using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Security;
using Hangar.Providers.Portable;

namespace Hangar.Providers.Tests;

public sealed class GitHubAndGitLabETagTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-prov-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task GitHubClientPersistsETagAndServes304NotModifiedFromSqliteCache()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        var vault = new CredentialVaultService();

        const string releaseJson =
            """
            {
              "tag_name": "v14.1.1",
              "name": "ripgrep 14.1.1",
              "html_url": "https://github.com/BurntSushi/ripgrep/releases/tag/14.1.1",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "ripgrep-14.1.1-x86_64-pc-windows-msvc.zip",
                  "browser_download_url": "https://github.com/BurntSushi/ripgrep/releases/download/14.1.1/ripgrep-14.1.1-x86_64-pc-windows-msvc.zip",
                  "size": 2100000
                }
              ]
            }
            """;

        var handler = new ETagMockHandler("\"gh-etag-1411\"", releaseJson);
        using var http = HangarHttpClientFactory.CreateClient(customHandler: handler);
        var client = new GitHubReleaseClient(http, repo, vault);

        // First call -> 200 OK, ETag persisted to SQLite
        var first = await client.GetLatestReleaseAsync("BurntSushi/ripgrep");
        Assert.False(first.FromNotModifiedCache);
        Assert.Equal("14.1.1", first.Version);
        Assert.Single(first.Assets);
        Assert.Null(handler.LastIfNoneMatch);

        // Second call -> sends If-None-Match and receives 304 Not Modified
        var second = await client.GetLatestReleaseAsync("https://github.com/BurntSushi/ripgrep");
        Assert.True(second.FromNotModifiedCache);
        Assert.Equal("\"gh-etag-1411\"", handler.LastIfNoneMatch);
        Assert.Equal("14.1.1", second.Version);
        Assert.Single(second.Assets);
    }

    [Fact]
    public async Task GitLabClientParsesSelfHostedUrlsAndHonorsETag304()
    {
        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        var vault = new CredentialVaultService();

        var (baseUrl, projectPath) = GitLabReleaseClient.ParseGitLabTarget("https://git.corp.local/team/sub/my-tool/-/releases");
        Assert.Equal("https://git.corp.local", baseUrl);
        Assert.Equal("team/sub/my-tool", projectPath);

        const string glJson =
            """
            [
              {
                "tag_name": "v2.3.0",
                "name": "v2.3.0",
                "assets": {
                  "links": [
                    {
                      "name": "my-tool-2.3.0-windows-x64.zip",
                      "direct_asset_url": "https://git.corp.local/team/sub/my-tool/-/releases/v2.3.0/downloads/my-tool-2.3.0-windows-x64.zip"
                    }
                  ]
                }
              }
            ]
            """;

        var handler = new ETagMockHandler("\"gl-etag-230\"", glJson);
        using var http = HangarHttpClientFactory.CreateClient(customHandler: handler);
        var client = new GitLabReleaseClient(http, repo, vault);

        var r1 = await client.GetLatestReleaseAsync("https://git.corp.local/team/sub/my-tool");
        Assert.False(r1.FromNotModifiedCache);
        Assert.Equal("2.3.0", r1.Version);
        Assert.Single(r1.Assets);

        var r2 = await client.GetLatestReleaseAsync("https://git.corp.local/team/sub/my-tool");
        Assert.True(r2.FromNotModifiedCache);
        Assert.Equal("\"gl-etag-230\"", handler.LastIfNoneMatch);
    }

    [Fact]
    public async Task GitHubSearchResolvesDirectRepositoryUrlAndOwnerRepoSlug()
    {
        Assert.True(GitHubReleaseClient.TryParseOwnerRepo("https://github.com/amemiya02/pdf-x/", out string o1, out string r1, out bool url1));
        Assert.Equal(("amemiya02", "pdf-x", true), (o1, r1, url1));

        Assert.True(GitHubReleaseClient.TryParseOwnerRepo("github.com/amemiya02/pdf-x/releases/tag/v0.1.2", out string o2, out string r2, out bool url2));
        Assert.Equal(("amemiya02", "pdf-x", true), (o2, r2, url2));

        Assert.True(GitHubReleaseClient.TryParseOwnerRepo("amemiya02/pdf-x", out string o3, out string r3, out bool url3));
        Assert.Equal(("amemiya02", "pdf-x", false), (o3, r3, url3));

        Assert.False(GitHubReleaseClient.TryParseOwnerRepo("https://github.com/amemiya02/pdf-x/releases/download/v0.1.2/pdf-x.zip", out _, out _, out _));
        Assert.False(GitHubReleaseClient.TryParseOwnerRepo("pdf reader", out _, out _, out _));

        var paths = new HangarPaths(_tempRoot);
        await using var db = new HangarDatabase(paths.DatabasePath);
        await db.InitializeAsync();
        var repo = new HangarRepository(db);
        var vault = new CredentialVaultService();

        var handler = new RouteMockHandler(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["https://api.github.com/repos/amemiya02/pdf-x"] =
                """
                {
                  "name": "pdf-x",
                  "full_name": "amemiya02/pdf-x",
                  "html_url": "https://github.com/amemiya02/pdf-x",
                  "description": "A fast, quiet PDF reader for Windows.",
                  "owner": { "login": "amemiya02" }
                }
                """,
            ["https://api.github.com/repos/amemiya02/pdf-x/releases/latest"] =
                """
                {
                  "tag_name": "v0.1.2",
                  "name": "v0.1.2",
                  "html_url": "https://github.com/amemiya02/pdf-x/releases/tag/v0.1.2",
                  "draft": false,
                  "prerelease": false,
                  "assets": [
                    {
                      "name": "pdf-x-0.1.2-win-x64.zip",
                      "browser_download_url": "https://github.com/amemiya02/pdf-x/releases/download/v0.1.2/pdf-x-0.1.2-win-x64.zip",
                      "size": 123456
                    }
                  ]
                }
                """
        });

        using var http = HangarHttpClientFactory.CreateClient(customHandler: handler);
        var client = new GitHubReleaseClient(http, repo, vault);

        var results = await client.SearchRepositoriesAsync("https://github.com/amemiya02/pdf-x/");
        var item = Assert.Single(results);
        Assert.Equal("amemiya02/pdf-x", item.PackageId);
        Assert.Equal("pdf-x", item.DisplayName);
        Assert.Equal("0.1.2", item.LatestVersion);
        Assert.Equal("github", item.Source);
        Assert.Equal("amemiya02", item.Publisher);
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("/search/repositories", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CredentialVaultRoundTripsSecretThroughWindowsCredentialManager()
    {
        var vault = new CredentialVaultService();
        string target = $"Hangar:UnitTest:{Guid.NewGuid():N}";
        try
        {
            Assert.False(vault.HasSecret(target));
            vault.StoreSecret(target, "ghp_test_secret_12345");
            Assert.True(vault.HasSecret(target));
            Assert.Equal("ghp_test_secret_12345", vault.ReadSecret(target));
        }
        finally
        {
            vault.DeleteSecret(target);
            Assert.Null(vault.ReadSecret(target));
        }
    }

    private sealed class ETagMockHandler(string etag, string responseBody) : HttpMessageHandler
    {
        public string? LastIfNoneMatch { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastIfNoneMatch = request.Headers.TryGetValues("If-None-Match", out var vals)
                ? vals.FirstOrDefault()
                : null;

            if (string.Equals(LastIfNoneMatch, etag, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
            resp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
            return Task.FromResult(resp);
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

    private sealed class RouteMockHandler(IReadOnlyDictionary<string, string> routes) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            RequestedUrls.Add(url);

            if (routes.TryGetValue(url, out string? body))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
