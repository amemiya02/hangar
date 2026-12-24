namespace Hangar.Core.Networking;

public sealed record NetworkOptions
{
    private static readonly string[] MirroredHosts = ["github.com", "githubusercontent.com", "gitlab.com"];

    /// <summary>
    /// Optional custom proxy URL (e.g., "http://127.0.0.1:7890" or "socks5://127.0.0.1:1080").
    /// When null/empty, Hangar inherits the Windows system proxy automatically.
    /// </summary>
    public string? ProxyUrl { get; init; }

    /// <summary>
    /// Optional mirror URL prefix applied to download URLs on github.com, githubusercontent.com and gitlab.com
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

    /// <summary>Names of stored settings that were left out because their value is not usable.</summary>
    public IReadOnlyList<string> IgnoredSettings { get; init; } = [];

    public string ApplyMirror(string originalUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalUrl);
        if (string.IsNullOrWhiteSpace(MirrorPrefix))
        {
            return originalUrl;
        }

        // The mirror itself may be on one of the mirrored hosts, so never add the prefix twice.
        string prefix = MirrorPrefix.Trim();
        if (originalUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return originalUrl;
        }

        if (!Uri.TryCreate(originalUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            !MirroredHosts.Any(host => IsHostOrSubdomain(uri.Host, host)))
        {
            return originalUrl;
        }

        if (!prefix.EndsWith('/'))
        {
            prefix += "/";
        }

        return prefix + originalUrl;
    }

    private static bool IsHostOrSubdomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
