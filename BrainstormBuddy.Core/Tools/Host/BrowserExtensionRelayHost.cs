using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Хост-сторона Browser Relay extension (MV3, папка browser-extension/ рядом с
/// приложением). Расширение — unpacked в пользовательском Chrome/Edge, оно само
/// исходящим WebSocket'ом цепляется к приложению (расширение не может держать
/// серверный сокет). Протокол кадров:
///   host → ext:  {"id":N, "command":"open|tabs|snapshot|screenshot|act|close", "args":{…}}
///   ext  → host: {"id":N, "ok":true|false, "error":"…", …поля результата}
///   ext  → host: {"hello":…}|{"ping":true} — служебные, отвечаем/игнорируем.
///
/// Параллельно тот же порт отдаёт HTTP-фасад того же контракта, что ждёт
/// HttpBuddyBrowserRelayClient (POST / {command,args} → JsonObject, GET /health):
/// он нужен для внешнего/тестового доступа и живой пробы — через него вся цепочка
/// проверяется без правок клиента.
///
/// Порт выбирается из диапазона <see cref="PortRangeStart"/>..+PortRangeCount:
/// расширение само сканирует его по маркеру {"app":"buddy-browser-relay"} на
/// /health, поэтому свободный первый порт — весь контракт адресации.
///
/// Как IBrowserRelayClient IsAvailableAsync = «расширение сейчас подключено»:
/// в цепочке FallbackBrowserRelayClient(extension, CDP) хост — primary.
/// </summary>
public sealed class BrowserExtensionRelayHost : IBrowserRelayClient, IBrowserRelayDiagnostics, IDisposable
{
    public const int PortRangeStart = 8765;
    public const int PortRangeCount = 35;
    private const int MaxMessageBytes = 32 * 1024 * 1024; // screenshot dataUrl
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);

    private readonly Func<string> _dataDir;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly object _wsLock = new();
    private WebSocket? _ws;
    private bool _chromeProfile;
    private long _msgId;
    private int _disposed;

    private BrowserExtensionRelayHost(HttpListener listener, string extensionDir, Func<string> dataDir)
    {
        _listener = listener;
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
        ExtensionDir = extensionDir;
        var prefix = listener.Prefixes.First();
        HttpEndpoint = new Uri(prefix);
        WsEndpoint = new UriBuilder(HttpEndpoint) { Scheme = "ws", Path = "ws" }.Uri;
    }

    /// <summary>Папка распакованного расширения (manifest.json внутри).</summary>
    public string ExtensionDir { get; }
    /// <summary>Базовый HTTP endpoint (то, что ждёт BUDDY_BROWSER_RELAY).</summary>
    public Uri HttpEndpoint { get; }
    /// <summary>WebSocket endpoint, к которому подключается service worker расширения.</summary>
    public Uri WsEndpoint { get; }
    public string? LastUnavailableReason { get; private set; }

    /// <summary>
    /// Создать хост, если папка расширения существует и нашёлся свободный порт
    /// в диапазоне сканирования. null — фича молча выключена (нет папки или
    /// все порты заняты чужими процессами), фолбэк-цепочка её просто пропустит.
    /// </summary>
    public static BrowserExtensionRelayHost? TryCreate(string? extensionDir, Func<string> dataDir)
    {
        if (string.IsNullOrWhiteSpace(extensionDir) || !File.Exists(Path.Combine(extensionDir, "manifest.json")))
            return null;
        for (var i = 0; i < PortRangeCount; i++)
        {
            var port = PortRangeStart + i;
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                var host = new BrowserExtensionRelayHost(listener, extensionDir, dataDir);
                _ = host.AcceptLoopAsync();
                return host;
            }
            catch (HttpListenerException) { /* порт занят — следующий */ }
            catch { /* неожиданно — не даём цепочке браузера умереть */ }
            try { listener.Close(); } catch { }
        }
        return null;
    }

    /// <summary>Умолчальное расположение: {AppBase}/browser-extension, при отладке —
    /// подъём по дереву каталогов до корня репозитория с browser-extension/.</summary>
    public static string? LocateExtensionDir()
    {
        var direct = Path.Combine(AppContext.BaseDirectory, "browser-extension");
        if (File.Exists(Path.Combine(direct, "manifest.json")))
            return direct;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "browser-extension");
            if (File.Exists(Path.Combine(candidate, "manifest.json")))
                return candidate;
        }
        return null;
    }

    // ---------- IBrowserRelayClient ----------

    public bool ExtensionConnected => _ws is { State: WebSocketState.Open };


    public Task<bool> IsAvailableAsync(CancellationToken ct)
        => Task.FromResult(ExtensionConnected);

    public string? ExtensionHint => ExtensionConnected ? null : UiText.Tr(
        $"Инструменты browser_* РАБОТАЮТ — сейчас через встроенный браузер Buddy " +
        $"(отдельное окно, без сессий владельца). Чтобы управлять основным Chrome/Edge " +
        $"владельца, нужно расширение «BrainstormBuddy Relay»: папка {ExtensionDir} — " +
        $"открыть chrome://extensions (edge://extensions), включить «Режим разработчика», " +
        $"«Загрузить распакованное расширение» и выбрать эту папку. Можно открыть её " +
        $"владельцу инструментом desktop_open_folder(path=\"{ExtensionDir}\").",
        $"browser_* tools ARE WORKING — currently via Buddy's embedded browser " +
        $"(separate window, no user sessions). To control the owner's main Chrome/Edge, " +
        $"the \"BrainstormBuddy Relay\" extension is needed: folder {ExtensionDir} — open " +
        $"chrome://extensions (edge://extensions), enable \"Developer mode\", click " +
        $"\"Load unpacked\" and select that folder. You may open the folder for the " +
        $"owner via desktop_open_folder(path=\"{ExtensionDir}\").");

    public Task<JsonObject?> SendAsync(string command, JsonObject args, CancellationToken ct) => SendAsync(command, args, ct, chromeOnly: false);

    internal async Task<JsonObject?> SendAsync(string command, JsonObject args, CancellationToken ct, bool chromeOnly)
    {
        var resp = await InvokeAsync(command, args, ct, chromeOnly).ConfigureAwait(false);
        // Скриншот приезжает dataURL'ом — выгружаем в файл, как CDP-бэкенд
        // ({dataDir}/shots/browser-*.png), чтобы contract инструментов совпадал.
        if (command == "screenshot" && resp["screenshotData"] is JsonValue dv && dv.TryGetValue<string>(out var dataUrl)
            && !string.IsNullOrEmpty(dataUrl))
        {
            const string marker = "base64,";
            var idx = dataUrl.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                try
                {
                    var png = Convert.FromBase64String(dataUrl[(idx + marker.Length)..]);
                    return await BrowserCaptureReceipt.SaveAsync(png, _dataDir(), ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    resp.Remove("screenshotData");
                    resp["ok"] = false;
                    resp["error"] = "screenshot save failed: " + ex.Message;
                }
            }
        }
        // BB-086: ответы расширения (snapshot/act/vault_fill и HTTP POST /)
        // проходят единый скруббер — парольные value и секретные ключи не
        // уходят наружу даже при баге на стороне страницы.
        BrowserResponseScrub.Scrub(resp);
        return resp;
    }

    /// <summary>Отправить команду подключённому расширению и дождаться ответа.</summary>
    private async Task<JsonObject> InvokeAsync(string command, JsonObject args, CancellationToken ct, bool chromeOnly = false)
    {
        WebSocket? ws;
        lock (_wsLock)
        {
            if (chromeOnly && !_chromeProfile) return new JsonObject { ["ok"] = false, ["error"] = "The requested Chrome profile is not connected to Buddy Browser Relay." };
            ws = _ws is { State: WebSocketState.Open } ? _ws : null;
        }
        if (ws == null)
            return new JsonObject { ["ok"] = false, ["error"] = "browser extension not connected" };

        var id = Interlocked.Increment(ref _msgId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var payload = new JsonObject
        {
            ["id"] = id,
            ["command"] = command,
            ["args"] = args?.DeepClone() as JsonObject ?? new JsonObject(),
        };
        try
        {
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally { _sendGate.Release(); }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CommandTimeout);
            await using var reg = timeout.Token.Register(
                () => tcs.TrySetException(new TimeoutException("browser extension response timeout")))
                .ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "extension relay: " + ex.Message };
        }
        finally { _pending.TryRemove(id, out _); }
    }

    // ---------- HTTP/WS listener ----------

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { return; } // listener closed/stopped
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (ctx.Request.HttpMethod == "GET" && path.Equals("/health", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["app"] = "buddy-browser-relay",
                    ["version"] = 1,
                    ["extensionConnected"] = ExtensionConnected,
                }).ConfigureAwait(false);
                return;
            }
            if (ctx.Request.HttpMethod == "GET" && path.Equals("/ws", StringComparison.OrdinalIgnoreCase))
            {
                if (!ctx.Request.IsWebSocketRequest)
                {
                    await WriteJsonAsync(ctx, 426, new JsonObject { ["ok"] = false, ["error"] = "websocket required" }).ConfigureAwait(false);
                    return;
                }
                await AcceptExtensionAsync(ctx).ConfigureAwait(false);
                return; // сокет живёт в фоне — контекст уже передан receive-циклу
            }
            if (ctx.Request.HttpMethod == "POST" && (path == "/" || path.Length == 0))
            {
                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
                    body = await reader.ReadToEndAsync().ConfigureAwait(false);
                var req = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
                var command = (string?)req["command"] ?? "";
                var cmdArgs = req["args"] as JsonObject ?? new JsonObject();
                var resp = await SendAsync(command, cmdArgs, CancellationToken.None).ConfigureAwait(false);
                await WriteJsonAsync(ctx, resp?["ok"]?.GetValue<bool>() == true ? 200 : 503, resp ?? new JsonObject { ["ok"] = false, ["error"] = "extension returned null" }).ConfigureAwait(false);
                return;
            }
            if (ctx.Request.HttpMethod == "GET" && (path == "/" || path.Length == 0))
            {
                await WriteJsonAsync(ctx, 200, new JsonObject
                {
                    ["app"] = "buddy-browser-relay",
                    ["ws"] = "/ws",
                    ["extensionConnected"] = ExtensionConnected,
                }).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(ctx, 404, new JsonObject { ["ok"] = false, ["error"] = "not found" }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { await WriteJsonAsync(ctx, 500, new JsonObject { ["ok"] = false, ["error"] = ex.Message }).ConfigureAwait(false); }
            catch { /* клиент уже отвалился */ }
        }
    }

    /// <summary>Принять WS от расширения: проверка Origin (только *-extension:// или
    /// без Origin), замена прежнего сокета (переподключение service worker'а) и
    /// receive-цикл, маршрутизующий ответы по id в _pending.</summary>
    private async Task AcceptExtensionAsync(HttpListenerContext ctx)
    {
        var origin = ctx.Request.Headers["Origin"];
        var originOk = string.IsNullOrEmpty(origin)
            || origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("safari-web-extension://", StringComparison.OrdinalIgnoreCase);
        if (!originOk)
        {
            await WriteJsonAsync(ctx, 403, new JsonObject { ["ok"] = false, ["error"] = "bad origin" }).ConfigureAwait(false);
            return;
        }
        WebSocket ws;
        try
        {
            var accepted = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            ws = accepted.WebSocket;
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            ctx.Response.Close();
            return;
        }
        WebSocket? previous;
        lock (_wsLock)
        {
            var ua = ctx.Request.UserAgent ?? "";
            _chromeProfile = ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) && !ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase) && !ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase);
            previous = _ws; _ws = ws;
        }
        if (previous != null) { try { previous.Abort(); } catch { } try { previous.Dispose(); } catch { } }
        try { Console.WriteLine($"[ext-relay] ws accepted from {ctx.Request.RemoteEndPoint} origin={origin ?? "-"}"); } catch { }
        LastUnavailableReason = null;
        _ = Task.Run(() => ReceiveLoopAsync(ws));
    }

    private async Task ReceiveLoopAsync(WebSocket ws)
    {
        var buf = new byte[64 * 1024];
        var ms = new MemoryStream();
        try
        {
            while (true)
            {
                ms.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, CancellationToken.None).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close)
                        throw new WebSocketException("extension closed");
                    ms.Write(buf, 0, r.Count);
                    if (ms.Length > MaxMessageBytes)
                        throw new InvalidOperationException("extension message too large");
                } while (!r.EndOfMessage);

                var msg = JsonNode.Parse(ms.GetBuffer().AsSpan(0, (int)ms.Length)) as JsonObject;
                if (msg == null) continue;
                if (msg["ping"] != null || msg["hello"] != null)
                {
                    // service worker шлёт ping для keepalive — хватает исходящего ack.
                    try
                    {
                        var pong = Encoding.UTF8.GetBytes("{\"pong\":true}");
                        await _sendGate.WaitAsync().ConfigureAwait(false);
                        try { await ws.SendAsync(pong, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false); }
                        finally { _sendGate.Release(); }
                    }
                    catch { }
                    continue;
                }
                if (msg["id"] is JsonValue idv && idv.TryGetValue<long>(out var id)
                    && _pending.TryGetValue(id, out var tcs))
                {
                    msg.Remove("id");
                    tcs.TrySetResult(msg);
                }
            }
        }
        catch (Exception ex) { try { Console.WriteLine($"[ext-relay] ws closed: {ex.GetType().Name} {ex.Message}"); } catch { } }
        finally
        {
            lock (_wsLock) if (ReferenceEquals(_ws, ws)) _ws = null;
            FailAllPending("browser extension disconnected");
            try { ws.Dispose(); } catch { }
        }
    }

    private void FailAllPending(string error)
    {
        foreach (var kv in _pending)
            kv.Value.TrySetResult(new JsonObject { ["ok"] = false, ["error"] = error });
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, JsonObject body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        WebSocket? ws;
        lock (_wsLock) { ws = _ws; _ws = null; }
        if (ws != null) { try { ws.Abort(); } catch { } try { ws.Dispose(); } catch { } }
        FailAllPending("browser extension host stopped");
        _stop.Dispose();
        _sendGate.Dispose();
    }
}
