namespace BrainstormBuddy.WebSearch;

public sealed partial class XmlStockClient
{
    private static XmlStockResponse SearchError(XmlStockRequest request, XmlStockPending? prior, XmlStockResponse result, int code)
    {
        if (request.Service == XmlStockService.YandexProxy)
        {
            if (code is 201 or 202 && prior?.Kind == XmlStockQueueKind.ProxyDelayed)
                return QueueResult(result, XmlStockQueueKind.ProxyDelayed, prior.RequestId, XmlStockBilling.NotBilled, code);
            if (code is 201 or 202 or 210 && !request.Delayed)
                return QueueResult(result, XmlStockQueueKind.ProxyHybrid, null,
                    code == 210 ? XmlStockBilling.Billed : XmlStockBilling.NotBilled, code,
                    initialChargeConfirmed: code == 210 || prior?.InitialChargeConfirmed == true);
            if (code == 203 && prior is not null)
                return result with { Status = XmlStockStatus.QueueExpired, Billing = XmlStockBilling.NotBilled, ProviderCode = code };
        }
        if (request.Service == XmlStockService.YandexLive && request.Turbo && code == 202)
            return QueueResult(result, XmlStockQueueKind.LiveTurbo, null, XmlStockBilling.NotBilled, code);
        return ProviderError(request.Service, result, code, prior);
    }

    private static XmlStockResponse QueueResult(XmlStockResponse result, XmlStockQueueKind kind, string? id,
        XmlStockBilling billing, int? code = null, bool initialChargeConfirmed = false)
    {
        var first = kind switch
        {
            XmlStockQueueKind.ProxyDelayed => TimeSpan.FromMinutes(1),
            XmlStockQueueKind.ProxyHybrid => TimeSpan.FromSeconds(30),
            _ => TimeSpan.FromSeconds(20)
        };
        var next = kind == XmlStockQueueKind.LiveTurbo ? first : TimeSpan.FromMinutes(1);
        // Hybrid exact rechecks normally don't charge, but no cache lifetime is documented; 210 may recur.
        // Turbo has no documented promise of free rechecks. Only delayed req_id retrieval is free by contract.
        var mayBeBilled = kind != XmlStockQueueKind.ProxyDelayed;
        return result with
        {
            Status = XmlStockStatus.Pending,
            Billing = billing,
            ProviderCode = code,
            Pending = new XmlStockPending(kind, id, first, next, mayBeBilled) { InitialChargeConfirmed = initialChargeConfirmed }
        };
    }

    private static XmlStockBilling SuccessBilling(XmlStockPending? prior) => prior?.Kind switch
    {
        XmlStockQueueKind.ProxyDelayed => XmlStockBilling.NotBilled,
        XmlStockQueueKind.ProxyHybrid when prior.InitialChargeConfirmed => XmlStockBilling.NotBilled,
        _ => XmlStockBilling.Billed
    };

    private static XmlStockResponse ProviderError(XmlStockService service, XmlStockResponse result, int code,
        XmlStockPending? prior = null)
    {
        var google = service == XmlStockService.Google;
        var live = service == XmlStockService.YandexLive;
        var proxy = service == XmlStockService.YandexProxy;
        var wordstat = service == XmlStockService.Wordstat;
        var billed = code switch
        {
            15 => !wordstat,
            1 or 19 or 10001 or 10002 => proxy || wordstat,
            18 or 37 or 210 => proxy,
            _ => false
        };
        var status = code switch
        {
            15 when !wordstat => XmlStockStatus.Empty,
            31 or 42 when google || live => XmlStockStatus.AuthenticationFailed,
            -34 when proxy || wordstat => XmlStockStatus.AuthenticationFailed,
            32 => XmlStockStatus.DailyLimit,
            55 => XmlStockStatus.Throttled,
            200 => XmlStockStatus.InsufficientBalance,
            -32 when proxy || wordstat => XmlStockStatus.InsufficientBalance,
            101 or 110 => XmlStockStatus.ProviderUnavailable,
            >= 2 and <= 14 when google => XmlStockStatus.InvalidRequest,
            >= 2 and <= 10 when live => XmlStockStatus.InvalidRequest,
            1 or 18 or 19 or 37 or 10001 or 10002 when proxy => XmlStockStatus.InvalidRequest,
            >= 2 and <= 9 when proxy => XmlStockStatus.InvalidRequest,
            1 or 19 or 10001 or 10002 when wordstat => XmlStockStatus.InvalidRequest,
            >= 2 and <= 10 when wordstat => XmlStockStatus.InvalidRequest,
            _ => XmlStockStatus.ProviderError
        };
        var documented = status != XmlStockStatus.ProviderError || code is >= 20 and <= 25 && (google || live) ||
            (code is 20 or 300) && (proxy || wordstat) || proxy && (code is 201 or 202 or 203);
        var billing = prior?.Kind == XmlStockQueueKind.ProxyDelayed ? XmlStockBilling.NotBilled : billed
            ? SuccessBilling(prior) : documented ? XmlStockBilling.NotBilled : XmlStockBilling.Unknown;
        return result with
        {
            Status = status,
            Billing = billing,
            AiCharge = result.AiCharge switch
            {
                XmlStockAiCharge.NotRequested => XmlStockAiCharge.NotRequested,
                _ when billing == XmlStockBilling.NotBilled => XmlStockAiCharge.Absent,
                XmlStockAiCharge.Present => XmlStockAiCharge.Present,
                XmlStockAiCharge.Absent => XmlStockAiCharge.Absent,
                _ => XmlStockAiCharge.Unknown
            },
            ProviderCode = documented ? code : null,
            RetryAfter = status == XmlStockStatus.Throttled ? result.RetryAfter ?? DefaultCooldown : result.RetryAfter,
            HasMore = status == XmlStockStatus.Empty ? false : result.HasMore
        };
    }
}
