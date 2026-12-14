using System.Security.Cryptography;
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
/// Silero 5.6 — официальный пакет с закреплённым размером и SHA-256, включён в Full.
/// Qwen3-TTS 0.6B ONNX (~5.6 ГБ) — VoiceCloningDownloader из пакета
/// ElBruno.QwenTTS.VoiceCloning: докачивает недостающие файлы (resume), репозиторий
/// elbruno/Qwen3-TTS-12Hz-0.6B-Base-ONNX даёт ту же раскладку, что artifacts\tts.
/// </summary>
public sealed class LocalTtsModelDownloader : ILocalTtsModelDownloader
{
    /// <summary>Официальный пакет русских голосов Silero 5.6.</summary>
    public const string SileroModelUrl = "https://models.silero.ai/models/tts/ru/v5_6_ru.pt";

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
            case LocalTtsEngineKind.SileroV56:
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
        var dir = Path.Combine(modelsRoot, SileroV56Assets.DirectoryName);
        var target = Path.Combine(dir, SileroV56Assets.ModelFileName);
        if (File.Exists(target))
        {
            await using var existing = File.OpenRead(target);
            if (existing.Length == SileroV56Assets.ModelBytes && Matches(await SHA256.HashDataAsync(existing, ct).ConfigureAwait(false))) return;
        }

        Directory.CreateDirectory(dir);
        var tmp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        progress?.Report("Silero 5.6: скачивание русских голосов (141 МиБ)…");
        try
        {
            using var response = await _http.GetAsync(SileroModelUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long len && len != SileroV56Assets.ModelBytes)
                throw new InvalidDataException("Размер пакета не совпадает с официальной моделью Silero 5.6.");

            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int previous = -1;
            await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    total += n;
                    if (total > SileroV56Assets.ModelBytes) throw new InvalidDataException("Скачанный пакет Silero 5.6 слишком большой.");
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    var step = (int)(total * 20 / SileroV56Assets.ModelBytes);
                    if (step != previous) { previous = step; progress?.Report($"Silero 5.6: скачано {step * 5}%"); }
                }
            }
            if (total != SileroV56Assets.ModelBytes || !Matches(hash.GetHashAndReset()))
                throw new InvalidDataException("Проверка Silero 5.6 не пройдена: размер или SHA-256 не совпал. Файл не установлен.");
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, target, overwrite: true);
            progress?.Report("Silero 5.6: модель загружена и проверена");
        }
        finally { File.Delete(tmp); }

        static bool Matches(byte[] digest) => Convert.ToHexStringLower(digest) == SileroV56Assets.Sha256;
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
