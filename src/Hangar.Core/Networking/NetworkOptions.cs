namespace Hangar.Core.Networking;

public sealed record NetworkOptions
{
    /// <summary>
    /// Optional custom proxy URL (e.g., "http://127.0.0.1:7890" or "socks5://127.0.0.1:1080").
    /// When null/empty, Hangar inherits the Windows system proxy automatically.
    /// </summary>
    public string? ProxyUrl { get; init; }

    /// <summary>
    /// Optional mirror URL prefix applied to GitHub/GitLab download URLs
    /// (e.g., "https://ghproxy.example.com/").
    /// </summary>
    public string? MirrorPrefix { get; init; }

    /// <summary>
    /// Maximum retry attempts for transient HTTP/IO errors.
    /// </summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>
    /// Chunk buffer size in bytes for streaming downloads.
    /// </summary>
    public int BufferSizeBytes { get; init; } = 128 * 1024;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Longest wait for the next bytes of a download body before the attempt is abandoned and resumed.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public string ApplyMirror(string originalUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalUrl);
        if (string.IsNullOrWhiteSpace(MirrorPrefix))
        {
            return originalUrl;
        }

        // Only rewrite remote HTTP(S) URLs, never localhost/loopback or already-mirrored URLs.
        if (!Uri.TryCreate(originalUrl, UriKind.Absolute, out var uri) ||
            uri.IsLoopback ||
            originalUrl.StartsWith(MirrorPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return originalUrl;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return originalUrl;
        }

        string prefix = MirrorPrefix.Trim();
        if (!prefix.EndsWith('/'))
        {
            prefix += "/";
        }

        return prefix + originalUrl;
    }
}
