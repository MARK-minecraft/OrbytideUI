using System.Net;

namespace NativeAssistantPrototype;

/// <summary>
/// Single place that decides whether the app's own outbound HTTP should go through the bundled
/// sing-box mixed port. Loopback and LAN targets always bypass it because BypassProxyOnLocal is
/// on, so a local Ollama server keeps working while the proxy is up.
/// </summary>
internal static class ProxyHttp
{
    private static string? endpoint;

    public static bool IsEnabled => endpoint is not null;

    public static string? Endpoint => endpoint;

    /// <summary>"http://127.0.0.1:7890" while the core is running, null once it stops.</summary>
    public static void SetEndpoint(string? value)
        => endpoint = string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static void Clear() => endpoint = null;

    public static HttpClient Create(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.All
        };

        if (endpoint is not null && Uri.TryCreate(endpoint, UriKind.Absolute, out var proxyUri))
        {
            handler.Proxy = new WebProxy(proxyUri) { BypassProxyOnLocal = true };
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout ?? Timeout.InfiniteTimeSpan
        };
        return client;
    }
}
