using BrainstormBuddy.Config;
using ElBruno.QwenTTS.Pipeline;
using ElBruno.QwenTTS.VoiceCloning.Pipeline;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Первая-запуск докачка локальных TTS-моделей, когда их нет ни в одном корне
/// поиска (<see cref="LocalTtsModelResolver"/>): пользователь не должен видеть
/// «модель не найдена» на свежей установке — скачиваем в фоновом прогреве с
/// видимым прогрессом (<see cref="ILocalTtsManager.DownloadProgress"/>).
///
/// Целевой корень — корень данных приложения (BUDDY_DATA_DIR/models/tts, иначе
/// %APPDATA%\BrainstormBuddy\models\tts): writable для любой установки, в т.ч.
/// в Program Files без администратора. Явный config.ModelsDirectory уважается
/// как приоритетный корень (приоритет 1 резолвера).
///
/// Silero v4 — один файл ~39 МБ с models.silero.ai (официальный URL движка).
/// Qwen3-TTS 0.6B ONNX (~5.6 ГБ) — VoiceCloningDownloader из пакета
/// ElBruno.QwenTTS.VoiceCloning: докачивает недостающие файлы (resume), репозиторий
/// elbruno/Qwen3-TTS-12Hz-0.6B-Base-ONNX даёт ту же раскладку, что artifacts\tts.
/// </summary>
public sealed class LocalTtsModelDownloader : ILocalTtsModelDownloader
{
    /// <summary>Официальный URL Silero v4 RU (models.silero.ai, тот же host у snakers4/silero-models).</summary>
    public const string SileroModelUrl = "https://models.silero.ai/models/tts/ru/v4_ru.pt";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public LocalTtsModelDownloader(HttpMessageHandler? handler = null)
    {
        if (handler == null)
        {
            _http = new HttpClient();
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient(handler);
            _ownsHttp = false;
        }
        // Модели — гигабайты; клиентский Timeout не ставим (как у voice LLM):
        // отмена — только CancellationToken вызывающего.
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BrainstormBuddy");
    }

    /// <inheritdoc />
    public async Task EnsureAsync(
        LocalTtsEngineKind kind,
        string modelsRoot,
        IProgress<string>? progress,
        CancellationToken ct = default)
    {
        switch (kind)
        {
            case LocalTtsEngineKind.SileroV4:
                await EnsureSileroAsync(modelsRoot, progress, ct).ConfigureAwait(false);
                break;
            case LocalTtsEngineKind.Qwen3Tts:
                // 2.61.0: Qwen3-TTS выключен в рантайме (LocalTtsManager._qwenEnabled).
                // Менеджер никогда сюда не придёт (план/парсер нормализуют), но
                // прямой вызов не должен молча качать ~5.6 ГБ весов — честный throw.
                if (!LocalTtsManager.IsQwenRuntimeEnabled())
                {
                    throw new InvalidOperationException(
                        "Qwen3-TTS отключён в этой сборке (BUDDY_QWEN_TTS не задан) — загрузка весов не выполняется.");
                }
                await EnsureQwenAsync(modelsRoot, progress, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown TTS engine kind");
        }
    }

    /// <summary>
    /// Каталог целевого корня для докачки: явный ModelsDirectory или dataDir/models/tts
    /// (тот же корень приоритета 2 у <see cref="LocalTtsModelResolver"/>).
    /// </summary>
    public static string DownloadTargetRoot(VoiceLocalConfig? config, string? dataDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(config?.ModelsDirectory))
            return Path.GetFullPath(config.ModelsDirectory.Trim());
        var dataDir = !string.IsNullOrWhiteSpace(dataDirOverride)
            ? dataDirOverride
            : Environment.GetEnvironmentVariable("BUDDY_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BrainstormBuddy");
        }
        return Path.Combine(Path.GetFullPath(dataDir), "models", "tts");
    }

    private async Task EnsureSileroAsync(string modelsRoot, IProgress<string>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(modelsRoot, "silero-v4");
        var target = Path.Combine(dir, LocalTtsModelResolver.SileroModelFileName);
        if (File.Exists(target)) return;

        Directory.CreateDirectory(dir);
        var tmp = target + ".part";
        progress?.Report("Silero v4: скачивание v4_ru.pt (~39 МБ)…");
        try
        {
            // ResponseHeadersRead: поток стартует сразу, файл пишется инкрементально
            // с процентом по Content-Length (не ждём весь ответ в памяти).
            using var response = await _http.GetAsync(
                SileroModelUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long readTotal = 0;
            var lastPct = -1;
            while (true)
            {
                var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                readTotal += read;
                if (total > 0)
                {
                    var pct = (int)(readTotal * 100 / total);
                    if (pct != lastPct && pct % 5 == 0)
                    {
                        lastPct = pct;
                        progress?.Report($"Silero v4: скачивание v4_ru.pt — {pct}%");
                    }
                }
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* частичка удалится при следующей попытке */ }
            throw;
        }
        // Атомарная подстановка: полуфайл никогда не попадает под резолвер как «модель».
        File.Move(tmp, target, overwrite: true);
        progress?.Report("Silero v4: модель загружена");
    }

    private async Task EnsureQwenAsync(string modelsRoot, IProgress<string>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(modelsRoot, LocalTtsModelResolver.QwenModelDirName);
        if (VoiceCloningDownloader.IsModelDownloaded(dir)) return;

        Directory.CreateDirectory(dir);
        var lastPct = -1;
        var inner = new Progress<ModelDownloadProgress>(p =>
        {
            var pct = (int)Math.Clamp(p.FilePercentage, 0, 100);
            if (pct == lastPct) return;
            lastPct = pct;
            progress?.Report($"Qwen3-TTS 0.6B: скачивание ONNX-кита — {pct}%");
        });
        progress?.Report("Qwen3-TTS 0.6B: скачивание ONNX-кита (~5.6 ГБ)…");
        // repoId null → дефолт пакета (elbruno/Qwen3-TTS-12Hz-0.6B-Base-ONNX);
        // существующие файлы пропускаются — повтор после обрыва докачивает хвост.
        await VoiceCloningDownloader.DownloadModelAsync(dir, repoId: null!, inner, ct).ConfigureAwait(false);
        progress?.Report("Qwen3-TTS 0.6B: модель загружена");
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
