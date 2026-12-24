namespace Hangar.Core.Discovery;

/// <summary>
/// Decides which service hosts a portable app: "github", "gitlab" or "direct" (plain archive download).
/// An explicit or stored source always wins; otherwise the URL's host decides, never a substring of the path.
/// </summary>
public static class PortableSourceResolver
{
    public const string GitHub = "github";
    public const string GitLab = "gitlab";
    public const string Direct = "direct";

    private static readonly string[] PortableExtensions =
    [
        ".zip", ".7z", ".tar.gz", ".tgz", ".tar.xz", ".txz", ".exe"
    ];

    public static string Resolve(string repositoryOrUrl, string? explicitSource = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryOrUrl);
        if (!string.IsNullOrWhiteSpace(explicitSource))
        {
            return explicitSource.Trim().ToLowerInvariant();
        }

        string input = repositoryOrUrl.Trim();
        if (IsDirectArchiveUrl(input))
        {
            return Direct;
        }

        if (!TryGetHttpUrl(input, out var uri))
        {
            // Bare slugs mean GitHub; gitlab-org/ is GitLab's own namespace and has always been accepted without a source.
            return input.StartsWith("gitlab-org/", StringComparison.OrdinalIgnoreCase) ||
                   input.StartsWith("gitlab.com/", StringComparison.OrdinalIgnoreCase)
                ? GitLab
                : GitHub;
        }

        if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase) ? Direct : GitHub;
        }

        // Self-hosted instances are commonly named gitlab.<company>; any other host needs an explicit source.
        return uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase) ? GitLab : Direct;
    }

    /// <summary>True for an http(s) URL whose path ends in an archive or executable that Hangar can deploy.</summary>
    public static bool IsDirectArchiveUrl(string value) =>
        TryGetHttpUrl(value, out var uri) && HasPortableExtension(uri.AbsolutePath.TrimEnd('/'));

    public static bool HasPortableExtension(string? fileName) =>
        fileName is not null &&
        PortableExtensions.Any(ext => fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    /// <summary>The decoded last path segment of an absolute URL, or null when there is none.</summary>
    public static string? GetUrlFileName(string? url)
    {
        if (!TryGetHttpUrl(url, out var uri))
        {
            return null;
        }

        string leaf = Uri.UnescapeDataString(uri.Segments[^1].TrimEnd('/'));
        return leaf.Length > 0 ? leaf : null;
    }

    private static bool TryGetHttpUrl(string? value, out Uri uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri!) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
