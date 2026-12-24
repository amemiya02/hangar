using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Hangar.Core.Domain;
using Hangar.Core.Networking;

namespace Hangar.Integration.Tests;

public sealed class DownloadResilienceTests : IDisposable
{
    private const string Url = "https://downloads.example.com/tool.zip";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(20);

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"hangar-dl-test-{Guid.NewGuid():N}");

    private string Destination => Path.Combine(_tempRoot, "tool.zip");

    [Fact]
    public async Task NotFoundFailsAfterOneRequestAndNamesTheUrl()
    {
        var handler = new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

        var ex = await Assert.ThrowsAnyAsync<IOException>(() => DownloadAsync(handler));

        Assert.Equal(1, handler.RequestCount);
        Assert.Contains(Url, ex.Message, StringComparison.Ordinal);
        Assert.False(Assert.IsType<DownloadException>(ex).IsTransient);
    }

    [Fact]
    public async Task ServerErrorsAreRetriedUntilTheDownloadSucceeds()
    {
        byte[] payload = RandomBytes(4096);
        var handler = new ScriptedHandler((_, n) => n <= 2 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Full(payload));

        var result = await DownloadAsync(handler);

        Assert.Equal(3, handler.RequestCount);
        Assert.Equal(Sha256(payload), result.Sha256Hex);
    }

    [Fact]
    public async Task ExhaustedRetriesReportTheUrlAndAttemptCount()
    {
        var handler = new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var ex = await Assert.ThrowsAnyAsync<IOException>(() => DownloadAsync(handler, new NetworkOptions { MaxRetries = 1 }));

        Assert.Equal(2, handler.RequestCount);
        Assert.Contains(Url, ex.Message, StringComparison.Ordinal);
        Assert.Contains("2 attempt", ex.Message, StringComparison.Ordinal);
        Assert.True(Assert.IsType<DownloadException>(ex).IsTransient);
    }

    [Fact]
    public async Task HttpClientTimeoutIsRetriedInsteadOfActingAsCancellation()
    {
        byte[] payload = RandomBytes(4096);
        var handler = new ScriptedHandler((_, n) => n == 1
            ? throw new TaskCanceledException("The request timed out.", new TimeoutException())
            : Full(payload));

        var result = await DownloadAsync(handler);

        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(Sha256(payload), result.Sha256Hex);
    }

    [Fact]
    public async Task CallerCancellationIsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        var handler = new ScriptedHandler((_, _) =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadAsync(handler, cancellationToken: cts.Token));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task StalledBodyIsAbandonedAndResumed()
    {
        byte[] payload = RandomBytes(300_000);
        var handler = new ScriptedHandler((request, n) => n == 1
            ? Full(payload, new InterruptedStream(payload[..100_000], stall: true))
            : Range(request, payload));

        var result = await DownloadAsync(handler, new NetworkOptions { StallTimeout = TimeSpan.FromMilliseconds(300) }).WaitAsync(HangGuard);

        Assert.True(result.ResumedFromPartial);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Destination));
    }

    [Fact]
    public async Task ProgressIsThrottledToPercentStepsAndShowsSize()
    {
        byte[] payload = new byte[32 * 1024 * 1024];
        var reports = new RecordingProgress();

        await DownloadAsync(new ScriptedHandler((_, _) => Full(payload)), new NetworkOptions { BufferSizeBytes = 16 * 1024 }, reports);

        Assert.InRange(reports.Items.Count, 50, 110);
        Assert.Equal(100.0, reports.Items[^1].Percentage);
        Assert.Equal(payload.Length, reports.Items[^1].BytesReceived);
        Assert.Contains("100% (32.0 / 32.0 MB)", reports.Items[^1].Message, StringComparison.Ordinal);
        Assert.All(reports.Items, r => Assert.Contains("%", r.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProgressWithoutKnownTotalIsThrottledByTimeAndEndsWithTheFinalSize()
    {
        byte[] payload = new byte[8 * 1024 * 1024];
        var reports = new RecordingProgress();
        var handler = new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptedStream(payload, stall: false, endCleanly: true))
        });

        await DownloadAsync(handler, new NetworkOptions { BufferSizeBytes = 16 * 1024 }, reports);

        Assert.InRange(reports.Items.Count, 1, 100);
        Assert.Null(reports.Items[^1].Percentage);
        Assert.Contains("8.0 MB", reports.Items[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResumeRestartsWhenTheRemoteFileWasReplacedByOneOfAnotherSize()
    {
        byte[] original = RandomBytes(300_000);
        byte[] replacement = RandomBytes(350_000);
        await InterruptFirstDownloadAsync(original, _ => { });

        var handler = new ScriptedHandler((request, _) => Range(request, replacement));
        var result = await DownloadAsync(handler);

        Assert.False(result.ResumedFromPartial);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Destination));
    }

    [Fact]
    public async Task ResumeUsesLastModifiedAsValidatorWhenThereIsNoStrongETag()
    {
        byte[] original = RandomBytes(300_000);
        byte[] replacement = RandomBytes(300_000);
        var originalDate = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await InterruptFirstDownloadAsync(original, r =>
        {
            r.Headers.ETag = new EntityTagHeaderValue("\"weak\"", isWeak: true);
            r.Content.Headers.LastModified = originalDate;
        });

        DateTimeOffset? ifRange = null;
        var handler = new ScriptedHandler((request, _) =>
        {
            ifRange = request.Headers.IfRange?.Date;
            return ifRange is null ? Range(request, replacement) : Full(replacement);
        });
        await DownloadAsync(handler);

        Assert.Equal(originalDate, ifRange);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Destination));
    }

    [Fact]
    public async Task WeakETagAloneStillGuardsTheResumeAgainstASameSizeReplacement()
    {
        byte[] original = RandomBytes(300_000);
        byte[] replacement = RandomBytes(300_000);
        await InterruptFirstDownloadAsync(original, r => r.Headers.ETag = new EntityTagHeaderValue("\"a\"", isWeak: true));

        string? ifRange = null;
        var handler = new ScriptedHandler((request, _) =>
        {
            // RFC 9110: a weak ETag never satisfies If-Range, so the server sends the whole file.
            ifRange = request.Headers.TryGetValues("If-Range", out var values) ? values.Single() : null;
            var response = ifRange is null ? Range(request, replacement) : Full(replacement);
            response.Headers.ETag = new EntityTagHeaderValue("\"b\"", isWeak: true);
            return response;
        });
        var result = await DownloadAsync(handler);

        Assert.Equal(replacement, await File.ReadAllBytesAsync(Destination));
        Assert.False(result.ResumedFromPartial);
        Assert.Equal("W/\"a\"", ifRange);
    }

    [Fact]
    public async Task ResumeRestartsWhenThePartialReplyCarriesAnotherETag()
    {
        byte[] original = RandomBytes(300_000);
        byte[] replacement = RandomBytes(300_000);
        var sameDate = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await InterruptFirstDownloadAsync(original, r =>
        {
            r.Headers.ETag = new EntityTagHeaderValue("\"a\"", isWeak: true);
            r.Content.Headers.LastModified = sameDate;
        });

        // The date still matches, so the server continues the range; only its ETag shows the file changed.
        var handler = new ScriptedHandler((request, _) =>
        {
            var response = Range(request, replacement);
            response.Headers.ETag = new EntityTagHeaderValue("\"b\"", isWeak: true);
            response.Content.Headers.LastModified = sameDate;
            return response;
        });
        var result = await DownloadAsync(handler);

        Assert.Equal(replacement, await File.ReadAllBytesAsync(Destination));
        Assert.False(result.ResumedFromPartial);
    }

    [Fact]
    public async Task ResumeContinuesWhenThePartialReplyCarriesTheSameWeakETag()
    {
        byte[] payload = RandomBytes(300_000);
        await InterruptFirstDownloadAsync(payload, r => r.Headers.ETag = new EntityTagHeaderValue("\"a\"", isWeak: true));

        var handler = new ScriptedHandler((request, _) =>
        {
            var response = Range(request, payload);
            response.Headers.ETag = new EntityTagHeaderValue("\"a\"", isWeak: true);
            return response;
        });
        var result = await DownloadAsync(handler);

        Assert.True(result.ResumedFromPartial);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Destination));
    }

    [Fact]
    public async Task RestartWithoutValidatorDropsTheStaleETag()
    {
        byte[] first = RandomBytes(300_000);
        byte[] second = RandomBytes(300_000);
        await InterruptFirstDownloadAsync(first, r => r.Headers.ETag = new EntityTagHeaderValue("\"v1\""));
        await InterruptFirstDownloadAsync(second, _ => { });

        bool sentIfRange = true;
        var handler = new ScriptedHandler((request, _) =>
        {
            sentIfRange = request.Headers.IfRange is not null;
            return Range(request, second);
        });
        await DownloadAsync(handler);

        Assert.False(sentIfRange);
        Assert.Equal(second, await File.ReadAllBytesAsync(Destination));
    }

    [Fact]
    public async Task UnsatisfiableRangeIsNotRetriedForeverWhenThePartialFileCannotBeDeleted()
    {
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllBytesAsync(Destination + ".part", RandomBytes(1000));
        using var heldOpen = new FileStream(Destination + ".part", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var handler = new ScriptedHandler((_, n) => n <= 10
            ? new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            : throw new InvalidOperationException("The 416 restart is not bounded."));

        await Assert.ThrowsAnyAsync<IOException>(() => DownloadAsync(handler));

        Assert.Equal(2, handler.RequestCount);
    }

    private async Task<DownloadResult> DownloadAsync(
        ScriptedHandler handler,
        NetworkOptions? options = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var client = HangarHttpClientFactory.CreateClient(customHandler: handler);
        return await new ResumableDownloader(client, options).DownloadAsync(Url, Destination, progress, cancellationToken);
    }

    private async Task InterruptFirstDownloadAsync(byte[] payload, Action<HttpResponseMessage> configure)
    {
        var handler = new ScriptedHandler((_, _) =>
        {
            var response = Full(payload, new InterruptedStream(payload[..100_000], stall: false));
            configure(response);
            return response;
        });
        await Assert.ThrowsAnyAsync<IOException>(() => DownloadAsync(handler, new NetworkOptions { MaxRetries = 0 }));
        Assert.Equal(100_000, new FileInfo(Destination + ".part").Length);
    }

    private static HttpResponseMessage Full(byte[] payload, Stream? body = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = body is null ? new ByteArrayContent(payload) : new StreamContent(body)
        };
        response.Content.Headers.ContentLength = payload.Length;
        return response;
    }

    private static HttpResponseMessage Range(HttpRequestMessage request, byte[] payload)
    {
        if (request.Headers.Range?.Ranges.Single().From is not { } from)
        {
            return Full(payload);
        }

        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(payload[(int)from..]) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
        return response;
    }

    private static byte[] RandomBytes(int length)
    {
        byte[] bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static string Sha256(byte[] payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    private sealed class ScriptedHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(respond(request, ++RequestCount));
            }
            catch (Exception ex)
            {
                return Task.FromException<HttpResponseMessage>(ex);
            }
        }
    }

    private sealed class RecordingProgress : IProgress<OperationProgress>
    {
        public List<OperationProgress> Items { get; } = [];
        public void Report(OperationProgress value) => Items.Add(value);
    }

    /// <summary>Delivers its bytes, then ends, breaks the connection, or never answers again.</summary>
    private sealed class InterruptedStream(byte[] data, bool stall, bool endCleanly = false) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = Math.Min(buffer.Length, data.Length - _position);
            if (count > 0)
            {
                data.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            if (endCleanly)
            {
                return 0;
            }

            if (stall)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            throw new IOException("Connection reset.");
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best effort
        }
    }
}
