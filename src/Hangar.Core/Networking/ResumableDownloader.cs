using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Hangar.Core.Domain;

namespace Hangar.Core.Networking;

public sealed record DownloadResult(
    string FilePath,
    long TotalBytes,
    string Sha256Hex,
    bool ResumedFromPartial,
    string? ETag);

/// <summary>
/// A download that failed for good. <see cref="IsTransient"/> is false when trying again cannot help (e.g. HTTP 404).
/// </summary>
public sealed class DownloadException(string message, bool isTransient, Exception innerException)
    : IOException(message, innerException)
{
    public bool IsTransient { get; } = isTransient;
}

/// <summary>
/// Resumable chunked downloader supporting HTTP Range requests, ETag/Last-Modified validation,
/// mirror URL prefixes, retries with backoff, and SHA-256 hashing.
/// </summary>
public sealed class ResumableDownloader(HttpClient httpClient, NetworkOptions? options = null)
{
    private const int HResultHandleDiskFull = unchecked((int)0x80070027);
    private const int HResultDiskFull = unchecked((int)0x80070070);
    private static readonly TimeSpan UnknownSizeReportInterval = TimeSpan.FromMilliseconds(200);

    private readonly NetworkOptions _options = options ?? new NetworkOptions();

    public async Task<DownloadResult> DownloadAsync(
        string url,
        string destinationPath,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        string effectiveUrl = _options.ApplyMirror(url);
        string fullDest = Path.GetFullPath(destinationPath);
        string? parentDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string partPath = fullDest + ".part";
        string metaPath = fullDest + ".part.meta";

        int maxAttempts = Math.Max(1, _options.MaxRetries + 1);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await DownloadCoreAsync(effectiveUrl, fullDest, partPath, metaPath, allowResume: true, progress, cancellationToken);
            }
            catch (Exception ex) when (IsDownloadFailure(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool transient = IsTransient(ex);
                if (!transient || attempt == maxAttempts)
                {
                    throw new DownloadException($"Download failed for '{effectiveUrl}' after {attempt} attempt(s): {ex.Message}", transient, ex);
                }

                TimeSpan delay = TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt - 1));
                progress?.Report(new OperationProgress(
                    "download",
                    $"Transient error ({ex.Message}); retrying in {delay.TotalSeconds:F1}s (attempt {attempt + 1}/{maxAttempts})..."));
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task<DownloadResult> DownloadCoreAsync(
        string effectiveUrl,
        string fullDest,
        string partPath,
        string metaPath,
        bool allowResume,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        long existingOffset = 0;
        PartialMetadata? saved = null;
        if (allowResume && File.Exists(partPath))
        {
            saved = await ReadMetaAsync(metaPath, cancellationToken);
            if (saved?.Url is null || saved.Url == effectiveUrl)
            {
                existingOffset = new FileInfo(partPath).Length;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, effectiveUrl);
        if (existingOffset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingOffset, null);
            if (saved?.IfRangeValidator is { } validator)
            {
                request.Headers.TryAddWithoutValidation("If-Range", validator);
            }
        }

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        // If the range is unsatisfiable (e.g. file already complete or server shrank it) or the reply does not
        // continue the partial file, restart once from the beginning.
        if (existingOffset > 0 &&
            (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable ||
             (response.StatusCode == HttpStatusCode.PartialContent && !ContinuesPartial(response, existingOffset, saved))))
        {
            TryDeleteFile(partPath);
            TryDeleteFile(metaPath);
            return await DownloadCoreAsync(effectiveUrl, fullDest, partPath, metaPath, allowResume: false, progress, cancellationToken);
        }

        response.EnsureSuccessStatusCode();

        bool resumed = existingOffset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        long bytesWritten = resumed ? existingOffset : 0;
        long? totalBytes = response.Content.Headers.ContentRange?.Length
                           ?? (resumed && response.Content.Headers.ContentLength.HasValue
                               ? existingOffset + response.Content.Headers.ContentLength.Value
                               : response.Content.Headers.ContentLength);

        string? responseETag = response.Headers.ETag?.ToString();
        FileMode fileMode = resumed ? FileMode.Append : FileMode.Create;
        await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var fileStream = new FileStream(
            partPath,
            fileMode,
            FileAccess.Write,
            FileShare.None,
            _options.BufferSizeBytes,
            useAsync: true))
        {
            // Written only after a fresh download has truncated the old bytes, so metadata never describes another file.
            if (!resumed || saved is null)
            {
                await WriteMetaAsync(
                    metaPath,
                    new PartialMetadata(
                        effectiveUrl,
                        totalBytes,
                        responseETag,
                        response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture)),
                    cancellationToken);
            }

            string verb = resumed ? "Resuming download..." : "Downloading...";
            int lastPercent = -1;
            long lastReportTimestamp = 0;
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            byte[] buffer = new byte[_options.BufferSizeBytes];
            int read;
            while ((read = await ReadWithStallTimeoutAsync(remoteStream, buffer, stallCts, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                bytesWritten += read;

                if (totalBytes is > 0)
                {
                    int percent = (int)(bytesWritten * 100 / totalBytes.Value);
                    if (percent > lastPercent && bytesWritten < totalBytes.Value)
                    {
                        lastPercent = percent;
                        progress?.Report(CreateProgress(verb, bytesWritten, totalBytes));
                    }
                }
                else if (Stopwatch.GetElapsedTime(lastReportTimestamp) >= UnknownSizeReportInterval)
                {
                    lastReportTimestamp = Stopwatch.GetTimestamp();
                    progress?.Report(CreateProgress(verb, bytesWritten, totalBytes));
                }
            }

            if (totalBytes is { } expected && bytesWritten != expected)
            {
                throw new IOException($"The server ended the transfer after {bytesWritten} of {expected} bytes.");
            }

            progress?.Report(CreateProgress(verb, bytesWritten, totalBytes));
            await fileStream.FlushAsync(cancellationToken);
        }

        // Compute deterministic SHA-256 over the completed file.
        string sha256Hex = await ComputeFileSha256Async(partPath, cancellationToken);

        // Atomically replace destination path.
        File.Move(partPath, fullDest, overwrite: true);
        TryDeleteFile(metaPath);

        return new DownloadResult(fullDest, bytesWritten, sha256Hex, resumed, responseETag);
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    private async Task<int> ReadWithStallTimeoutAsync(
        Stream stream,
        byte[] buffer,
        CancellationTokenSource stallCts,
        CancellationToken cancellationToken)
    {
        stallCts.CancelAfter(_options.StallTimeout);
        try
        {
            return await stream.ReadAsync(buffer, stallCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No data received for {_options.StallTimeout.TotalSeconds:F0} seconds.");
        }
        finally
        {
            stallCts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private static OperationProgress CreateProgress(string verb, long received, long? total)
    {
        const double megabyte = 1024 * 1024;
        if (total is not > 0)
        {
            return new OperationProgress(
                "download",
                string.Create(CultureInfo.InvariantCulture, $"{verb} {received / megabyte:F1} MB"),
                null,
                received,
                total);
        }

        double percent = Math.Min(100.0, received * 100.0 / total.Value);
        return new OperationProgress(
            "download",
            string.Create(CultureInfo.InvariantCulture, $"{verb} {Math.Floor(percent):F0}% ({received / megabyte:F1} / {total.Value / megabyte:F1} MB)"),
            percent,
            received,
            total);
    }

    private static bool ContinuesPartial(HttpResponseMessage response, long offset, PartialMetadata? saved)
    {
        var range = response.Content.Headers.ContentRange;
        return range?.From == offset &&
               (saved?.TotalBytes is null || range.Length is null || range.Length == saved.TotalBytes) &&
               (saved?.ETag is null || response.Headers.ETag is not { } etag || etag.Tag == WithoutWeakPrefix(saved.ETag));
    }

    private static bool IsWeakETag(string etag) => etag.StartsWith("W/", StringComparison.Ordinal);

    private static string WithoutWeakPrefix(string etag) => IsWeakETag(etag) ? etag[2..] : etag;

    private static bool IsDownloadFailure(Exception ex) =>
        ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException;

    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } status } =>
            status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
        IOException { HResult: HResultDiskFull or HResultHandleDiskFull } => false,
        _ => true
    };

    /// <summary>What the server said about the file a .part belongs to; used to avoid resuming a different file.</summary>
    private sealed record PartialMetadata(string? Url, long? TotalBytes, string? ETag, string? LastModified)
    {
        /// <summary>
        /// A weak ETag is the last resort, but never dropped: servers answer it with the whole file, whereas a
        /// range request without any validator would append the tail of a replaced file to the old bytes.
        /// </summary>
        public string? IfRangeValidator => ETag is not null && !IsWeakETag(ETag) ? ETag : LastModified ?? ETag;
    }

    private static async Task<PartialMetadata?> ReadMetaAsync(string metaPath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(metaPath))
            {
                return null;
            }

            string json = await File.ReadAllTextAsync(metaPath, cancellationToken);
            var map = JsonSerializer.Deserialize(json, HangarJsonContext.Default.DictionaryStringString);
            return map is null
                ? null
                : new PartialMetadata(
                    map.GetValueOrDefault("url"),
                    long.TryParse(map.GetValueOrDefault("total"), CultureInfo.InvariantCulture, out long total) ? total : null,
                    map.GetValueOrDefault("etag"),
                    map.GetValueOrDefault("last_modified"));
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteMetaAsync(string metaPath, PartialMetadata metadata, CancellationToken cancellationToken)
    {
        TryDeleteFile(metaPath);
        try
        {
            var map = new Dictionary<string, string>();
            AddIfPresent(map, "url", metadata.Url);
            AddIfPresent(map, "total", metadata.TotalBytes?.ToString(CultureInfo.InvariantCulture));
            AddIfPresent(map, "etag", metadata.ETag);
            AddIfPresent(map, "last_modified", metadata.LastModified);
            string json = JsonSerializer.Serialize(map, HangarJsonContext.Default.DictionaryStringString);
            await File.WriteAllTextAsync(metaPath, json, cancellationToken);
        }
        catch
        {
            // Non-fatal metadata write
        }
    }

    private static void AddIfPresent(Dictionary<string, string> map, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            map[key] = value;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
