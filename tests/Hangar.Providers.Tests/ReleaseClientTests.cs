using System.Collections.Concurrent;
using System.Net;
using Hangar.Core.Domain;
using Hangar.Core.Networking;
using Hangar.Core.Persistence;
using Hangar.Core.Runtime;
using Hangar.Core.Security;
using Hangar.Providers.Portable;

namespace Hangar.Providers.Tests;

public sealed class ReleaseClientTests : IAsyncLifetime, IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-client-test-{Guid.NewGuid():N}");
    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;
    private readonly HangarDatabase _db;
    private readonly HangarRepository _repository;

    public ReleaseClientTests()
    {
        _http = HangarHttpClientFactory.CreateClient(customHandler: _handler);
        _db = new HangarDatabase(new HangarPaths(_tempRoot).DatabasePath);
        _repository = new HangarRepository(_db);
    }

    public Task InitializeAsync() => _db.InitializeAsync();

    [Theory]
    [InlineData("https://gitlab.com/g/app", "secret-of-Hangar:GitLabToken")]
    [InlineData("g/app", "secret-of-Hangar:GitLabToken")]
    [InlineData("https://gitlab.corp.example/g/app", "secret-of-Hangar:Token:gitlab.corp.example")]
    [InlineData("http://gitlab.com/g/app", null)]
    [InlineData("http://gitlab.corp.example/g/app", null)]
    [InlineData("https://gitlab/g/app", null)]
    [InlineData("https://github.com/g/app", null)]
    public async Task GitLabTokenIsSentOnlyToTheHostItBelongsToOverHttps(string repository, string? expectedToken)
    {
        await Record.ExceptionAsync(() => CreateGitLab(target => $"secret-of-{target}").GetLatestReleaseAsync(repository));

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(expectedToken, request.Headers.Authorization?.Parameter);
        Assert.False(request.Headers.Contains("PRIVATE-TOKEN"));
    }

    [Fact]
    public async Task GenericGitLabTokenIsNeverSentToAnotherHost()
    {
        var client = CreateGitLab(target => target == CredentialVaultService.GitLabTargetName ? "generic" : null);

        await Record.ExceptionAsync(() => client.GetLatestReleaseAsync("https://gitlab.evil.example/x/y"));

        var headers = Assert.Single(_handler.Requests).Headers;
        Assert.DoesNotContain("generic", headers.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://git.corp.local/g/app", "hangar token set git.corp.local")]
    [InlineData("http://git.corp.local/g/app", "only over https")]
    public async Task RejectedGitLabRequestExplainsWhichTokenIsMissing(string repository, string expectedHint)
    {
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.NotFound })
        {
            _handler.Respond = _ => new HttpResponseMessage(status);
            var error = await Assert.ThrowsAsync<ReleaseSourceException>(() => CreateGitLab(_ => null).GetLatestReleaseAsync(repository));
            Assert.Equal(status, error.StatusCode);
            Assert.Contains(expectedHint, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GitHubFailuresAreReportedInReadableTerms()
    {
        var client = new GitHubReleaseClient(_http, _repository, new CredentialVaultService());

        var invalid = await Assert.ThrowsAsync<ReleaseSourceException>(() => client.GetLatestReleaseAsync("not-a-repository"));
        Assert.Contains("owner/repo", invalid.Message, StringComparison.Ordinal);
        Assert.Empty(_handler.Requests);

        var missing = await Assert.ThrowsAsync<ReleaseSourceException>(() => client.GetLatestReleaseAsync("owner/app"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("owner/app", missing.Message, StringComparison.Ordinal);

        var missingTag = await Assert.ThrowsAsync<ReleaseSourceException>(() => client.GetReleaseByTagAsync("owner/app", "v9"));
        Assert.Contains("'v9'", missingTag.Message, StringComparison.Ordinal);

        _handler.Respond = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", "1900000000");
            return response;
        };
        var limited = await Assert.ThrowsAsync<ReleaseSourceException>(() => client.GetLatestReleaseAsync("owner/app"));
        Assert.Contains("rate limit", limited.Message, StringComparison.Ordinal);
        Assert.Contains("resets at", limited.Message, StringComparison.Ordinal);
    }

    private GitLabReleaseClient CreateGitLab(Func<string, string?> readSecret) => new(_http, _repository, readSecret);

    public async Task DisposeAsync() => await _db.DisposeAsync();

    public void Dispose()
    {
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

internal sealed class StubHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<HttpRequestMessage> _requests = new();

    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? RespondAsync { get; set; }
    public IEnumerable<HttpRequestMessage> Requests => _requests;
    public IEnumerable<string> RequestedUrls => _requests.Select(r => r.RequestUri!.AbsoluteUri);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return RespondAsync is not null ? RespondAsync(request, cancellationToken) : Task.FromResult(Respond(request));
    }
}
