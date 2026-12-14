using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Транскрибация аудио/видео файла встроенным пайплайном Buddy
/// (MediaAudioExtractor + GigaAM/Whisper/Cloud — тот же конвейер, что и окно
/// «Транскрибация файла»). Движок реализует host (<see cref="IFileMediaTranscriber"/>).
///
/// Длинные файлы не укладываются в dispatcher-лимит вызова, поэтому реальная
/// работа всегда идёт в фоновой задаче с собственным лимитом
/// (<see cref="BackgroundTimeout"/>). С follow-up каналом (Voice) — мгновенный
/// deferred-ack, финал приходит через <see cref="BuddyToolContext.SubmitFollowUp"/>.
/// Без канала (Main-контур) — ждём итог инлайн; если вызов срывается по таймауту
/// dispatcher'а, работа доживает в фоне и транскриб приземляется в файл + историю.
/// </summary>
public sealed class FileTranscribeTool : FileToolBase
{
    /// <summary>Потолок текста, возвращаемого модели; полный текст — на диске.</summary>
    private const int TranscriptCapChars = 24_000;

    /// <summary>Лимит фоновой транскрибации (файл реальной встречи может идти десятки минут).</summary>
    private static readonly TimeSpan BackgroundTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Форматы, которые умеет извлекать MediaAudioExtractor (Media Foundation +
    /// ffmpeg-запасной путь) — зеркало диалога окна транскрибации + видео-контейнеры.
    /// </summary>
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".m4a", ".wma", ".aac", ".ogg", ".oga", ".opus", ".flac",
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".webm", ".ts", ".3gp",
    };

    private readonly IFileMediaTranscriber? _transcriber;

    public FileTranscribeTool(FileRootsGuard roots, IBuddyFileShell shell,
        IFileMediaTranscriber? transcriber = null) : base(
        roots, shell, "file.transcribe", "file_transcribe",
        "Транскрибация аудио/видео файла в текст встроенным распознавателем речи " +
        "Buddy (offline GigaAM по умолчанию, Whisper или внешний STT «cloud»). " +
        "ВЫЗЫВАЙ этот инструмент, когда среди файлов (file_find/file_list/папка " +
        "пользователя) есть аудио или видео и нужна расшифровка речи: интервью, " +
        "встреча, звонок, лекция, диктофонная запись. Транскриб сохраняется рядом " +
        "с файлом (<name>.transcript.txt) и в истории транскрибаций; в ответе — " +
        "текст (с тайм-кодами [mm:ss] при include_timestamps), возможно обрезанный " +
        "до ~24000 символов (truncated=true: дочитай файл через file_read). " +
        "Длинные файлы транскрибируются в фоне: инструмент отвечает " +
        "status=started, результат приходит отдельно + доступен в сохранённом файле.",
        BuddyToolRisk.Medium,
        Schema(new JsonObject
        {
            ["path"] = Prop("string",
                "Путь к аудио/видео файлу внутри разрешённых корней (.mp3, .wav, .ogg, .m4a, .flac, .mp4, .mkv и др.)."),
            ["engine"] = Prop("string",
                "Движок распознавания: gigaam (офлайн, дефолт), whisper (офлайн, нужна скачанная модель), cloud (внешний STT из настроек).",
                "gigaam", "whisper", "cloud"),
            ["save_transcript"] = Prop("boolean",
                "Сохранить транскриб в файл. Если save_path не задан — рядом с источником как <name>.transcript.txt (default true)."),
            ["save_path"] = Prop("string",
                "Явный путь (.txt/.md) внутри разрешённых корней для сохранения транскриба. Задание пути включает сохранение."),
            ["include_timestamps"] = Prop("boolean",
                "Транскриб с тайм-кодами [mm:ss] (default true) или сплошной текст (false). Влияет на файл и на поле transcript."),
            ["save_to_history"] = Prop("boolean",
                "Записать результат в историю транскрибаций Buddy (окно «Транскрибация файла») — default true."),
        }, "path"),
        requiresConfirmation: true,
        supportsAsyncFollowUp: true,
        limitations: "Only inside configured file roots; audio/video formats supported by the built-in extractor (ffmpeg/Media Foundation). " +
            "Offline engines require a downloaded model (GigaAM bundled / Whisper turbo); 'cloud' needs STT URL+model in settings. " +
            "Transcription of long files runs in the background (up to 30 min) — start ack first, full result lands in the saved .txt.")
        => _transcriber = transcriber;

    public override async Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
    {
        var roots = await base.CheckAvailabilityAsync(context, ct).ConfigureAwait(false);
        return !roots.Available ? roots
            : _transcriber == null
            ? BuddyToolAvailability.Unavailable("media transcriber is not configured")
            : BuddyToolAvailability.Ok;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (_transcriber == null)
            return UnavailableResult("media transcriber is not configured");

        var pathRes = await ResolveForContextAsync(context, GetString(arguments, "path"),
            BuddyFileConsentOperation.Execute, ct).ConfigureAwait(false);
        if (!pathRes.Ok)
            return SafetyDenied("path-outside-roots", pathRes.DenyReason, FileRootsSettingsTarget);
        var path = pathRes.Path;
        if (!File.Exists(path))
            return Fail("file-not-found", "Файл не найден: " + path);

        var ext = Path.GetExtension(path);
        if (!SupportedExtensions.Contains(ext))
            return InvalidArgs(
                $"Неподдерживаемый формат файла «{ext}» — ожидается аудио или видео " +
                "(.wav, .mp3, .m4a, .wma, .aac, .ogg, .oga, .opus, .flac, .mp4, .m4v, " +
                ".mkv, .avi, .mov, .webm, .ts, .3gp).");

        var engineArg = GetString(arguments, "engine");
        string? engine = null;
        if (!string.IsNullOrWhiteSpace(engineArg))
        {
            var normalized = engineArg.Trim().ToLowerInvariant();
            if (normalized is not ("gigaam" or "whisper" or "cloud"))
                return InvalidArgs(
                    $"Неизвестный движок «{engineArg}» — допустимо: gigaam, whisper, cloud.");
            engine = normalized;
        }

        var includeTimestamps = GetBool(arguments, "include_timestamps", fallback: true);
        var saveToHistory = GetBool(arguments, "save_to_history", fallback: true);
        var save = GetBool(arguments, "save_transcript", fallback: true);

        FileAccessResolution? output = null;
        var explicitOutput = arguments.TryGetProperty("save_path", out _);
        if (save || explicitOutput)
        {
            // Разрешение обработать источник не разрешает запись соседнего файла.
            var requestedOutput = explicitOutput ? GetString(arguments, "save_path") :
                Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".transcript.txt");
            var saveRes = await ResolveForContextAsync(context, requestedOutput,
                BuddyFileConsentOperation.Write, ct).ConfigureAwait(false);
            if (!saveRes.Ok)
                return SafetyDenied("path-outside-roots", saveRes.DenyReason, FileRootsSettingsTarget);
            output = saveRes;
        }
        var savePath = output?.Path;

        // Канал отложенного результата есть → честный deferred: ack сразу, а
        // длинная транскрибация идёт в фоне со своим лимитом, не соревнуясь с
        // dispatcher-таймаутом вызова. Файл на диске появится даже без follow-up.
        if (context.SubmitFollowUp is { } submit)
        {
            try { context.SetBackgroundWorkActive?.Invoke(true); }
            catch { /* индикатор не должен ломать вызов */ }
            var bg = RunBackgroundAsync(context, pathRes, engine, output, saveToHistory, includeTimestamps);
            _ = bg.ContinueWith(
                t => SubmitBackgroundResult(t, submit, context.SetBackgroundWorkActive, path),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return AckStarted(path, engine, savePath, saveToHistory,
                deferred: true,
                "Транскрибация запущена в фоне — длинные файлы могут занять минуты. " +
                "Итог придёт отдельным уведомлением; полный текст появится в файле" +
                (savePath != null ? $" {savePath}" : "") +
                " (можно дочитать через file_read).");
        }

        // Follow-up канала нет (Main-контур): ждём итог инлайн. Фоновая задача
        // уже на собственном 30-мин лимите — если вызов срывается по таймауту
        // dispatcher'а, работа продолжается и файл дописывается на диск.
        var job = RunBackgroundAsync(context, pathRes, engine, output, saveToHistory, includeTimestamps);
        try
        {
            return await job.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Таймаут диспетчера или внешняя отмена: транскрибация доживает в
            // фоне, результат приземлится в savePath и историю (тост уведомит).
            return AckStarted(path, engine, savePath, saveToHistory,
                deferred: false,
                "Транскрибация продолжается в фоне — файл длинный. " +
                "Готовый транскриб появится в" +
                (savePath != null ? $" {savePath}" : " файле рядом с источником") +
                " и в истории транскрибаций (окно «Транскрибация файла»).");
        }
    }

    /// <summary>Мгновенный ack «запущено» для deferred/fallback-режимов.</summary>
    private static BuddyToolResult AckStarted(
        string path, string? engine, string? savePath, bool saveToHistory,
        bool deferred, string message)
        => new(
            BuddyToolResultKind.Success,
            Output: new JsonObject
            {
                ["ok"] = true,
                ["status"] = "started",
                ["deferred"] = deferred,
                ["source_path"] = path,
                ["engine"] = engine ?? "gigaam",
                ["save_path"] = savePath,
                ["save_to_history"] = saveToHistory,
                ["message"] = message,
            },
            DeferredFollowUp: deferred,
            FollowUpHint: deferred
                ? "Коротко подтверди, что транскрибация файла запущена в фоне, и продолжай работу, не дожидаясь результата."
                : null);

    /// <summary>Фоновая транскрибация на собственном CTS (30 мин), не на токене вызова.</summary>
    private Task<BuddyToolResult> RunBackgroundAsync(BuddyToolContext context, FileAccessResolution source,
        string? engine, FileAccessResolution? output, bool saveToHistory, bool includeTimestamps)
        => Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(BackgroundTimeout);
            return await RunTranscriptionAsync(context, source, engine, output,
                saveToHistory, includeTimestamps, cts.Token).ConfigureAwait(false);
        });

    /// <summary>Доставка финального результата фоновой задачи в follow-up канал.</summary>
    private static void SubmitBackgroundResult(Task<BuddyToolResult> completed,
        Action<BuddyToolResult> submit, Action<bool>? setBusy, string path)
    {
        BuddyToolResult result;
        if (completed.Status == TaskStatus.RanToCompletion)
        {
            result = completed.Result;
        }
        else
        {
            var error = completed.Exception?.GetBaseException();
            result = error is OperationCanceledException
                ? new BuddyToolResult(BuddyToolResultKind.Cancelled,
                    Output: new JsonObject
                    {
                        ["ok"] = false,
                        ["status"] = "cancelled",
                        ["source_path"] = path,
                        ["message"] = "Транскрибация файла отменена или превысила лимит фона.",
                    },
                    ErrorCode: "cancelled",
                    UserMessage: "Транскрибация файла отменена или превысила лимит фона.")
                : Fail("transcribe-failed",
                    $"Ошибка фоновой транскрибации: {error?.Message ?? "unknown"}");
        }

        try
        {
            submit(result with
            {
                FollowUpHint = result.IsSuccess
                    ? "Сообщи пользователю, что транскрибация файла готова, и коротко перескажи итог."
                    : "Сообщи пользователю, что транскрибация файла не удалась или была остановлена, без технических деталей.",
            });
        }
        catch { /* сессия могла закрыться до прихода результата */ }

        try { setBusy?.Invoke(false); }
        catch { /* слушатель мог отписаться */ }
    }


    /// <summary>
    /// Ядро: транскрибация через host → опциональный файл .txt (формат выбирает
    /// include_timestamps, поэтому пишет инструмент, а host в saveToPath получает null)
    /// → структурированный результат с усечением transcript для контекста модели.
    /// </summary>
    private async Task<BuddyToolResult> RunTranscriptionAsync(
        BuddyToolContext context, FileAccessResolution source, string? engine, FileAccessResolution? output,
        bool saveToHistory, bool includeTimestamps, CancellationToken ct)
    {
        if (!source.StillAllowed(Roots, context))
            return SafetyDenied("path-outside-roots", "Source changed before transcription.", FileRootsSettingsTarget);
        var res = await _transcriber!.TranscribeFileAsync(
            source.Path, engine, saveToPath: null, saveToHistory, ct).ConfigureAwait(false);

        if (!res.Ok)
        {
            return Fail("transcribe-failed",
                string.IsNullOrWhiteSpace(res.Error)
                    ? "Транскрибация не удалась"
                    : res.Error);
        }

        var transcript = includeTimestamps
            ? (res.TimestampedText ?? res.PlainText ?? "")
            : (res.PlainText ?? res.TimestampedText ?? "");

        string? savedPath = null;
        if (output is { } destination)
        {
            if (!destination.StillAllowed(Roots, context))
                return SafetyDenied("path-outside-roots", "Transcript destination changed before writing.", FileRootsSettingsTarget);
            var savePath = destination.Path;
            try
            {
                var dir = Path.GetDirectoryName(savePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(savePath, transcript, ct).ConfigureAwait(false);
                savedPath = savePath;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail("transcript-save-failed",
                    $"Транскриб получен, но не записан в {savePath}: {ex.Message}");
            }
        }

        var truncated = transcript.Length > TranscriptCapChars;
        var shown = truncated ? transcript[..TranscriptCapChars] : transcript;
        return BuddyToolResult.Success(new JsonObject
        {
            ["ok"] = true,
            ["status"] = "done",
            ["source_path"] = res.SourcePath,
            ["saved_transcript_path"] = savedPath,
            ["engine"] = res.EngineUsed,
            ["extract_method"] = res.ExtractMethod,
            ["duration_seconds"] = Math.Round(res.Duration.TotalSeconds, 1),
            ["segments"] = res.SegmentCount,
            ["is_complete"] = res.IsComplete,
            ["truncated"] = truncated,
            ["transcript"] = shown,
        });
    }
}
