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
}
