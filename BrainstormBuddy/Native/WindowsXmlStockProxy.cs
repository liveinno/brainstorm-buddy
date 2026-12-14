using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Networking.Connectivity;

namespace BrainstormBuddy.WebSearch;

/// <summary>Resolve the route with Windows policy before Core attaches XMLStock credentials.</summary>
internal static class WindowsXmlStockProxy
{
    internal static async ValueTask<XmlStockSystemProxyConfiguration?> ResolveAsync(Uri route, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var operation = NetworkInformation.GetProxyConfigurationAsync(route);
        var configuration = await operation.AsTask(ct).WaitAsync(ct).ConfigureAwait(false);
        return configuration is null ? null : new(configuration.ProxyUris, configuration.CanConnectDirectly);
    }
}
