using BrainstormBuddy.Core.Attachments;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Чтение файла из корней как документа для file.read/doc.read (BB-079):
/// классификация (сигнатура + расширение) → <see cref="DocumentExtractor"/> →
/// для PDF полный режим: текстовый слой, а страницы без него — локальный OCR
/// (<see cref="IPdfPageOcr"/>, WinRT → Tesseract rus+eng), лимит страниц и общий
/// таймаут. Файл-изображение → <see cref="IImageFileOcr"/> (тот же движок).
/// Результат — <see cref="BuddyDocumentContent"/> как у вложений чата:
/// «Стр. N (OCR)»-якоря и предупреждения доезжают в warnings.
/// </summary>
public sealed class FileDocumentTextReader : IFileTextReader
{
    private const int TextMaxChars = 60_000;

    /// <summary>Общий бюджет чтения: OCR 40 страниц PDF укладывается в него.</summary>
    private static readonly TimeSpan DocumentTimeout = TimeSpan.FromSeconds(150);

    /// <summary>Бюджет OCR одного файла-изображения.</summary>
    private static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".xlsx", ".pptx", ".txt", ".md", ".markdown",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico", ".jfif",
    };

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown",
    };

    private readonly IPdfPageOcr? _pdfOcr;
    private readonly IImageFileOcr? _imageOcr;

    public FileDocumentTextReader(IPdfPageOcr? pdfOcr = null, IImageFileOcr? imageOcr = null)
    {
        _pdfOcr = pdfOcr;
        _imageOcr = imageOcr;
    }

    /// <summary>Расширение обрабатывается документным пайплайном (не сырой текст).</summary>
    public static bool IsDocumentPath(string path) =>
        DocumentExtensions.Contains(Path.GetExtension(path));

    /// <summary>Расширение — файл-изображение для OCR/vision.</summary>
    public static bool IsImagePath(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>Расширение читается как обычный текст (без документного пайплайна).</summary>
    public static bool IsPlainTextPath(string path) =>
        PlainTextExtensions.Contains(Path.GetExtension(path));

    public async Task<BuddyFileReadResult> ReadAsync(string resolvedPath, CancellationToken ct)
    {
        var name = Path.GetFileName(resolvedPath);
        if (IsImagePath(resolvedPath))
            return await ReadImageAsync(resolvedPath, name, ct).ConfigureAwait(false);
        if (!IsDocumentPath(resolvedPath))
            return new BuddyFileReadResult(null, "file-rejected",
                "Формат файла не поддерживается (PDF, DOCX, XLSX, PPTX, TXT, MD)");
        return await ReadDocumentAsync(resolvedPath, name, ct).ConfigureAwait(false);
    }

    private async Task<BuddyFileReadResult> ReadDocumentAsync(
        string path, string name, CancellationToken ct)
    {
        DocumentKind kind;
        try
        {
            kind = Classifier.Classify(path);
        }
        catch (AttachmentRejectedException ex)
        {
            return new BuddyFileReadResult(null, "file-rejected", ex.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DocumentTimeout);
        ExtractedDocument doc;
        try
        {
            doc = await new DocumentExtractor().ExtractAsync(path, kind, name, _pdfOcr,
                timeoutCts.Token,
                // Полный режим: текст + OCR страниц без слоя, лимит OCR 40 стр.
                pdfOptions: new PdfReadOptions(PdfReadMode.Full, OcrMaxPages: 40))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BuddyFileReadResult(null, "doc-timeout",
                "Не удалось прочитать документ за 150 секунд — большой или сложный файл");
        }
        catch (EncodingAmbiguousException ex)
        {
            return new BuddyFileReadResult(null, "file-rejected", ex.Message);
        }
        catch (AttachmentRejectedException ex)
        {
            return new BuddyFileReadResult(null, "file-rejected", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BuddyFileReadResult(null, "file-read-failed", ex.Message);
        }

        var text = string.Join("\n", doc.Segments.Select(s => s.Text));
        var truncated = text.Length > TextMaxChars;
        if (truncated) text = text[..TextMaxChars];
        var warnings = doc.Warnings is { Count: > 0 }
            ? string.Join("\n", doc.Warnings)
            : null;
        var content = new BuddyDocumentContent(path, name, text, path, truncated, warnings);
        return new BuddyFileReadResult(content, null, null);
    }

    private async Task<BuddyFileReadResult> ReadImageAsync(
        string path, string name, CancellationToken ct)
    {
        if (_imageOcr == null)
            return new BuddyFileReadResult(null, "unavailable",
                "OCR изображений недоступен в этой среде");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ImageTimeout);
        ImageOcrOutcome outcome;
        try
        {
            outcome = await _imageOcr.RecognizeAsync(path, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BuddyFileReadResult(null, "ocr-timeout",
                "OCR изображения не завершился за 30 секунд");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BuddyFileReadResult(null, "file-read-failed", ex.Message);
        }

        if (outcome.EngineUnavailable)
            return new BuddyFileReadResult(null, "ocr-unavailable",
                outcome.Error ?? "Движок OCR недоступен (tessdata/WinRT)");
        if (outcome.Error != null)
            return new BuddyFileReadResult(null, "ocr-failed", outcome.Error);
        var text = outcome.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
            return new BuddyFileReadResult(null, "ocr-empty",
                "Текст на изображении не распознан — попроси модель посмотреть файл " +
                "через file_view_image");
        var truncated = text.Length > TextMaxChars;
        var content = new BuddyDocumentContent(path, name,
            truncated ? text[..TextMaxChars] : text, path, truncated, null);
        return new BuddyFileReadResult(content, null, null);
    }
}
