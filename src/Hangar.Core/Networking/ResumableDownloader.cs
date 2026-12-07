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
/// Resumable chunked downloader supporting HTTP Range requests, ETag validation,
/// mirror URL prefixes, retries with backoff, and SHA-256 hashing.
/// </summary>
public sealed class ResumableDownloader(HttpClient httpClient, NetworkOptions? options = null)
{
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
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await DownloadCoreAsync(effectiveUrl, fullDest, partPath, metaPath, progress, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex))
            {
                lastException = ex;
                TimeSpan delay = TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt - 1));
                progress?.Report(new OperationProgress(
                    "download",
                    $"Transient error ({ex.Message}); retrying in {delay.TotalSeconds:F1}s (attempt {attempt + 1}/{maxAttempts})..."));
                await Task.Delay(delay, cancellationToken);
            }
        }

        throw new IOException($"Download failed for '{effectiveUrl}' after {maxAttempts} attempts.", lastException);
    }

    private async Task<DownloadResult> DownloadCoreAsync(
        string effectiveUrl,
        string fullDest,
        string partPath,
        string metaPath,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        long existingOffset = 0;
        string? savedETag = null;
        if (File.Exists(partPath))
        {
            existingOffset = new FileInfo(partPath).Length;
            savedETag = await ReadMetaETagAsync(metaPath, cancellationToken);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, effectiveUrl);
        if (existingOffset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingOffset, null);
            if (!string.IsNullOrWhiteSpace(savedETag))
            {
                request.Headers.TryAddWithoutValidation("If-Range", savedETag);
            }
        }

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        // If range is unsatisfiable (e.g. file already complete or server shrank it), restart cleanly.
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingOffset > 0)
        {
            TryDeleteFile(partPath);
            TryDeleteFile(metaPath);
            return await DownloadCoreAsync(effectiveUrl, fullDest, partPath, metaPath, progress, cancellationToken);
        }

        response.EnsureSuccessStatusCode();

        bool resumed = existingOffset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        long bytesWritten = resumed ? existingOffset : 0;
        long? totalBytes = response.Content.Headers.ContentRange?.Length
                           ?? (resumed && response.Content.Headers.ContentLength.HasValue
                               ? existingOffset + response.Content.Headers.ContentLength.Value
                               : response.Content.Headers.ContentLength);

        string? responseETag = response.Headers.ETag?.ToString();
        if (!string.IsNullOrWhiteSpace(responseETag))
        {
            await WriteMetaETagAsync(metaPath, responseETag, cancellationToken);
        }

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
            byte[] buffer = new byte[_options.BufferSizeBytes];
            int read;
            while ((read = await remoteStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                bytesWritten += read;

                double? pct = totalBytes is > 0 ? Math.Min(100.0, (double)bytesWritten / totalBytes.Value * 100.0) : null;
                progress?.Report(new OperationProgress(
                    "download",
                    resumed ? "Resuming download..." : "Downloading...",
                    pct,
                    bytesWritten,
                    totalBytes));
            }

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

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or IOException or TimeoutException;

    private static async Task<string?> ReadMetaETagAsync(string metaPath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(metaPath))
            {
                return null;
            }

            string json = await File.ReadAllTextAsync(metaPath, cancellationToken);
            var map = JsonSerializer.Deserialize(json, HangarJsonContext.Default.DictionaryStringString);
            return map is not null && map.TryGetValue("etag", out string? etag) ? etag : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteMetaETagAsync(string metaPath, string etag, CancellationToken cancellationToken)
    {
        try
        {
            var map = new Dictionary<string, string> { ["etag"] = etag };
            string json = JsonSerializer.Serialize(map, HangarJsonContext.Default.DictionaryStringString);
            await File.WriteAllTextAsync(metaPath, json, cancellationToken);
        }
        catch
        {
            // Non-fatal metadata write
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
