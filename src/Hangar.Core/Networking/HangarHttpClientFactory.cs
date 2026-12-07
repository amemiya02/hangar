using System.Net;

namespace Hangar.Core.Networking;

/// <summary>
/// Builds resilient HttpClient instances with Windows system proxy inheritance,
/// optional HTTP/HTTPS/SOCKS5 custom proxy, and pooled sockets.
/// </summary>
public static class HangarHttpClientFactory
{
    public const string DefaultUserAgent = "Hangar/1.0 (Windows NT; Native Package Manager)";

    public static HttpMessageHandler CreateHandler(NetworkOptions? options = null)
    {
        options ??= new NetworkOptions();

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseProxy = true
        };

        if (!string.IsNullOrWhiteSpace(options.ProxyUrl))
        {
            var proxyUri = new Uri(options.ProxyUrl.Trim(), UriKind.Absolute);
            var proxy = new WebProxy(proxyUri)
            {
                BypassProxyOnLocal = true
            };

            if (!string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                string[] parts = proxyUri.UserInfo.Split(':', 2);
                proxy.Credentials = new NetworkCredential(
                    Uri.UnescapeDataString(parts[0]),
                    parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty);
            }

            handler.Proxy = proxy;
        }
        else
        {
            // Inherit Windows system proxy (WinINET / IE / PAC / environment variables).
            handler.Proxy = HttpClient.DefaultProxy;
        }

        return handler;
    }

    public static HttpClient CreateClient(NetworkOptions? options = null, HttpMessageHandler? customHandler = null)
    {
        options ??= new NetworkOptions();
        var client = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false)
            : new HttpClient(CreateHandler(options), disposeHandler: true);

        client.Timeout = options.RequestTimeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        return client;
    }
}
