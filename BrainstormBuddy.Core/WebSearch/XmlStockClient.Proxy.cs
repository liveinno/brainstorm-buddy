using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography.X509Certificates;

namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockClient
{
    private static ValueTask<HttpClient?> CreateClientAsync(Uri route,
        Func<Uri, CancellationToken, ValueTask<XmlStockSystemProxyConfiguration?>>? resolveWindowsProxy, CancellationToken ct)
        => CreateRoutedClientAsync(route, static () => HttpClient.DefaultProxy, IsBuiltInWindowsProxy,
            resolveWindowsProxy, CreateProtectedHandler, ct);

    // Only the credential-free route leaves the caller for OS/PAC resolution. Never wait on the UI
    // thread; a late discovery result cannot trigger a send after cancellation.
    private static async ValueTask<HttpClient?> CreateRoutedClientAsync(Uri route, Func<IWebProxy> defaultProxy,
        Func<IWebProxy, bool> isBuiltInWindowsProxy,
        Func<Uri, CancellationToken, ValueTask<XmlStockSystemProxyConfiguration?>>? resolveWindowsProxy,
        Func<IWebProxy?, HttpMessageHandler> createHandler, CancellationToken ct)
    {
        IWebProxy? fixedProxy = null;
        try
        {
            var (policy, bypass, address) = await Task.Run(() => ResolveConfiguredProxy(defaultProxy(), route), ct)
                .WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!bypass && !IsDestination(address, route))
            {
                if (address is null)
                {
                    // The .NET 10 Windows resolver returns null for both DIRECT and failed discovery.
                    // Only a separate successful OS decision can disambiguate that resolver's null.
                    if (resolveWindowsProxy is null || !isBuiltInWindowsProxy(policy)) return null;
                    var configuration = await resolveWindowsProxy(route, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!TrySelectWindowsRoute(configuration, route, out address)) return null;
                }
                else if (!IsSupportedProxy(address)) return null;

                // Pin one route. The HTTP handler never re-resolves policy with the authenticated URI.
                if (address is not null) fixedProxy = new FixedProxy(address, policy.Credentials);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is ExternalException or HttpRequestException or IOException or
            NotSupportedException or InvalidOperationException or InvalidCastException or ArgumentException or
            SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
        ct.ThrowIfCancellationRequested();
        return new HttpClient(createHandler(fixedProxy));
    }

    private static (IWebProxy Policy, bool Bypass, Uri? Address) ResolveConfiguredProxy(IWebProxy policy, Uri route)
        => policy.IsBypassed(route) ? (policy, true, null) : (policy, false, policy.GetProxy(route));

    private static bool TrySelectWindowsRoute(XmlStockSystemProxyConfiguration? configuration, Uri route, out Uri? address)
    {
        address = null;
        if (configuration?.ProxyUris is not { } proxies) return false;

        var foundCandidate = false;
        foreach (var candidate in proxies)
        {
            foundCandidate = true;
            if (!IsSupportedProxy(candidate) || IsDestination(candidate, route)) continue;
            address = candidate;
            return true;
        }
        return !foundCandidate && configuration.CanConnectDirectly;
    }

    private static bool IsDestination(Uri? address, Uri route) => address is { IsAbsoluteUri: true } &&
        address.AbsoluteUri == route.AbsoluteUri;

    private static bool IsSupportedProxy(Uri? address) => address is { IsAbsoluteUri: true, Port: > 0 } &&
        address.Host.Length != 0 && address.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5";

    private static HttpMessageHandler CreateProtectedHandler(IWebProxy? proxy) => new PrivateFailures(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = proxy is not null,
        Proxy = proxy,
        SslOptions = new SslClientAuthenticationOptions { CertificateRevocationCheckMode = X509RevocationMode.Online },
        ActivityHeadersPropagator = null,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0
    });

    private sealed class FixedProxy(Uri address, ICredentials? credentials) : IWebProxy
    {
        public ICredentials? Credentials { get; set; } = credentials;
        public bool IsBypassed(Uri host) => false;
        public Uri GetProxy(Uri destination) => address;
    }

    private static bool IsBuiltInWindowsProxy(IWebProxy proxy)
    {
        var type = proxy.GetType();
        return OperatingSystem.IsWindows() && type.Assembly == typeof(HttpClient).Assembly &&
            type.FullName == "System.Net.Http.HttpWindowsProxy";
    }
}
