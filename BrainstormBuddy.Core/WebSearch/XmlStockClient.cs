using System.Buffers;
using System.ComponentModel;
using System.Diagnostics.Tracing;
using System.Net;
using System.Text.Json;
using System.Xml;

namespace BrainstormBuddy.WebSearch;

/// <summary>Single-attempt XMLStock transport. Only the host decides when to reserve, send or poll.</summary>
public sealed partial class XmlStockClient : IDisposable
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(1);
    private readonly Func<Uri, CancellationToken, ValueTask<HttpClient?>> _createClient;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private int _disposed;

    public XmlStockClient() : this((route, ct) => CreateClientAsync(route, null, ct)) { }

    /// <summary>Supply the desktop OS resolver for ambiguous results from the built-in Windows proxy resolver.</summary>
    public XmlStockClient(Func<Uri, CancellationToken, ValueTask<XmlStockSystemProxyConfiguration?>> resolveWindowsProxy)
        : this((route, ct) => CreateClientAsync(route, resolveWindowsProxy, ct))
        => ArgumentNullException.ThrowIfNull(resolveWindowsProxy);

    internal XmlStockClient(HttpMessageHandler handler, TimeSpan? timeout = null, TimeProvider? timeProvider = null)
        : this((_, _) => ValueTask.FromResult<HttpClient?>(new HttpClient(handler, disposeHandler: false)), timeout, timeProvider) { }

    internal XmlStockClient(IWebProxy systemProxy, bool isBuiltInWindowsProxy,
        Func<Uri, CancellationToken, ValueTask<XmlStockSystemProxyConfiguration?>> resolveWindowsProxy,
        Func<IWebProxy?, HttpMessageHandler> createHandler)
        : this((route, ct) => CreateRoutedClientAsync(route, () => systemProxy, _ => isBuiltInWindowsProxy,
            resolveWindowsProxy, createHandler, ct)) { }

    private XmlStockClient(Func<Uri, CancellationToken, ValueTask<HttpClient?>> createClient,
        TimeSpan? timeout = null, TimeProvider? timeProvider = null)
    {
        _createClient = createClient;
        _timeout = timeout ?? DefaultTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lifetimeToken = _lifetime.Token;
    }

    public Task<XmlStockResponse> SendAsync(XmlStockRequest request, XmlStockCredentials credentials,
        CancellationToken ct = default) => SendCoreAsync(request, credentials, null, ct);

    /// <summary>
    /// Fetch this pending operation once. The host must enforce the wait interval, account scope and poll budget.
    /// Delayed Proxy retrieval uses only the saved ID; the query may be empty. Otherwise pass the exact original request.
    /// </summary>
    public Task<XmlStockResponse> PollAsync(XmlStockRequest request, XmlStockCredentials credentials,
        XmlStockPending pending, CancellationToken ct = default)
        => SendCoreAsync(request, credentials, pending ?? throw new ArgumentNullException(nameof(pending)), ct);

    private async Task<XmlStockResponse> SendCoreAsync(XmlStockRequest request, XmlStockCredentials credentials,
        XmlStockPending? pending, CancellationToken ct)
    {
        var sent = false;
        int? httpStatus = null;
        TimeSpan? retryAfter = null;
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var validation = ValidateRequest(request, today, pending?.Kind == XmlStockQueueKind.ProxyDelayed);
        if (validation is null && pending is not null && !MatchesContinuation(request, pending, credentials))
            validation = XmlStockValidationError.InvalidContinuation;
        if (validation is not null)
            return Outcome(XmlStockStatus.InvalidRequest, XmlStockBilling.NotBilled) with { ValidationError = validation };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
        deadline.CancelAfter(_timeout);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var clean = new ResultFilter(credentials);
            if (pending?.Kind != XmlStockQueueKind.ProxyDelayed)
            {
                if (request.PublicImageUrl is { } image &&
                    (clean.Protects(image) || !await IsPublicImageHostAsync(new Uri(image), deadline.Token).ConfigureAwait(false)))
                    return Outcome(XmlStockStatus.InvalidRequest, XmlStockBilling.NotBilled) with { ValidationError = XmlStockValidationError.InvalidImageUrl };
                if (clean.Protects(request.Query))
                    return Outcome(XmlStockStatus.InvalidRequest, XmlStockBilling.NotBilled) with { ValidationError = XmlStockValidationError.InvalidQuery };
            }
            var route = new Uri($"https://{XmlStockCredentials.Host}{ServicePath(request.Service)}");
            if (UnsafeHttpTracingEnabled()) return Outcome(XmlStockStatus.Forbidden, XmlStockBilling.NotBilled);
            using var client = await _createClient(route, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (client is null) return Outcome(XmlStockStatus.ProxyUnresolved, XmlStockBilling.NotBilled);
            if (UnsafeHttpTracingEnabled()) return Outcome(XmlStockStatus.Forbidden, XmlStockBilling.NotBilled);

            using var message = new PrivateGet(new Uri(route, BuildTarget(request, credentials, pending)));
            message.Headers.Accept.ParseAdd(request.Service == XmlStockService.Wordstat ? "application/json" : "application/xml, text/xml");
            deadline.Token.ThrowIfCancellationRequested();
            sent = true;
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            httpStatus = (int)response.StatusCode;
            var now = _timeProvider.GetUtcNow();
            retryAfter = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date
                ? (date > now ? date - now : TimeSpan.Zero) : null);
            if (httpStatus is >= 300 and < 400)
                return Outcome(XmlStockStatus.RedirectBlocked, UncertainBilling());
            if (httpStatus is 429 or 503)
            {
                retryAfter ??= DefaultCooldown;
                return Outcome(XmlStockStatus.Throttled, httpStatus == 503 ? XmlStockBilling.NotBilled : UncertainBilling());
            }
            if (httpStatus != 200)
                return httpStatus switch
                {
                    401 => Outcome(XmlStockStatus.AuthenticationFailed, XmlStockBilling.NotBilled),
                    403 or 407 => Outcome(XmlStockStatus.Forbidden, XmlStockBilling.NotBilled),
                    500 or 501 or 502 => Outcome(XmlStockStatus.ProviderUnavailable, XmlStockBilling.NotBilled),
                    408 or 504 => Outcome(XmlStockStatus.Timeout, UncertainBilling()),
                    _ => Outcome(XmlStockStatus.ProviderError, UncertainBilling())
                };

            var body = await ReadBodyAsync(response.Content, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            var result = Outcome(XmlStockStatus.Success, XmlStockBilling.Billed);
            return request.Service == XmlStockService.Wordstat
                ? ReadWordstat(request, result, body, clean)
                : ReadSearch(request, pending, result, body, clean);
        }
        catch (OperationCanceledException)
        {
            return Outcome(ct.IsCancellationRequested || _lifetimeToken.IsCancellationRequested
                ? XmlStockStatus.Cancelled : XmlStockStatus.Timeout, UncertainBilling());
        }
        catch (Exception ex) when (sent && ex is (InvalidDataException or XmlException or JsonException or InvalidOperationException))
        {
            return Outcome(XmlStockStatus.InvalidResponse, UncertainBilling());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or Win32Exception or NotSupportedException)
        {
            return Outcome(XmlStockStatus.TransportError, UncertainBilling());
        }

        XmlStockBilling UncertainBilling() => sent && pending?.Kind != XmlStockQueueKind.ProxyDelayed
            ? XmlStockBilling.Unknown : XmlStockBilling.NotBilled;
        XmlStockResponse Outcome(XmlStockStatus status, XmlStockBilling billing) => new()
        {
            Service = request.Service,
            Kind = request.Kind,
            Page = request.Page,
            RegionId = request.RegionId,
            AsOf = _timeProvider.GetUtcNow(),
            Status = status,
            Billing = billing,
            AiCharge = !request.AiOverview ? XmlStockAiCharge.NotRequested :
                billing == XmlStockBilling.NotBilled ? XmlStockAiCharge.Absent : XmlStockAiCharge.Unknown,
            WasSent = sent,
            HttpStatus = httpStatus,
            RetryAfter = retryAfter
        };
    }

    private static bool MatchesContinuation(XmlStockRequest request, XmlStockPending prior, XmlStockCredentials credentials)
        => prior.Kind switch
        {
            XmlStockQueueKind.ProxyDelayed => request.Service == XmlStockService.YandexProxy && request.Delayed &&
                IsRequestId(prior.RequestId) && !new ResultFilter(credentials).ContainsCredential(prior.RequestId!),
            XmlStockQueueKind.ProxyHybrid => request.Service == XmlStockService.YandexProxy && !request.Delayed && prior.RequestId is null,
            XmlStockQueueKind.LiveTurbo => request.Service == XmlStockService.YandexLive && request.Turbo && prior.RequestId is null,
            _ => false
        };

    private static bool IsRequestId(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool UnsafeHttpTracingEnabled()
    {
        // .NET 10 redacts public EventSource URI queries by default, but the opt-out and private
        // diagnostic tracing are not safe for a GET protocol that places credentials in the query.
        if (AppContext.TryGetSwitch("System.Net.Http.DisableUriRedaction", out var unredacted) && unredacted)
            return true;
        var env = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_NET_HTTP_DISABLEURIREDACTION");
        return env is "1" || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase) ||
            EventSource.GetSources().Any(source => source.Name == "Private.InternalDiagnostics.System.Net.Http" && source.IsEnabled());
    }

    private sealed class PrivateGet : HttpRequestMessage
    {
        internal PrivateGet(Uri uri) : base(HttpMethod.Get, uri)
        {
            Version = HttpVersion.Version11;
            VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            // Socket transport in .NET 10 otherwise retries a bodyless GET on premature EOF.
            // Explicitly serialize empty content, without ExpectContinue, to prevent that replay.
            Content = new ByteArrayContent([]);
            Content.Headers.ContentLength = 0;
            Headers.ExpectContinue = false;
            Headers.ConnectionClose = true;
        }

        public override string ToString() => "XMLStock GET (redacted)";
    }

    private sealed class PrivateFailures(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // A malformed HTTP status line can appear in an exception. Replace it before HttpClient's EventSource sees it.
            try { return await base.SendAsync(request, ct).ConfigureAwait(false); }
            catch (HttpRequestException error) { throw new HttpRequestException("XMLStock transport failed.", null, error.StatusCode); }
            catch (IOException) { throw new IOException("XMLStock transport failed."); }
            catch (OperationCanceledException) { throw new OperationCanceledException(ct); }
        }
    }

    private static async Task<ArraySegment<byte>> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        var length = content.Headers.ContentLength;
        if (length > MaxResponseBytes) throw new InvalidDataException("XMLStock response exceeds the byte limit.");
        if (content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unsupported XMLStock response encoding.");
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (length is { } exact)
        {
            var buffer = new byte[(int)exact];
            await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            return new ArraySegment<byte>(buffer);
        }
        using var body = new MemoryStream();
        var block = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(block.AsMemory(0, (int)Math.Min(block.Length, MaxResponseBytes - body.Length + 1)), ct)
                    .ConfigureAwait(false);
                if (read == 0) return new ArraySegment<byte>(body.GetBuffer(), 0, (int)body.Length);
                if (body.Length + read > MaxResponseBytes) throw new InvalidDataException("XMLStock response exceeds the byte limit.");
                body.Write(block, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block, clearArray: true);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
