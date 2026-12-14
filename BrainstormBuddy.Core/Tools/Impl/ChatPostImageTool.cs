using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>Posts one image (or a laid-out batch via `items`) into the
/// originating Buddy chat, not to a remote recipient.</summary>
public sealed class ChatPostImageTool : BuddyToolBase
{
    private const int MaxImageBytes = 24_000_000;
    private const int MaxBatchBytes = 64_000_000;
    private const int MaxItems = 10;
    private const int MaxCandidates = 20;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(20);

    private readonly FileRootsGuard _roots;
    private readonly Func<byte[], string, string, BuddyToolContext, CancellationToken, Task<bool>> _post;
    /// <summary>Групповой пост одним пузырём (layout). null → последовательный
    /// одиночный пост каждой картинки через <see cref="_post"/>.</summary>
    private readonly Func<IReadOnlyList<(byte[] Bytes, string Name, string Caption)>, string, BuddyToolContext, CancellationToken, Task<bool>>? _postBatch;
    private readonly Func<CancellationToken, Task<HttpClient>>? _http;

    public ChatPostImageTool(FileRootsGuard roots,
        Func<byte[], string, string, BuddyToolContext, CancellationToken, Task<bool>> post,
        Func<IReadOnlyList<(byte[] Bytes, string Name, string Caption)>, string, BuddyToolContext, CancellationToken, Task<bool>>? postBatch = null,
        Func<CancellationToken, Task<HttpClient>>? http = null)
        : base("chat.post_image", "chat_post_image",
            "Show images in the current Buddy chat, not Telegram. Match the requested count; if the user asks for a photo, show one. For progressive delivery, pass one source and caption per post. For one web gallery, pass items, target_count and layout; include spare image URLs so inaccessible sources do not spoil the group. Use image_url from web_search(kind=images) directly, without saving files first.",
            BuddyToolGroup.LocalFiles, BuddyToolRisk.Medium, Schema(new JsonObject {
                ["capture_id"] = Prop("string", "ID returned by browser_screenshot in this task"),
                ["file_path"] = Prop("string", "Image file in the workspace or an allowed folder"),
                ["url"] = Prop("string", "Public http/https image URL (e.g. an image_url from web_search kind=images)"),
                ["items"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = MaxCandidates,
                    ["items"] = Schema(new JsonObject {
                        ["url"] = Prop("string", "Direct public image URL"),
                        ["file_path"] = Prop("string", "Image in an allowed folder"),
                        ["capture_id"] = Prop("string", "Browser screenshot ID from this task"),
                        ["caption"] = Prop("string", "Caption for this image") }),
                    ["description"] = "Set one source per item. Omit top-level url, file_path, capture_id and caption. Without target_count, all items must load." },
                ["target_count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxItems,
                    ["description"] = "Number to publish from ordered web URL candidates. With this field, use only url items and include spare candidates. Posts nothing if too few distinct images load." },
                ["layout"] = Prop("string", "Batch layout for items.", "vertical", "horizontal", "grid"),
                ["caption"] = Prop("string", "Caption shown below the image") }))
    {
        _roots = roots;
        _post = post;
        _postBatch = postBatch;
        _http = http;
    }

    private sealed record Source(byte[] Bytes, string Name, string Caption);

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement args, BuddyToolContext context, CancellationToken ct)
    {
        var caption = GetString(args, "caption")?.Trim();
        var id = GetString(args, "capture_id"); var raw = GetString(args, "file_path");
        var urlArg = GetString(args, "url")?.Trim();
        if (context.IsCurrentChat?.Invoke() != true && string.IsNullOrEmpty(context.MeetingKey))
            return Fail("chat-not-current", "The original chat is no longer open.");

        var hasTarget = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("target_count", out _);
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("items", out var itemsEl))
        {
            if (itemsEl.ValueKind != JsonValueKind.Array)
                return InvalidArgs("items must be an array.");
            if (caption != null || id != null || raw != null || urlArg != null)
                return InvalidArgs("items is mutually exclusive with capture_id, file_path, url and caption.");
            var itemCount = itemsEl.GetArrayLength();
            var maxCandidates = hasTarget ? MaxCandidates : MaxItems;
            var target = hasTarget ? GetInt(args, "target_count") : itemCount;
            if (itemCount < 1 || itemCount > maxCandidates || target is null or < 1 or > MaxItems || target > itemCount)
                return InvalidArgs($"Provide 1–{maxCandidates} items and a target_count no greater than {MaxItems} or the item count.");
            if (hasTarget && _postBatch == null)
                return UnavailableResult("Grouped image posting is unavailable in this chat.");
            var layout = GetString(args, "layout")?.Trim() ?? "vertical";
            if (layout is not ("vertical" or "horizontal" or "grid"))
                return InvalidArgs("layout must be vertical, horizontal or grid.");
            var sources = new List<Source>(target.Value);
            var remainingBytes = MaxBatchBytes;
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !HasOneSource(item))
                    return InvalidArgs("Each item needs exactly one of url, file_path or capture_id.");
                if (hasTarget && GetString(item, "url") == null)
                    return InvalidArgs("target_count accepts only public image URLs.");
                var ic = GetString(item, "caption")?.Trim() ?? "";
                if (ic.Length > 4000)
                    return InvalidArgs("Each caption is 0–4000 characters.");
            }
            using var batch = hasTarget ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            batch?.CancelAfter(DownloadTimeout);
            var seenUrls = hasTarget ? new HashSet<string>(StringComparer.Ordinal) : null;
            var seenContent = hasTarget ? new HashSet<string>(StringComparer.Ordinal) : null;
            var failures = hasTarget ? new List<string>() : null;
            var index = 0;
            foreach (var item in itemsEl.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (sources.Count == target || remainingBytes == 0) break;
                index++;
                if (seenUrls != null && !seenUrls.Add(GetString(item, "url")!.Trim())) continue;
                (Source? Value, BuddyToolResult? Error) one;
                try
                {
                    one = await ResolveAsync(item, GetString(item, "caption")?.Trim() ?? "", context,
                        batch?.Token ?? ct, Math.Min(remainingBytes, MaxImageBytes)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (batch?.IsCancellationRequested == true && !ct.IsCancellationRequested)
                {
                    failures!.Add("download time limit reached");
                    break;
                }
                if (one.Error is { } error)
                {
                    if (failures == null)
                        return error with { UserMessage = $"Image {index} of {itemCount}: {error.UserMessage} Nothing was posted." };
                    failures.Add($"{index}: {error.ErrorCode}");
                    continue;
                }
                var source = one.Value!;
                if (seenContent != null && !seenContent.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source.Bytes))))
                    continue;
                sources.Add(source);
                remainingBytes -= source.Bytes.Length;
            }
            if (sources.Count != target)
            {
                var detail = failures is { Count: > 0 } ? $" ({string.Join(", ", failures)})" : "";
                return Fail("insufficient-images", $"Loaded {sources.Count} of {target} requested images{detail}. Nothing was posted. Use other direct image URLs.");
            }
            ct.ThrowIfCancellationRequested();
            if (_postBatch != null)
                return await _postBatch(sources.Select(s => (s.Bytes, s.Name, s.Caption)).ToList(),
                        layout, context, ct).ConfigureAwait(false)
                    ? BuddyToolResult.Success(new JsonObject { ["status"] = "posted", ["posted"] = sources.Count, ["layout"] = layout })
                    : Fail("image-not-posted", "The chat changed or the image could not be opened. Nothing was posted.");
            foreach (var s in sources)
            {
                ct.ThrowIfCancellationRequested();
                if (!await _post(s.Bytes, s.Name, s.Caption, context, ct).ConfigureAwait(false))
                    return Fail("image-not-posted", "The chat changed or the image could not be opened. Nothing was posted.");
            }
            return BuddyToolResult.Success(new JsonObject { ["status"] = "posted", ["posted"] = sources.Count });
        }

        if (hasTarget) return InvalidArgs("target_count requires items.");
        if (string.IsNullOrEmpty(caption) || caption.Length > 4000)
            return InvalidArgs("Provide a caption (1–4000 characters) and exactly one image source.");
        if (!HasOneSource(args))
            return InvalidArgs("Provide exactly one image source: capture_id, file_path or url.");
        var single = await ResolveAsync(args, caption, context, ct).ConfigureAwait(false);
        if (single.Error != null) return single.Error;
        var s2 = single.Value!;
        return await _post(s2.Bytes, s2.Name, s2.Caption, context, ct).ConfigureAwait(false)
            ? BuddyToolResult.Success(new JsonObject { ["status"] = "posted" })
            : Fail("image-not-posted", "The chat changed or the image could not be opened. Nothing was posted.");
    }

    private static bool HasOneSource(JsonElement args) =>
        (GetString(args, "url") == null ? 0 : 1) +
        (GetString(args, "file_path") == null ? 0 : 1) +
        (GetString(args, "capture_id") == null ? 0 : 1) == 1;

    /// <summary>Один источник → (bytes, name): capture_id | file_path | url.
    /// url — безопасен и при взведённом taint: скачивание только читает картинку
    /// и показывает её в локальном чате (никакого shell/записи файлов).</summary>
    private async Task<(Source? Value, BuddyToolResult? Error)> ResolveAsync(
        JsonElement args, string caption, BuddyToolContext context, CancellationToken ct, int maxBytes = MaxImageBytes)
    {
        var id = GetString(args, "capture_id"); var raw = GetString(args, "file_path");
        var urlArg = GetString(args, "url")?.Trim();
        var sizeError = $"Choose a smaller image. Remaining per-image budget: {maxBytes} bytes.";
        if (maxBytes <= 0) return (null, InvalidArgs(sizeError));
        if (urlArg != null)
        {
            if (!Uri.TryCreate(urlArg, UriKind.Absolute, out var uri) || !uri.IsAbsoluteUri)
                return (null, InvalidArgs("url is not a valid absolute URI."));
            try
            {
                var http = _http != null
                    ? await _http(ct).ConfigureAwait(false)
                    : new HttpClient(new SocketsHttpHandler
                    {
                        AllowAutoRedirect = false,
                        AutomaticDecompression = System.Net.DecompressionMethods.All,
                        UseCookies = false,
                        UseProxy = false,
                        ConnectCallback = ConnectPublicImageAsync,
                    }) { Timeout = DownloadTimeout };
                using var owned = _http == null ? http : null;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(DownloadTimeout);
                for (var redirects = 0; ; redirects++)
                {
                    var deny = await WebFetchGuard.CheckAsync(uri, linked.Token).ConfigureAwait(false);
                    if (deny != null) return (null, SafetyDenied("ssrf-blocked", deny));
                    using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                        .ConfigureAwait(false);
                    if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
                    {
                        if (redirects >= WebFetchGuard.MaxRedirects || !Uri.TryCreate(uri, location, out var next) ||
                            !WebFetchGuard.SameOrigin(uri, next))
                            return (null, SafetyDenied("image-redirect-blocked", "The image redirect left the original origin or exceeded the redirect limit."));
                        uri = next;
                        continue;
                    }
                    if (!resp.IsSuccessStatusCode)
                        return (null, Fail("image-fetch-failed", $"The image URL returned HTTP {(int)resp.StatusCode}."));
                    if (resp.Content.Headers.ContentLength > maxBytes)
                        return (null, InvalidArgs(sizeError));
                    await using var body = await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
                    using var output = new MemoryStream();
                    var buffer = new byte[64 * 1024];
                    while (true)
                    {
                        var read = await body.ReadAsync(buffer.AsMemory(), linked.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        if (output.Length + read > maxBytes)
                            return (null, InvalidArgs(sizeError));
                        output.Write(buffer, 0, read);
                    }
                    if (output.Length == 0) return (null, InvalidArgs("The image response was empty."));
                    var bytes = output.ToArray();
                    var name = Path.GetFileName(uri.LocalPath);
                    if (name.Length == 0) name = "image";
                    if (!LooksLikeImage(bytes))
                        return (null, InvalidArgs("The URL did not return a supported image (PNG, JPEG, GIF, WebP or BMP)."));
                    return (new Source(bytes, name, caption), null);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                return (null, Fail("image-fetch-timeout", "The image download timed out."));
            }
            catch (HttpRequestException ex)
            {
                return (null, Fail("image-fetch-failed", ex.Message));
            }
        }
        var receipt = context.TurnState?.ResolveCapture(args);
        if (receipt != null)
            return receipt.Png.Length > maxBytes ? (null, InvalidArgs(sizeError)) :
                (new Source(receipt.Png, Path.GetFileName(receipt.Path), caption), null);
        if (id != null)
            return (null, InvalidArgs("Capture expired or unknown. Take a new browser screenshot."));
        if (context.HasUntrustedInputInTurn)
            return (null, SafetyDenied("capture-required", "After reading a page, use the capture_id returned by browser_screenshot instead of guessing a path."));
        var access = await FileAccessConsent.TryResolveAsync(_roots, context, raw, BuddyFileConsentOperation.Read, Descriptor.StableId, ct).ConfigureAwait(false);
        if (!access.Ok || !access.StillAllowed(_roots, context)) return (null, SafetyDenied("path-outside-roots", access.DenyReason, FileRootsSettingsTarget));
        var name2 = Path.GetFileName(access.Path);
        if (Path.GetExtension(name2).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif"))
            return (null, InvalidArgs("Unsupported image format."));
        await using var stream = File.OpenRead(access.Path);
        if (stream.Length < 1 || stream.Length > maxBytes) return (null, InvalidArgs(sizeError));
        var bytes2 = new byte[(int)stream.Length]; await stream.ReadExactlyAsync(bytes2, ct).ConfigureAwait(false);
        return (new Source(bytes2, name2, caption), null);
    }

    private static async ValueTask<Stream> ConnectPublicImageAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await System.Net.Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(WebFetchGuard.IsBlockedAddress))
            throw new HttpRequestException("Image host has no permitted public address.");
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Магические байты известных форматов — локальная проверка до поста;
    /// декод-проверку завершает пост-делегат (ChatImageCodec.TryDecode в app).</summary>
    private static bool LooksLikeImage(byte[] b)
    {
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return true; // PNG
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return true;                // JPEG
        if (b.Length >= 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F') return true; // GIF
        if (b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P') return true; // WebP
        if (b.Length >= 2 && b[0] == (byte)'B' && b[1] == (byte)'M') return true;                      // BMP
        return false;
    }
}
