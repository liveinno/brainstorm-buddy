using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Core.Images;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Загрузка файла-изображения из корней в vision-контекст главного LLM —
/// тот же payload, что и у Ctrl+V (ChatImageCodec: EXIF-ориентация, даунскейл
/// до SendMaxSide/SendMaxPixels, ≤8 МиБ). Модель получает файл как картинку,
/// а не как OCR-текст (для текста в картинке — file.read/doc.read).
/// </summary>
public sealed class FileViewImageTool : FileToolBase
{
    private readonly IBuddyVisionLoader? _vision;
    private readonly IImageFileOcr? _imageOcr;

    public FileViewImageTool(FileRootsGuard roots, IBuddyFileShell shell,
        IBuddyVisionLoader? vision, IImageFileOcr? imageOcr = null) : base(
        roots, shell, "file.view_image", "file_view_image",
        "Load an image file (PNG/JPEG/WEBP/GIF/BMP) inside configured file roots " +
        "into the model's vision context so it can SEE the picture. The image is " +
        "auto-downscaled to vision limits. Use this (not file.read) when the user " +
        "asks to look at an image or describe what it shows. If the model cannot " +
        "accept images, the tool returns OCR text instead.",
        BuddyToolRisk.Low,
        Schema(new JsonObject { ["path"] = Prop("string", "Image file path inside allowed roots.") }, "path"))
    {
        _vision = vision;
        _imageOcr = imageOcr;
    }

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(
            !Roots.HasRoots &&
            SpaceToolPolicy.NormalizeWorkspacePath(context?.SpaceWorkspacePath) == null &&
            context?.FileConsentHandler == null
                ? BuddyToolAvailability.Unavailable("file roots are not configured")
                : _vision == null && _imageOcr == null
                    ? BuddyToolAvailability.Unavailable("vision loader is not configured")
                    : BuddyToolAvailability.Ok);

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var res = await FileAccessConsent.TryResolveAsync(Roots, context,
            GetString(arguments, "path"), BuddyFileConsentOperation.Read,
            Descriptor.StableId, ct).ConfigureAwait(false);
        if (!res.Ok)
            return SafetyDenied("path-outside-roots", res.DenyReason);
        var path = res.Path;
        if (!File.Exists(path))
            return Fail("file-not-found", "File does not exist: " + path);
        if (!FileDocumentTextReader.IsImagePath(path))
            return InvalidArgs("not an image file (png/jpg/jpeg/webp/gif/bmp/ico)");

        // Модель без vision (протокол не openai-chat или явный отказ API на
        // картинки): честный фолбэк — распознанный текст, а не сломанный запрос.
        if (_vision == null || !_vision.SupportsVision)
            return await OcrFallbackAsync(path, ct).ConfigureAwait(false);

        BuddyVisionImage img;
        try
        {
            img = await _vision.LoadAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-read-failed", ex.Message);
        }

        if (img.Bytes == null)
            return Fail("image-load-failed",
                img.Error ?? "Не удалось подготовить изображение для vision");
        var name = Path.GetFileName(path);
        var payload = new ChatImagePayload($"file:{path}", img.Mime ?? "image/png",
            img.Bytes, img.Width, img.Height);
        return BuddyToolResult.Success(new JsonObject
        {
            ["path"] = path,
            ["name"] = name,
            ["attached"] = true,
            ["mime"] = payload.Mime,
            ["width"] = payload.Width,
            ["height"] = payload.Height,
            ["bytes"] = payload.Bytes.LongLength,
            ["downscaled"] = img.Downscaled,
        }, [payload]);
    }

    /// <summary>Модель не принимает картинки → отдаём текст, распознанный тем же
    /// движком, что и file.read для изображений (Tesseract rus+eng).</summary>
    private async Task<BuddyToolResult> OcrFallbackAsync(string path, CancellationToken ct)
    {
        if (_imageOcr == null)
            return UnavailableResult(
                "model does not accept images and OCR is not configured");
        ImageOcrOutcome outcome;
        try
        {
            outcome = await _imageOcr.RecognizeAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("file-read-failed", ex.Message);
        }
        if (outcome.EngineUnavailable)
            return Fail("ocr-unavailable",
                outcome.Error ?? "Движок OCR недоступен (tessdata/WinRT)");
        if (outcome.Error != null)
            return Fail("ocr-failed", outcome.Error);
        if (string.IsNullOrWhiteSpace(outcome.Text))
            return Fail("ocr-empty",
                "Модель не принимает изображения, а текст на картинке не распознан");
        return BuddyToolResult.Success(new JsonObject
        {
            ["path"] = path,
            ["name"] = Path.GetFileName(path),
            ["attached"] = false,
            ["vision_fallback"] = "ocr-text",
            ["text"] = outcome.Text,
        });
    }
}
