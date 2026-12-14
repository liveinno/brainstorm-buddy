using System.Net;
using System.Net.Sockets;

namespace BrainstormBuddy.Ai;

/// <summary>
/// Ограниченное обнаружение моделей на ЛОКАЛЬНЫХ эндпоинтах, настроенных
/// пользователем (Ollama/LM Studio/LocalAI/свой локальный сервер). Две границы:
/// 1) запрос уходит ТОЛЬКО на сконфигурированный BaseUrl провайдера — никакого
///    сканирования сети и подбора произвольных адресов;
/// 2) адрес обязан быть локальным (loopback/localhost/частный LAN-диапазон) —
///    имена хостов не разрешаем: «local» провайдеры по смыслу живут на той же
///    машине или в своей сети.
/// Вызывается только по действию пользователя (кнопка «Обновить список моделей»).
/// </summary>
public static class LocalModelDiscovery
{
    /// <summary>Эндпоинт локальный: http(s) + loopback/localhost/RFC1918/
    /// link-local/IPv6 ULA. Чужие DNS-имена и публичные адреса — false.</summary>
    public static bool IsLocalEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var u)) return false;
        if (u.Scheme != "http" && u.Scheme != "https") return false;
        var host = u.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true; // 127.0.0.0/8, ::1
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10                                    // 10.0.0.0/8
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)     // 172.16.0.0/12
                || (b[0] == 192 && b[1] == 168)                  // 192.168.0.0/16
                || (b[0] == 169 && b[1] == 254);                 // 169.254.0.0/16
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal                            // fe80::/10
                || (b[0] & 0xfe) == 0xfc;                        // ULA fc00::/7
        }
        return false;
    }

    /// <summary>
    /// GET {BaseUrl}{ModelsPath} провайдера → список id моделей. Не-локальный
    /// эндпоинт — отказ без единого сетевого обращения (Error заполнен).
    /// Дедлайн ограничен (дефолт 8с): локальный сервер либо отвечает сразу,
    /// либо его нет.
    /// </summary>
    public static async Task<ProviderModelLister.ModelListResult> FetchAsync(
        LlmProviderProfile profile,
        string? apiKey,
        CancellationToken ct = default,
        TimeSpan? timeout = null,
        HttpMessageHandler? handler = null)
    {
        if (!IsLocalEndpoint(profile?.BaseUrl))
        {
            return new ProviderModelLister.ModelListResult(
                Array.Empty<string>(),
                "endpoint is not local — discovery is limited to local endpoints",
                profile?.ModelsPath ?? "/models");
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(8));
        return await ProviderModelLister.FetchAsync(
            profile!, apiKey, paths: null, ct: timeoutCts.Token, model: null, handler: handler);
    }
}
