using Hangar.Core.Persistence;

namespace Hangar.Core.Networking;

/// <summary>
/// The proxy and mirror saved in provider_settings. They apply to clients created after they were saved.
/// </summary>
public static class NetworkSettings
{
    public const string ProviderKey = "network";
    public const string ProxyUrlKey = "proxy_url";
    public const string MirrorPrefixKey = "mirror_prefix";

    private static readonly string[] ProxySchemes = ["http", "https", "socks4", "socks4a", "socks5"];

    /// <summary>An unusable value is left out and named, because it would otherwise break every request.</summary>
    public static async Task<NetworkOptions> LoadAsync(HangarRepository repository, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        string? proxyUrl = await repository.GetProviderSettingAsync(ProviderKey, ProxyUrlKey, cancellationToken);
        string? mirrorPrefix = await repository.GetProviderSettingAsync(ProviderKey, MirrorPrefixKey, cancellationToken);

        var ignored = new List<string>();
        if (!string.IsNullOrWhiteSpace(proxyUrl) && !IsValidProxyUrl(proxyUrl))
        {
            proxyUrl = null;
            ignored.Add(ProxyUrlKey);
        }

        if (!string.IsNullOrWhiteSpace(mirrorPrefix) && !IsValidMirrorPrefix(mirrorPrefix))
        {
            mirrorPrefix = null;
            ignored.Add(MirrorPrefixKey);
        }

        return new NetworkOptions { ProxyUrl = proxyUrl, MirrorPrefix = mirrorPrefix, IgnoredSettings = ignored };
    }

    public static bool IsValidProxyUrl(string? value) => HasScheme(value, ProxySchemes);

    public static bool IsValidMirrorPrefix(string? value) => HasScheme(value, ["http", "https"]);

    private static bool HasScheme(string? value, string[] schemes) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Host.Length > 0 &&
        schemes.Contains(uri.Scheme, StringComparer.Ordinal);
}
