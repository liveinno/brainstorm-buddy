using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Tools.Host;

/// <summary>
/// Поиск локального Chromium-браузера для встроенного фолбэка browser_*.
/// Порядок фиксированный и тестируемый: BUDDY_BROWSER_EXE (явный override) →
/// Chrome → Edge → Chromium. Firefox does not implement the CDP backend.
/// делегатами — юнит-тесты не зависят от машины.
/// </summary>
public static class BuddyBrowserLocator
{
    /// <summary>Env-override пути к exe — приоритет выше автопоиска.</summary>
    public const string ExeEnvVar = "BUDDY_BROWSER_EXE";

    /// <summary>Поддерживаемые CDP-браузеры в порядке предпочтения.</summary>
    public static readonly string[] ExeNames = { "chrome.exe", "msedge.exe", "chromium.exe" };

    /// <summary>Корневые каталоги установки браузеров (Program Files + LocalAppData).</summary>
    public static IReadOnlyList<string> CandidateRoots(
        Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var roots = new List<string>(3);
        foreach (var name in new[] { "ProgramFiles(x86)", "ProgramFiles", "LocalAppData" })
        {
            var v = getEnv(name);
            if (!string.IsNullOrWhiteSpace(v)) roots.Add(v);
        }
        return roots;
    }

    /// <summary>Полный путь к найденному браузеру или null (нет ни Edge, ни Chrome).</summary>
    public static string? FindBrowserExe(
        Func<string, string?>? getEnv = null,
        Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        var explicitPath = getEnv(ExeEnvVar);
        if (!string.IsNullOrWhiteSpace(explicitPath) && fileExists(explicitPath))
            return explicitPath;

        var rels = new[]
        {
            Path.Combine("Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine("Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine("Chromium", "Application", "chrome.exe"),
        };
        var roots = CandidateRoots(getEnv);
        foreach (var rel in rels)
            foreach (var root in roots)
            {
                var path = Path.Combine(root, rel);
                if (fileExists(path)) return path;
            }
        return null;
    }
}

/// <summary>
/// Встроенный фолбэк browser_*: запускает локальный Edge/Chrome с отдельным
/// профилем (<dataDir>\browser-profile) и --remote-debugging-port на свободном
/// порту, дальше управляет по Chrome DevTools Protocol (per-page WebSocket,
/// System.Net.WebSockets — без новых зависимостей). Профиль пользователя не
/// трогаем; процесс убиваем только свой (точный PID, запущенный нами).
/// Командный контракт — тот же фиксированный набор, что у relay
/// (open|tabs|snapshot|screenshot|act|close): JS-eval есть только внутри этого
/// исполнителя, наружу интерфейс не расширяется.
/// </summary>
public sealed class CdpBrowserRelayClient : IBrowserRelayClient, IBrowserRelayDiagnostics, IDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OpTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan NavTimeout = TimeSpan.FromSeconds(20);
    private const int SnapshotTextLimit = 12000;
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private readonly Func<string> _dataDir;
    private readonly Func<string?> _findExe;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _proc;
    private OwnedWindowsProcessSource? _ownedRootForMetrics;
    private int _port;
    private string? _wsUrl;
    private string? _targetId;
    private ClientWebSocket? _ws;
    private int _msgId;

    public CdpBrowserRelayClient(Func<string> dataDir, Func<string?>? findExe = null)
    {
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
        _findExe = findExe ?? (() => BuddyBrowserLocator.FindBrowserExe());
    }

    public string? LastUnavailableReason { get; private set; }

    /// <summary>Жив ли наш процесс браузера (запущен именно нами — чужой не трогаем).</summary>
    internal bool OwnProcessAlive => _proc is { HasExited: false };

    /// <summary>Без сайд-эффектов: доступен, если браузер уже наш или exe найдётся.</summary>
    public Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        if (OwnProcessAlive) return Task.FromResult(true);
        var exe = _findExe();
        LastUnavailableReason = exe != null ? null
            : UiText.Tr(
                "нет локального Edge/Chrome для встроенного браузерного режима",
                "no local Edge/Chrome found for the embedded browser fallback");
        return Task.FromResult(exe != null);
    }

    public async Task<JsonObject?> SendAsync(string command, JsonObject args, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(OpTimeout);
            try
            {
                await EnsureBrowserAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new JsonObject { ["ok"] = false, ["error"] = "embedded browser start failed: " + ex.Message };
            }
            try
            {
                JsonObject resp = command switch
                {
                    "open" => await CmdOpenAsync(args, cts.Token).ConfigureAwait(false),
                    "tabs" => await CmdTabsAsync(cts.Token).ConfigureAwait(false),
                    "snapshot" when string.Equals((string?)args["view"], "links", StringComparison.OrdinalIgnoreCase) => await PageLinksAsync(Math.Max(0, (int?)args["offset"] ?? 0), (string?)args["href_contains"], cts.Token).ConfigureAwait(false),
                    "snapshot" when string.Equals((string?)args["view"], "text", StringComparison.OrdinalIgnoreCase) => await PageTextAsync(Math.Max(0, (int?)args["offset"] ?? 0), (string?)args["match"], cts.Token).ConfigureAwait(false),
                    "snapshot" => await CmdSnapshotAsync(cts.Token).ConfigureAwait(false),
                    "screenshot" => await CmdScreenshotAsync(cts.Token).ConfigureAwait(false),
                    "act" => await CmdActAsync(args, cts.Token).ConfigureAwait(false),
                    "type_search" => await CmdActAsync(args, cts.Token, searchOnly: true).ConfigureAwait(false),
                    "close" => await CmdCloseAsync(args, cts.Token).ConfigureAwait(false),
                    "vault_fill" => await CmdVaultFillAsync(args, cts.Token).ConfigureAwait(false),
                    _ => new JsonObject { ["ok"] = false, ["error"] = "unknown command: " + command },
                };
                // BB-086: последняя линия защиты — секретные ключи/password-value
                // маскируются перед выходом из исполнителя.
                BrowserResponseScrub.Scrub(resp);
                return resp;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                return new JsonObject { ["ok"] = false, ["error"] = "embedded browser operation timed out" };
            }
            catch (Exception ex)
            {
                return new JsonObject { ["ok"] = false, ["error"] = "cdp error: " + ex.Message };
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>PID запущенного нами браузера (для логов/диагностики), null если нет.</summary>
    internal int? OwnPid => OwnProcessAlive ? _proc!.Id : null;

    /// <summary>Only the root started by this client. Never starts or searches for a browser.</summary>
    public WindowsProcessResourceSample? SampleOwnedBrowserRoot() =>
        Volatile.Read(ref _ownedRootForMetrics)?.Sample();

    public void Dispose()
    {
        Volatile.Write(ref _ownedRootForMetrics, null);
        try { _ws?.Dispose(); } catch { }
        try
        {
            if (OwnProcessAlive)
            {
                _proc!.Kill(entireProcessTree: true);
                _proc.WaitForExit(3000);
            }
        }
        catch { }
        try { _proc?.Dispose(); } catch { }
        _ws = null; _proc = null; _wsUrl = null; _targetId = null;
    }

    // ---------- запуск и подключение ----------

    private async Task EnsureBrowserAsync(CancellationToken ct)
    {
        if (OwnProcessAlive && _ws is { State: WebSocketState.Open }) return;

        if (!OwnProcessAlive)
        {
            var exe = _findExe()
                ?? throw new InvalidOperationException(UiText.Tr(
                    "нет локального Edge/Chrome для встроенного браузерного режима",
                    "no local Edge/Chrome found for the embedded browser fallback"));
            var profile = Path.Combine(_dataDir(), "browser-profile");
            Directory.CreateDirectory(profile);
            _port = FreePort();
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                // Видимое окно НЕ трогаем настройки пользователя: свой user-data-dir.
                Arguments = "--remote-debugging-port=" + _port +
                    " --user-data-dir=\"" + profile + "\"" +
                    " --no-first-run --no-default-browser-check" +
                    " --disable-session-crashed-bubble --hide-crash-restore-bubble" +
                    " --disable-features=Translate,ChromeWhatsNewUI" +
                    " --new-window about:blank",
            };
            _proc = Process.Start(psi) ?? throw new InvalidOperationException("browser process not started");
            Volatile.Write(ref _ownedRootForMetrics, OwnedWindowsProcessSource.FromStartedProcess(_proc));

            // Ждём, пока CDP-endpoint поднимется (холодный старт профиля ~2-5с).
            var deadline = DateTime.UtcNow + StartTimeout;
            var ready = false;
            using var probe = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested && _proc is { HasExited: false })
            {
                try
                {
                    using var resp = await probe.GetAsync(
                        $"http://127.0.0.1:{_port}/json/version", ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode) { ready = true; break; }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* ещё не поднялся */ }
                try { await Task.Delay(300, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            }
            if (!ready)
                throw new InvalidOperationException(
                    $"debug endpoint not ready within {StartTimeout.TotalSeconds}s" +
                    (_proc is { HasExited: true } ? $" (browser exited, code {_proc.ExitCode})" : ""));
        }
        await AttachPageAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Прицепиться к первой page-цели; нет ни одной — создать новую вкладку.</summary>
    private async Task AttachPageAsync(CancellationToken ct)
    {
        var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
        JsonObject? page = null;
        foreach (var t in tabs)
            if (t is JsonObject o && (string?)o["type"] == "page") { page = o; break; }
        page ??= await CreateTabAsync(null, ct).ConfigureAwait(false);
        var ws = (string?)page["webSocketDebuggerUrl"]
            ?? throw new InvalidOperationException("no page websocket url");
        _targetId = (string?)page["id"];
        _ws?.Dispose();
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        await _ws.ConnectAsync(new Uri(ws), ct).ConfigureAwait(false);
        _wsUrl = ws;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // ---------- HTTP-часть DevTools ----------

    private async Task<JsonArray> ListTabsAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var body = await http.GetStringAsync($"http://127.0.0.1:{_port}/json/list", ct).ConfigureAwait(false);
        return JsonNode.Parse(body) as JsonArray ?? new JsonArray();
    }

    /// <summary>PUT /json/new (Chrome 111+ требует PUT; GET — для старых версий).</summary>
    private async Task<JsonObject> CreateTabAsync(string? url, CancellationToken ct)
    {
        var endpoint = $"http://127.0.0.1:{_port}/json/new" +
            (url != null ? "?" + Uri.EscapeDataString(url) : "");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var resp = await http.PutAsync(endpoint, content: null, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            using var get = await http.GetAsync(endpoint, ct).ConfigureAwait(false);
            body = await get.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        return JsonNode.Parse(body) as JsonObject
            ?? throw new InvalidOperationException("json/new returned no tab object");
    }

    // ---------- CDP WebSocket ----------

    private async Task<JsonObject?> WsAsync(string method, JsonObject? parms, CancellationToken ct)
    {
        if (_ws is not { State: WebSocketState.Open })
            throw new InvalidOperationException("page websocket is not open");
        var id = ++_msgId;
        var req = new JsonObject { ["id"] = id, ["method"] = method };
        if (parms != null) req["params"] = parms;
        var bytes = Encoding.UTF8.GetBytes(req.ToJsonString());
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        var buf = new byte[8192];
        var ms = new MemoryStream();
        while (true)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await _ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("page websocket closed by browser");
                ms.Write(buf, 0, r.Count);
                if (ms.Length > MaxMessageBytes)
                    throw new InvalidOperationException("cdp message too large");
            } while (!r.EndOfMessage);

            var msg = JsonNode.Parse(ms.GetBuffer().AsSpan(0, (int)ms.Length)) as JsonObject;
            if (msg == null || (int?)msg["id"] != id) continue; // события/чужие ответы
            if (msg["error"] is JsonObject err)
                throw new InvalidOperationException($"{method}: {err["message"]}");
            return msg["result"] as JsonObject;
        }
    }

    /// <summary>Runtime.evaluate с returnByValue — единственная JS-привязка исполнителя.</summary>
    private async Task<JsonNode?> EvalAsync(string expression, CancellationToken ct)
    {
        var res = await WsAsync("Runtime.evaluate", new JsonObject
        {
            ["expression"] = expression,
            ["returnByValue"] = true,
        }, ct).ConfigureAwait(false);
        if (res?["exceptionDetails"] is JsonObject ex)
            throw new InvalidOperationException("js: " +
                (ex["exception"]?["description"] ?? ex["text"] ?? "exception").ToJsonString());
        // Узел принадлежит документу res — возвращаем deep-clone, иначе attach
        // в другой JsonObject бросает «node already has a parent».
        return res?["result"]?["value"]?.DeepClone();
    }

    private static string Js(string s) => JsonSerializer.Serialize(s);

    /// <summary>Дождаться document.readyState == "complete" (поллинг, без подписки на события).</summary>
    private async Task WaitForLoadAsync(CancellationToken ct)
    {
        await Task.Delay(400, ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + NavTimeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if ((string?)await EvalAsync("document.readyState", ct).ConfigureAwait(false) == "complete")
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* страница в переходе между документами */ }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private async Task NavigateAsync(string url, CancellationToken ct)
    {
        var res = await WsAsync("Page.navigate", new JsonObject { ["url"] = url }, ct).ConfigureAwait(false);
        if (res?["errorText"] is { } err)
            throw new InvalidOperationException("navigate failed: " + err);
        await WaitForLoadAsync(ct).ConfigureAwait(false);
    }

    private async Task<JsonObject> PageInfoAsync(CancellationToken ct)
    {
        var info = new JsonObject { ["ok"] = true, ["mode"] = "embedded-chromium" };
        var title = (string?)await EvalAsync("document.title", ct).ConfigureAwait(false);
        var url = (string?)await EvalAsync("location.href", ct).ConfigureAwait(false);
        var text = (string?)await EvalAsync(
            "(document.body && document.body.innerText || '').slice(0," + SnapshotTextLimit + ")",
            ct).ConfigureAwait(false);
        info["title"] = title;
        info["url"] = url;
        info["text"] = text;
        if (text is { Length: >= SnapshotTextLimit })
            info["truncated"] = true;
        return info;
    }

    // ---------- команды ----------

    // ---------- vault_fill (BB-086) ----------

    /// <summary>
    /// Слепое заполнение логин-формы: JS зеркалит vaultFillInPage из
    /// browser-extension/background.js — повторная проверка location.hostname
    /// против expectedHost (защита от редиректа между C#-проверкой и заливкой),
    /// input/change события для SPA, детекция OTP/2FA. Секрет из страницы не
    /// возвращается — только статус.
    /// </summary>
    private async Task<JsonObject> CmdVaultFillAsync(JsonObject args, CancellationToken ct)
    {
        var expectedHost = (string?)args["expectedHost"] ?? "";
        var login = (string?)args["login"];
        var password = (string?)args["password"] ?? "";
        var submit = args["submit"]?.GetValue<bool>() == true;
        var expr = "(" + VaultFillJs + ")(" + Js(expectedHost) + "," +
            (login == null ? "null" : Js(login)) + "," + Js(password) + "," +
            (submit ? "true" : "false") + ")";
        var res = await EvalAsync(expr, ct).ConfigureAwait(false);
        var obj = res as JsonObject ?? new JsonObject { ["ok"] = false, ["status"] = "unavailable" };
        obj["mode"] = "embedded-chromium";
        return obj;
    }

    // Держать в синхроне с vaultFillInPage в browser-extension/background.js.
    private const string VaultFillJs = """
        function(expectedHost, login, password, submit) {
          var host = (location.hostname || '').toLowerCase().replace(/\.$/, '');
          var exp = String(expectedHost || '').toLowerCase().replace(/\.$/, '');
          var isIp = function(h){ return h === 'localhost' || h === '::1' || /^\d{1,3}(\.\d{1,3}){3}$/.test(h) || h.indexOf(':') >= 0; };
          var hostOk = host === exp || (!isIp(exp) && host.substr(-('.' + exp).length) === '.' + exp);
          if (!hostOk)
            return { ok: false, status: 'domain_mismatch', expected_domain: exp, actual_domain: host };
          var visible = function(el){ var r = el.getBoundingClientRect(); var cs = getComputedStyle(el);
            return r.width > 0 && r.height > 0 && cs.visibility !== 'hidden' && cs.display !== 'none'; };
          var setVal = function(el, v){ el.focus();
            var d = Object.getOwnPropertyDescriptor(el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype, 'value');
            if (d && d.set) d.set.call(el, v); else el.value = v;
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true })); };
          var inputs = [].slice.call(document.querySelectorAll('input'));
          var pw = inputs.find(function(i){ return String(i.type).toLowerCase() === 'password' && visible(i) && !i.disabled && !i.readOnly; });
          var scope = pw && pw.form ? pw.form : document;
          var isLoginish = function(i){
            var t = String(i.type || 'text').toLowerCase();
            if (['text', 'email', 'tel', ''].indexOf(t) < 0) return false;
            var s = [i.name, i.id, i.getAttribute('autocomplete'), i.getAttribute('placeholder'), i.getAttribute('aria-label')].join(' ').toLowerCase();
            return /user|login|email|e-mail|account|phone|логин|почт|имя/.test(s) || t === 'email' || i.getAttribute('autocomplete') === 'username'; };
          var scopeInputs = scope === document ? inputs : [].slice.call(scope.querySelectorAll('input'));
          var loginEl = scopeInputs.find(function(i){ return isLoginish(i) && visible(i) && !i.disabled && !i.readOnly; })
            || inputs.find(function(i){ return isLoginish(i) && visible(i) && !i.disabled && !i.readOnly; });
          var isOtp = function(i){
            var s = [i.name, i.id, i.getAttribute('autocomplete'), i.getAttribute('placeholder'), i.getAttribute('aria-label')].join(' ').toLowerCase();
            return i.getAttribute('autocomplete') === 'one-time-code'
              || /otp|2fa|totp|one.?time|verification|mfa|auth.?code|security.?code|подтвержд|код/.test(s)
              || (String(i.type).toLowerCase() === 'tel' && parseInt(i.maxLength || '0', 10) > 0 && parseInt(i.maxLength, 10) <= 8); };
          var otp = inputs.find(function(i){ return isOtp(i) && visible(i) && String(i.type).toLowerCase() !== 'password'; });
          var filledLogin = false, filledPw = false;
          if (loginEl && login) { setVal(loginEl, login); filledLogin = true; }
          if (pw) { setVal(pw, password); filledPw = true; }
          if (!filledLogin && !filledPw) return { ok: true, status: 'form_not_found' };
          if (otp) return { ok: true, status: '2fa_required', filledLogin: filledLogin, filledPassword: filledPw };
          var submitted = false;
          if (submit) {
            var form = (pw && pw.form) || (loginEl && loginEl.form) || null;
            var btn = form ? form.querySelector('button[type=submit],input[type=submit],[role=button]:not([type=button])')
                           : document.querySelector('button[type=submit],input[type=submit]');
            try {
              if (form && form.requestSubmit) { form.requestSubmit(btn && form.contains(btn) ? btn : undefined); submitted = true; }
              else if (form) { form.submit(); submitted = true; }
              else if (btn && btn.click) { btn.click(); submitted = true; }
            } catch (e) { submitted = false; }
          }
          return { ok: true, status: 'filled', filledLogin: filledLogin, filledPassword: filledPw, submitted: submitted };
        }
        """;
    private async Task<JsonObject> CmdOpenAsync(JsonObject args, CancellationToken ct)
    {
        var url = (string?)args["url"];
        if (string.IsNullOrWhiteSpace(url))
            return new JsonObject { ["ok"] = false, ["error"] = "url is required" };
        var tab = (string?)args["tab"];
        if (string.Equals(tab, "new", StringComparison.OrdinalIgnoreCase))
        {
            var page = await CreateTabAsync(url, ct).ConfigureAwait(false);
            _targetId = (string?)page["id"];
            var wsUrl = (string?)page["webSocketDebuggerUrl"];
            if (wsUrl != null)
            {
                _ws?.Dispose();
                _ws = new ClientWebSocket();
                await _ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
                _wsUrl = wsUrl;
            }
            await WaitForLoadAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await NavigateAsync(url!, ct).ConfigureAwait(false);
        }
        // include_text=false — только навигация: title/url без чтения текста.
        if (args["include_text"] is JsonValue it && it.TryGetValue<bool>(out var inc) && !inc)
            return new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "embedded-chromium",
                ["title"] = (string?)await EvalAsync("document.title", ct).ConfigureAwait(false),
                ["url"] = (string?)await EvalAsync("location.href", ct).ConfigureAwait(false),
            };
        return await PageInfoAsync(ct).ConfigureAwait(false);
    }

    private async Task<JsonObject> CmdTabsAsync(CancellationToken ct)
    {
        var arr = new JsonArray();
        foreach (var t in await ListTabsAsync(ct).ConfigureAwait(false))
            if (t is JsonObject o && (string?)o["type"] == "page")
                arr.Add(new JsonObject
                {
                    ["id"] = (string?)o["id"],
                    ["url"] = (string?)o["url"],
                    ["title"] = (string?)o["title"],
                });
        return new JsonObject { ["ok"] = true, ["tabs"] = arr };
    }

    private static readonly Lazy<string> PageLinksScript = new(() =>
    {
        using var script = typeof(CdpBrowserRelayClient).Assembly.GetManifestResourceStream("Buddy.PageLinks.js")!;
        using var reader = new StreamReader(script);
        return reader.ReadToEnd();
    });

    // Зеркало view=links из расширения (та же buddyPageLinks): href_contains —
    // литеральная подстрока по полному href, offset/next_offset — по совпавшим.
    private async Task<JsonObject> PageLinksAsync(int offset, string? needle, CancellationToken ct)
    {
        var result = await EvalAsync($"(function(){{{PageLinksScript.Value}\nreturn buddyPageLinks({offset},{Js(needle ?? "")});}})()", ct).ConfigureAwait(false);
        var obj = result as JsonObject ?? new JsonObject { ["unreadable"] = true, ["reason"] = "no page result" };
        obj["ok"] = true; obj["mode"] = "embedded-chromium";
        return obj;
    }

    // Зеркало view=text: bounded-окна текста страницы, match — литеральное
    // ключевое слово; offset/next_offset — индекс вхождения (без match —
    // char-позиция одного окна).
    private async Task<JsonObject> PageTextAsync(int offset, string? match, CancellationToken ct)
    {
        var result = await EvalAsync($"(function(){{{PageLinksScript.Value}\nreturn buddyPageText({offset},{Js(match ?? "")});}})()", ct).ConfigureAwait(false);
        var obj = result as JsonObject ?? new JsonObject { ["unreadable"] = true, ["reason"] = "no page result" };
        obj["ok"] = true; obj["mode"] = "embedded-chromium";
        return obj;
    }

    /// <summary>
    /// Снимок: title/url/текст + список ссылок с ref link:N (href уходит и в ответ,
    /// и в window.__bbLinks — browser_act click по link:N устойчив к перерисовке DOM).
    /// </summary>
    private async Task<JsonObject> CmdSnapshotAsync(CancellationToken ct)
    {
        var info = await PageInfoAsync(ct).ConfigureAwait(false);
        var links = await EvalAsync(
            "(function(){var a=[].slice.call(document.querySelectorAll('a[href]')).slice(0,60);" +
            "window.__bbLinks=a.map(function(x){return x.href});" +
            "return a.map(function(x,i){return {ref:'link:'+i,text:(x.innerText||'').trim().slice(0,120),href:x.href}})})()",
            ct).ConfigureAwait(false);
        if (links is JsonArray la) info["links"] = la;
        // BB-086: inputs со значениями для LLM; value парольных полей — только
        // маска (поверх сработает и BrowserResponseScrub — двойная гарантия).
        var inputs = await EvalAsync(
            "(function(){return [].slice.call(document.querySelectorAll('input,textarea')).slice(0,60).map(function(el){" +
            "var t=String(el.type||'text').toLowerCase();var isPw=t==='password';" +
            "var searchable=el instanceof HTMLInputElement&&['text','search'].includes(t)&&!el.disabled&&!el.readOnly&&" +
            "el.getClientRects().length>0&&(!el.autocomplete||['on','off'].includes(el.autocomplete))&&" +
            "!(el.form&&el.form.querySelector('input[type=password]'))&&" +
            "(t==='search'||el.getAttribute('role')==='searchbox'||!!el.closest('[role=search]')||" +
            "/search|поиск|искать|найти/i.test([el.name,el.id,el.getAttribute('placeholder'),el.getAttribute('aria-label')].join(' ')));" +
            "return {ref:el.id?'#'+el.id:(el.name?'[name=\"'+el.name+'\"]':el.tagName.toLowerCase())," +
            "type:t,name:el.name||null,id:el.id||null," +
            "placeholder:(el.getAttribute('placeholder')||'').slice(0,120)||null," +
            "autocomplete:el.getAttribute('autocomplete')||null,search:searchable," +
            "value:isPw?(el.value?'[REDACTED_PASSWORD]':''):String(el.value||'').slice(0,300)}})})()",
            ct).ConfigureAwait(false);
        if (inputs is JsonArray ia) info["inputs"] = ia;
        return info;
    }

    private async Task<JsonObject> CmdScreenshotAsync(CancellationToken ct)
    {
        var res = await WsAsync("Page.captureScreenshot",
            new JsonObject { ["format"] = "png" }, ct).ConfigureAwait(false);
        var data = (string?)res?["data"]
            ?? throw new InvalidOperationException("captureScreenshot returned no data");
        return await BrowserCaptureReceipt.SaveAsync(Convert.FromBase64String(data), _dataDir(), ct).ConfigureAwait(false);
    }

    // Same field checks as the extension, in the DOM operation that performs the write.
    private const string SearchFieldGuard = "if(!(e instanceof HTMLInputElement)||!['text','search'].includes(e.type)||e.disabled||e.readOnly||!e.getClientRects().length||" +
        "(e.autocomplete&&!['on','off'].includes(e.autocomplete))||e.form?.querySelector('input[type=password]')||" +
        "!(e.type==='search'||e.getAttribute('role')==='searchbox'||e.closest('[role=search]')||/search|поиск|искать|найти/i.test([e.name,e.id,e.placeholder,e.getAttribute('aria-label')].join(' '))))return 'notsearch';";

    private async Task<JsonObject> CmdActAsync(JsonObject args, CancellationToken ct, bool searchOnly = false)
    {
        var action = searchOnly ? "type" : ((string?)args["action"] ?? "").Trim().ToLowerInvariant();
        var selector = (string?)args["selector"];
        switch (action)
        {
            case "navigate":
            {
                var url = (string?)args["url"];
                if (string.IsNullOrWhiteSpace(url))
                    return new JsonObject { ["ok"] = false, ["error"] = "url is required for navigate" };
                await NavigateAsync(url!, ct).ConfigureAwait(false);
                break;
            }
            case "back":
            {
                await EvalAsync("history.back(), 'ok'", ct).ConfigureAwait(false);
                await WaitForLoadAsync(ct).ConfigureAwait(false);
                break;
            }
            case "activate":
            case "switch_tab":
            {
                var tab = (string?)args["tab"];
                if (string.IsNullOrWhiteSpace(tab))
                    return new JsonObject { ["ok"] = false, ["error"] = "tab id is required for activate" };
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    var endpoint = $"http://127.0.0.1:{_port}/json/activate/" + Uri.EscapeDataString(tab);
                    using var resp = await http.PutAsync(endpoint, content: null, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        using (await http.GetAsync(endpoint, ct).ConfigureAwait(false)) { }
                }
                catch { }
                // Перецепляем сессию на выбранную вкладку — как после close/open(new).
                JsonObject? page = null;
                foreach (var t in await ListTabsAsync(ct).ConfigureAwait(false))
                    if (t is JsonObject o && (string?)o["type"] == "page" &&
                        (string?)o["id"] == tab) { page = o; break; }
                var ws = (string?)page?["webSocketDebuggerUrl"];
                if (page == null || ws == null)
                    return new JsonObject { ["ok"] = false, ["error"] = "tab not found: " + tab };
                _targetId = (string?)page["id"];
                _ws?.Dispose();
                _ws = new ClientWebSocket();
                await _ws.ConnectAsync(new Uri(ws), ct).ConfigureAwait(false);
                _wsUrl = ws;
                break;
            }
            case "click":
            {
                if (string.IsNullOrWhiteSpace(selector))
                {
                    // Клик по видимому тексту — без CSS-селектора.
                    var text = (string?)args["text"];
                    if (string.IsNullOrWhiteSpace(text))
                        return new JsonObject { ["ok"] = false, ["error"] = "selector or text is required for click" };
                    var r0 = (string?)await EvalAsync(
                        "(function(){var t=" + Js(text) + ".toLowerCase();" +
                        "var els=document.querySelectorAll('a,button,[role=button],[role=link],input[type=button],input[type=submit],li,span,div');" +
                        "for(var i=0;i<els.length;i++){var x=els[i];var v=((x.innerText||'')+' '+(x.getAttribute&&x.getAttribute('aria-label')||'')).trim().toLowerCase();" +
                        "if(v&&v.indexOf(t)>=0&&v.length<t.length+80){x.scrollIntoView({block:'center'});x.click();return 'ok'}}return 'notfound'})()",
                        ct).ConfigureAwait(false);
                    if (r0 == "notfound")
                        return new JsonObject { ["ok"] = false, ["error"] = "no element with text: " + text };
                    await WaitForLoadAsync(ct).ConfigureAwait(false);
                    break;
                }
                if (selector.StartsWith("link:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(selector[5..], out var idx))
                {
                    // ref из snapshot: уходим по сохранённому href — не зависит от DOM-подписки.
                    var href = (string?)await EvalAsync(
                        "(window.__bbLinks||[])[" + idx + "] || null", ct).ConfigureAwait(false);
                    if (href == null)
                        return new JsonObject { ["ok"] = false, ["error"] = "unknown link ref (take browser_snapshot first)" };
                    await NavigateAsync(href, ct).ConfigureAwait(false);
                }
                else
                {
                    var r = (string?)await EvalAsync(
                        "(function(){var e=document.querySelector(" + Js(selector!) + ");" +
                        "if(!e)return 'notfound';e.scrollIntoView({block:'center'});e.click();return 'ok'})()",
                        ct).ConfigureAwait(false);
                    if (r == "notfound")
                        return new JsonObject { ["ok"] = false, ["error"] = "element not found: " + selector };
                    await WaitForLoadAsync(ct).ConfigureAwait(false);
                }
                break;
            }
            case "type":
            {
                var text = (string?)args["text"] ?? "";
                if (string.IsNullOrWhiteSpace(selector))
                    return new JsonObject { ["ok"] = false, ["error"] = "selector is required for type" };
                var r = (string?)await EvalAsync(
                    "(function(){var e=document.querySelector(" + Js(selector!) + ");" +
                    "if(!e)return 'notfound';" + (searchOnly ? SearchFieldGuard : "") + "e.focus();e.value=" + Js(text) + ";" +
                    "e.dispatchEvent(new Event('input',{bubbles:true}));" +
                    "e.dispatchEvent(new Event('change',{bubbles:true}));return 'ok'})()",
                    ct).ConfigureAwait(false);
                if (r == "notfound")
                    return new JsonObject { ["ok"] = false, ["error"] = "element not found: " + selector };
                if (r != "ok") return new JsonObject { ["ok"] = false, ["error"] = "Select a visible search field from browser_snapshot. Other fields require approval." };
                break;
            }
            case "scroll":
            {
                var dir = ((string?)args["direction"] ?? "down").Trim().ToLowerInvariant();
                var amount = (int?)args["amount"] ?? 600;
                var (dx, dy) = dir switch
                {
                    "up" => (0, -amount),
                    "left" => (-amount, 0),
                    "right" => (amount, 0),
                    _ => (0, amount),
                };
                await EvalAsync("window.scrollBy(" + dx + "," + dy + "), 'ok'", ct).ConfigureAwait(false);
                return new JsonObject { ["ok"] = true };
            }
            case "submit":
            {
                // Enter на элементе обходит валидацию формы (без require-событий
                // requestSubmit не сработал бы) — путь по умолчанию; requestSubmit
                // — только если у селектора есть явный submit-button/форма.
                var r = (string?)await EvalAsync(
                    "(function(){var e=" + (selector != null
                        ? "document.querySelector(" + Js(selector) + ")"
                        : "document.activeElement") + ";" +
                    "if(!e)return 'notfound';" +
                    "e.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',keyCode:13,which:13,bubbles:true}));" +
                    "var f=e.form||(e.tagName==='FORM'?e:null);" +
                    "if(f){if(f.requestSubmit)f.requestSubmit();else f.submit();}" +
                    "return 'ok'})()",
                    ct).ConfigureAwait(false);
                if (r == "notfound")
                    return new JsonObject { ["ok"] = false, ["error"] = "element not found: " + (selector ?? "<active>") };
                await WaitForLoadAsync(ct).ConfigureAwait(false);
                break;
            }
            default:
                return new JsonObject { ["ok"] = false, ["error"] = "unknown action: " + action };
        }
        return await PageInfoAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Закрыть вкладку: по tab=id — HTTP /json/close (PUT, Chrome 111+;
    /// GET для старых), текущую — Page.close. Затем перецепляемся к живой вкладке.</summary>
    private async Task<JsonObject> CmdCloseAsync(JsonObject args, CancellationToken ct)
    {
        var tab = (string?)args["tab"];
        if (!string.IsNullOrWhiteSpace(tab) && !string.Equals(tab, _targetId, StringComparison.Ordinal))
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var endpoint = $"http://127.0.0.1:{_port}/json/close/" + Uri.EscapeDataString(tab);
                using var resp = await http.PutAsync(endpoint, content: null, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    using (await http.GetAsync(endpoint, ct).ConfigureAwait(false)) { }
            }
            catch { /* вкладка могла быть уже закрыта */ }
        }
        else
        {
            try { await WsAsync("Page.close", null, ct).ConfigureAwait(false); } catch { }
        }
        // Сессия живёт на живой page-цели: перецепляемся к первой оставшейся.
        try
        {
            var tabs = await ListTabsAsync(ct).ConfigureAwait(false);
            JsonObject? page = null;
            foreach (var t in tabs)
                if (t is JsonObject o && (string?)o["type"] == "page" && (string?)o["id"] != _targetId) { page = o; break; }
            if (page != null)
            {
                _targetId = (string?)page["id"];
                var ws = (string?)page["webSocketDebuggerUrl"];
                if (ws != null)
                {
                    _ws?.Dispose();
                    _ws = new ClientWebSocket();
                    await _ws.ConnectAsync(new Uri(ws), ct).ConfigureAwait(false);
                    _wsUrl = ws;
                }
            }
        }
        catch { /* вкладок больше нет / браузер ушёл — close всё равно выполнен */ }
        return new JsonObject { ["ok"] = true };
    }
}


/// <summary>
/// Композитный клиент browser_*: приоритет — Browser Relay (пользовательский
/// Chrome с его сессиями), при недоступности релея — встроенный Chromium
/// (CdpBrowserRelayClient). Не падает, когда ни того ни другого: честная причина
/// через IBrowserRelayDiagnostics. Доступность релея кэшируется на 30с (провал
/// не кэшируется — релей может появиться в любой момент).
/// </summary>
public sealed class FallbackBrowserRelayClient : IBrowserRelayClient, IBrowserRelayDiagnostics, IDisposable
{
    private static readonly TimeSpan RelayCacheTtl = TimeSpan.FromSeconds(30);

    private readonly IBrowserRelayClient _primary;
    private readonly IBrowserRelayClient _embedded;
    private readonly string _primaryRu;
    private readonly string _primaryEn;
    private bool _relayReachable;
    private DateTime _relayCheckedUtc = DateTime.MinValue;

    /// <param name="primaryName">Отображаемое имя primary-бэкенда для причины
    /// недоступности (по умолчанию — env-релей BUDDY_BROWSER_RELAY).</param>
    public FallbackBrowserRelayClient(IBrowserRelayClient primary, IBrowserRelayClient embedded,
        string? primaryName = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _embedded = embedded ?? throw new ArgumentNullException(nameof(embedded));
        var parts = (primaryName ?? "Browser Relay (env BUDDY_BROWSER_RELAY)").Split('|');
        _primaryRu = parts[0];
        _primaryEn = parts.Length > 1 ? parts[1] : parts[0];
    }

    public string? LastUnavailableReason { get; private set; }

    /// <summary>Passively observes the launched root, even if a different relay now serves requests.</summary>
    public WindowsProcessResourceSample? SampleOwnedBrowserRoot() => _embedded switch
    {
        CdpBrowserRelayClient own => own.SampleOwnedBrowserRoot(),
        FallbackBrowserRelayClient nested => nested.SampleOwnedBrowserRoot(),
        _ => null
    };

    /// <summary>Текущий бэкенд исполнения: true — внешний релей, false — встроенный браузер.</summary>
    internal bool UsingEmbedded => !_relayReachable;

    private async Task<bool> RelayUsableAsync(CancellationToken ct)
    {
        if (_relayReachable && DateTime.UtcNow - _relayCheckedUtc < RelayCacheTtl)
            return true;
        var ok = false;
        try { ok = await _primary.IsAvailableAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { /* dead relay — путь фолбэка */ }
        _relayCheckedUtc = DateTime.UtcNow;
        _relayReachable = ok;
        return ok;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        if (await RelayUsableAsync(ct).ConfigureAwait(false))
        {
            LastUnavailableReason = null;
            return true;
        }
        var embedded = false;
        try { embedded = await _embedded.IsAvailableAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { /* нет и фолбэка */ }
        if (embedded)
        {
            LastUnavailableReason = null;
            return true;
        }
        var hint = (_embedded as IBrowserRelayDiagnostics)?.LastUnavailableReason
            ?? UiText.Tr(
                "нет локального Edge/Chrome для встроенного браузерного режима",
                "no local Edge/Chrome found for the embedded browser fallback");
        LastUnavailableReason = UiText.Tr(
            $"{_primaryRu} недоступен и {hint}",
            $"{_primaryEn} is not reachable and {hint}");
        return false;
    }

    /// <summary>Проброс подсказки про расширение от вложенного бэкенда (extension
    /// host или внутренний composite) — только когда сейчас работает embedded.</summary>
    public string? ExtensionHint => UsingEmbedded
        ? (_primary as IBrowserRelayDiagnostics)?.ExtensionHint
            ?? (_embedded as IBrowserRelayDiagnostics)?.ExtensionHint
        : null;

    /// <summary>Проброс live-статуса расширения от вложенного extension-звена
    /// (если primary — composite, достаётся из его extension-хоста).</summary>
    public bool ExtensionConnected
        => (_primary as IBrowserRelayDiagnostics)?.ExtensionConnected
            ?? (_embedded as IBrowserRelayDiagnostics)?.ExtensionConnected
            ?? false;
    // Personal profile operations never fail over to a fresh managed CDP session.
    internal IBrowserRelayClient? PersonalRelay => _primary is BrowserExtensionRelayHost ? _primary :
        (_primary as FallbackBrowserRelayClient)?.PersonalRelay ?? (_embedded as FallbackBrowserRelayClient)?.PersonalRelay;


    // После первой выполненной embedded-команды у встроенного браузера есть
    // tab-сессия (currentTabId/_targetId). Если первым успехом стал embedded,
    // таб-команды НЕ переводим на внезапно подключившийся релей: у него свой
    // браузер и свой контекст — скачок теряет «текущую вкладку» и ловит
    // chrome:// активную вкладку (owner bug: «tool стал недоступен»).
    private bool _embeddedHasSession;

    public async Task<JsonObject?> SendAsync(string command, JsonObject args, CancellationToken ct)
    {
        var usePrimary = await RelayUsableAsync(ct).ConfigureAwait(false)
            && !(_embeddedHasSession && IsTabfulCommand(command));
        var client = usePrimary ? _primary : _embedded;
        var res = await client.SendAsync(command, args, ct).ConfigureAwait(false);
        if (!usePrimary && IsTabfulCommand(command) && res?["ok"]?.GetValue<bool>() == true)
            _embeddedHasSession = true;
        return res;
    }

    private static bool IsTabfulCommand(string command) => command switch
    {
        "open" or "act" or "snapshot" or "screenshot" or "tabs" or "close" or "vault_fill" => true,
        _ => false,
    };
    public void Dispose()
    {
        try { (_embedded as IDisposable)?.Dispose(); } catch { }
        try { (_primary as IDisposable)?.Dispose(); } catch { }
    }
}
