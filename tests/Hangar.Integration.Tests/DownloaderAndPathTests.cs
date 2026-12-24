using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Hangar.Core.Networking;
using Hangar.Core.Runtime;

namespace Hangar.Integration.Tests;

public sealed class DownloaderAndPathTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-net-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task ResumableDownloaderResumesPartialPayloadViaHttpRangeAndVerifiesSha256()
    {
        Directory.CreateDirectory(_tempRoot);
        byte[] payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(payload));

        string dest = Path.Combine(_tempRoot, "artifact.zip");
        // Seed partial download (first 100 KB) to simulate resume after interrupted transfer.
        await File.WriteAllBytesAsync(dest + ".part", payload[..(100 * 1024)]);

        var handler = new RangeMockHttpHandler(payload, "\"etag-v1\"");
        using var client = HangarHttpClientFactory.CreateClient(customHandler: handler);
        var downloader = new ResumableDownloader(client);

        var result = await downloader.DownloadAsync("https://downloads.example.com/artifact.zip", dest);

        Assert.True(result.ResumedFromPartial);
        Assert.Equal(payload.Length, result.TotalBytes);
        Assert.Equal(expectedHash, result.Sha256Hex);
        Assert.Equal(100 * 1024, handler.LastRequestedRangeFrom);
        Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
        Assert.False(File.Exists(dest + ".part"));
    }

    [Fact]
    public void NetworkOptionsAppliesMirrorOnlyToRemoteUrls()
    {
        var opts = new NetworkOptions { MirrorPrefix = "https://gh.mirror.local" };
        Assert.Equal(
            "https://gh.mirror.local/https://github.com/org/repo/releases/download/v1/app.zip",
            opts.ApplyMirror("https://github.com/org/repo/releases/download/v1/app.zip"));
        Assert.Equal(
            "http://127.0.0.1:8080/local.zip",
            opts.ApplyMirror("http://127.0.0.1:8080/local.zip"));
    }

    [Theory]
    [InlineData("https://github.com/org/repo/releases/download/v1/app.zip", true)]
    [InlineData("https://objects.githubusercontent.com/x/app.zip", true)]
    [InlineData("https://gitlab.com/org/repo/-/releases/v1/downloads/app.zip", true)]
    [InlineData("https://gitlab.example.com/org/repo/-/releases/v1/downloads/app.zip", false)]
    [InlineData("https://notgithub.com/app.zip", false)]
    [InlineData("https://dl.example.com/app.zip", false)]
    public void MirrorServesOnlyGitHubAndGitLabDownloads(string url, bool mirrored)
    {
        var opts = new NetworkOptions { MirrorPrefix = "https://gh.mirror.local/" };
        Assert.Equal(mirrored ? "https://gh.mirror.local/" + url : url, opts.ApplyMirror(url));
    }

    [Theory]
    [InlineData("https://gitlab.com/mirror/", "https://gitlab.com/mirror/")]
    [InlineData(" https://gitlab.com/mirror ", "https://gitlab.com/mirror/")]
    [InlineData("https://raw.githubusercontent.com/mirror/", "https://raw.githubusercontent.com/mirror/")]
    [InlineData("https://GitHub.com/mirror/", "https://GitHub.com/mirror/")]
    [InlineData("https://gh.mirror.local/", "https://gh.mirror.local/")]
    public void AlreadyMirroredUrlsAreNotMirroredAgain(string mirrorPrefix, string expectedPrefix)
    {
        const string url = "https://github.com/org/repo/releases/download/v1/app.zip";
        var opts = new NetworkOptions { MirrorPrefix = mirrorPrefix };

        string mirrored = opts.ApplyMirror(url);

        Assert.Equal(expectedPrefix + url, mirrored);
        Assert.Equal(mirrored, opts.ApplyMirror(mirrored));
        string lowerCase = mirrored.ToLowerInvariant();
        Assert.Equal(lowerCase, opts.ApplyMirror(lowerCase));
    }

    [Fact]
    public void UserPathManagerEditsTokensIdempotentlyWithoutExpandingExistingVariables()
    {
        string raw = @"%USERPROFILE%\.dotnet\tools;C:\Windows\System32";
        string added = UserPathManager.AddPathToken(raw, UserPathManager.CanonicalShimsToken, out bool changed1);
        Assert.True(changed1);
        Assert.Equal(@"%USERPROFILE%\.dotnet\tools;C:\Windows\System32;%LocalAppData%\Hangar\shims", added);

        // Adding again (even with trailing slash or expanded path) must be a no-op.
        string again = UserPathManager.AddPathToken(added, UserPathManager.CanonicalShimsToken + @"\", out bool changed2);
        Assert.False(changed2);
        Assert.Equal(added, again);

        string removed = UserPathManager.RemovePathToken(added, UserPathManager.CanonicalShimsToken, out bool changed3);
        Assert.True(changed3);
        Assert.Equal(raw, removed);
    }

    private sealed class RangeMockHttpHandler(byte[] data, string etag) : HttpMessageHandler
    {
        public long? LastRequestedRangeFrom { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Range?.Ranges.FirstOrDefault() is { From: long from } && from < data.Length)
            {
                LastRequestedRangeFrom = from;
                byte[] slice = data[(int)from..];
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice)
                };
                resp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, data.Length - 1, data.Length);
                resp.Content.Headers.ContentLength = slice.Length;
                return Task.FromResult(resp);
            }

            var fullResp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data)
            };
            fullResp.Headers.ETag = EntityTagHeaderValue.Parse(etag);
            fullResp.Content.Headers.ContentLength = data.Length;
            return Task.FromResult(fullResp);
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
