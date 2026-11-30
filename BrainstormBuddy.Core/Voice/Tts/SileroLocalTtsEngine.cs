using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using BrainstormBuddy.Config;
using BrainstormBuddy.Services;
using TorchSharp;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Silero v4 RU TTS на TorchSharp CPU (libtorch-cpu-win-x64), полностью внутри процесса.
/// Модель `v4_ru.pt` — это PyTorch torch.package-архив; TorchSharp грузит только
/// формат TorchScript-zip. <see cref="SileroTorchScriptRepacker"/> перепаковывает его
/// один раз в `%APPDATA%\BrainstormBuddy\models\tts\silero-v4\v4_ru_cs.torchscript.pt`
/// (рецепт проверен пробником `.work/voice-stage2/probe/TtsProbe/Program.cs`,
/// реальные WAV получены). В архив дописываются TorchScript-методы
/// `unpack_c_sharp` (одноразовая распаковка квантованного embedding акцентора;
/// upstream API делает это через ленивый `_maybe_unpack`) и `synth_c_sharp`
/// (принимает уже кодированные индексы символов — обходит `torch.jit.load`
/// ошибку компиляции `_tokenize_clean` на char-list comprehensions).
/// Репак выполняется при первой загрузке и кэшируется на диске — повторные
/// старты движка не трогают исходный пакет.
/// </summary>
public sealed class SileroLocalTtsEngine : ILocalTtsEngine
{
    public string EngineId => "silero-v4";

    /// <summary>Имена динамиков Silero v4 → числовой speaker_id (из модели).</summary>
    private static readonly IReadOnlyDictionary<string, long> SpeakerIds =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["aidar"] = 0, ["baya"] = 1, ["kseniya"] = 2, ["xenia"] = 3,
            ["eugene"] = 4, ["random"] = 0,
        };

    private const int MaxSegmentChars = 700;
    private const int InterSegmentSilenceMs = 120;
    private const int OutputRate = LocalTtsAudioUtils.OutputSampleRateHz;

    private readonly VoiceLocalConfig _config;
    private readonly LoggingService? _log;
    private readonly SemaphoreSlim _op = new(1, 1);

    private torch.jit.ScriptModule? _module;
    private string? _loadError;
    private bool _disposed;

    public SileroLocalTtsEngine(VoiceLocalConfig config, LoggingService? logger = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = logger;
    }

    public string DisplayName => "Silero v4 RU (CPU)";
    public string ActiveBackend => "TorchSharp-CPU";
    public bool IsLoaded => _module is not null;
    /// <summary>CPU-движок: VRAM=0, RAM-оценка ~350 МБ (модель + runtime).</summary>
    public long EstimatedVramMb => 0;
    public LocalTtsEngineStatus InspectStatus(VoiceLocalConfig config)
    {
        var path = ResolveModelFile(config);
        return new LocalTtsEngineStatus(
            Available: path is not null,
            EngineId: EngineId,
            DisplayName: DisplayName,
            ActiveBackend: ActiveBackend,
            IsLoaded: IsLoaded,
            ModelPath: path ?? "",
            EstimatedVramMb: EstimatedVramMb,
            ErrorMessage: path is not null ? _loadError
                : "Модель Silero v4 не найдена (ожидается silero-v4/v4_ru.pt в каталоге моделей)");
    }

    /// <summary>
    /// Ищет Silero-модель: сначала кэшированный TorchScript-архив `v4_ru_cs.torchscript.pt`
    /// рядом с `v4_ru.pt`, затем исходный torch.package через
    /// <see cref="LocalTtsModelResolver.TryResolveSileroPath"/> по всем корням.
    /// </summary>
    internal static string? ResolveModelFile(VoiceLocalConfig config)
    {
        foreach (var root in LocalTtsModelResolver.EnumerateSearchRoots(config))
        {
            if (LocalTtsModelResolver.TryResolveSileroPath(root, out var path) && path is not null)
            {
                var jit = Path.Combine(Path.GetDirectoryName(path)!, "v4_ru_cs.torchscript.pt");
                return File.Exists(jit) ? jit : path;
            }
        }
        return null;
    }

    public Task WarmupAsync(LocalTtsSynthesisRequest? defaults = null, CancellationToken ct = default)
        => RunExclusive(async () =>
        {
            EnsureLoadedLocked();
            var sw = Stopwatch.StartNew();
            SynthesizeSegmentLocked("Готов к работе.", ResolveSpeakerId(defaults?.SileroSpeaker),
                Math.Clamp(defaults?.SileroSampleRate > 0 ? defaults.SileroSampleRate : _config.SileroSampleRate, 8000, 48000));
            _log?.Info($"Silero warmup: модель готова за {sw.ElapsedMilliseconds} мс", "VoiceTts");
            await Task.CompletedTask.ConfigureAwait(false);
        }, ct);

    public async IAsyncEnumerable<LocalTtsAudioChunk> SynthesizeStreamingAsync(
        LocalTtsSynthesisRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // Потоковая семантика: речь идёт сегментами; каждый сегмент — отдельный yield,
        // Barge-In отменяет между сегментами и между итерациями.
        var segments = LocalTtsAudioUtils.SplitPhrase((request.Text ?? string.Empty).Trim(), MaxSegmentChars);
        if (segments.Count == 0)
        {
            yield return new LocalTtsAudioChunk(
                LocalTtsAudioUtils.SilencePcm16(OutputRate, 0.4), OutputRate, IsFinalChunk: true);
            yield break;
        }

        var speaker = ResolveSpeakerId(request.SileroSpeaker);
        var speed = Math.Clamp(request.SpeechSpeed, 0.5, 2.0);
        var sampleRate = request.SileroSampleRate > 0 ? request.SileroSampleRate : _config.SileroSampleRate;
        var gap = LocalTtsAudioUtils.SilencePcm16(OutputRate, InterSegmentSilenceMs / 1000.0);

        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var i = 0; i < segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var isLast = i == segments.Count - 1;

                EnsureLoadedLocked();
                var samples = SynthesizeSegmentLocked(segments[i], speaker, Math.Clamp(sampleRate, 8000, 48000));

                if (samples.Length == 0)
                {
                    // Непроизносимый сегмент (после фильтрации пустой clean) — тишина.
                    var sil = LocalTtsAudioUtils.SilencePcm16(OutputRate, isLast ? 0.35 : 0.15);
                    yield return new LocalTtsAudioChunk(sil, OutputRate, IsFinalChunk: isLast);
                    continue;
                }

                if (Math.Abs(speed - 1.0) >= 0.02)
                {
                    try
                    {
                        samples = LocalTtsAudioUtils.ApplySpeechSpeed(samples, OutputRate, speed,
                            m => _log?.Debug(m, "VoiceTts"));
                    }
                    catch (Exception ex)
                    {
                        _log?.Warn($"Silero: WSOLA не сработал ({ex.Message}) — темп оставлен 1.0", "VoiceTts");
                    }
                }

                var pcm = LocalTtsAudioUtils.FloatToPcm16(samples);
                if (!isLast) pcm = [.. pcm, .. gap];
                yield return new LocalTtsAudioChunk(pcm, OutputRate, IsFinalChunk: isLast);
            }
        }
        finally
        {
            _op.Release();
        }
    }

    public async Task UnloadAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _module?.Dispose();
            _module = null;
            _loadError = null;
            _log?.Info("Silero: сессия выгружена (Unload)", "VoiceTts");
        }
        finally { _op.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await UnloadAsync().ConfigureAwait(false);
        _op.Dispose();
        _disposed = true;
    }

    // ---------------------------------------------------------------

    private async Task RunExclusive(Func<Task> body, CancellationToken ct)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        try { await body().ConfigureAwait(false); }
        finally { _op.Release(); }
    }

    private void EnsureLoadedLocked()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SileroLocalTtsEngine));
        if (_module is not null) return;

        var src = ResolveModelFile(_config)
            ?? throw new FileNotFoundException(
                "Silero v4 не найден: положите v4_ru.pt в models/tts/silero-v4 "
                + $"(искали: {SearchDirsDescription()})");

        try
        {
            var sw = Stopwatch.StartNew();
            ApplyTorchThreadLimits();
            var jit = SileroTorchScriptRepacker.EnsureTorchScriptArchive(src, m => _log?.Info(m, "VoiceTts"));
            try
            {
                _module = torch.jit.load(jit, torch.CPU);
            }
            catch (Exception loadEx)
            {
                // Битый/нулевой кэш репака (убийство процесса посреди Move):
                // инвалидируем и перепаковываем один раз, иначе каждый старт падает.
                _log?.Warn($"Silero: jit.load не открыл кэш ({loadEx.Message}) — перепаковка", "VoiceTts");
                SileroTorchScriptRepacker.InvalidateTorchScriptCache(src);
                jit = SileroTorchScriptRepacker.EnsureTorchScriptArchive(src, m => _log?.Info(m, "VoiceTts"));
                _module = torch.jit.load(jit, torch.CPU);
            }
            _module.eval();
            // Одноразовая распаковка квантованного embedding акцентора.
            using var res = _module.invoke<TorchSharp.Scalar>("unpack_c_sharp");
            _log?.Info($"Silero v4 загружен за {sw.ElapsedMilliseconds} мс (unpack={res.ToInt64()})", "VoiceTts");
            _loadError = null;
        }
        catch (Exception ex)
        {
            _loadError = $"Загрузка Silero v4 не удалась: {ex.Message}";
            _module?.Dispose();
            _module = null;
            throw;
        }
    }

    /// <summary>interop-потоки LibTorch можно задать ровно один раз до старта параллельной работы (process-wide).</summary>
    private static int s_interopThreadsSet; // 0=нет, 1=проставлено/не нужно

    /// <summary>
    /// Ограничение потоков LibTorch из VoiceLocalConfig: внутрипроцессный
    /// OMP-пул без лимита держит по ядру рабочий поток с пер-потоковым
    /// скретч-буфером (сотни МБ на длинной беседе) и конкурирует за CPU с
    /// аудио-потоком → стаббер. intra-op — из CpuMaxThreads/CpuMaxPercent
    /// (как у ORT через OrtSessionHelper.EffectiveThreads), interop=1.
    /// </summary>
    private void ApplyTorchThreadLimits()
    {
        try
        {
            var effective = OrtSessionHelper.EffectiveThreads(_config.CpuMaxThreads, _config.CpuMaxPercent);
            if (effective <= 0)
                effective = Math.Max(1, Environment.ProcessorCount);
            torch.set_num_threads(effective);
        }
        catch (Exception ex)
        {
            _log?.Warn($"Silero: set_num_threads не применился ({ex.Message}) — идём с дефолтным пулом", "VoiceTts");
        }

        // interop-кап процесс-wide и только до первой параллельной работы:
        // повторный вызов после старта пула бросает InvalidOperationException.
        if (Interlocked.Exchange(ref s_interopThreadsSet, 1) == 0)
        {
            try { torch.set_num_interop_threads(1); }
            catch (InvalidOperationException) { /* пул уже работал — поздно, но не фатально */ }
            catch (Exception ex) { _log?.Warn($"Silero: set_num_interop_threads ({ex.Message})", "VoiceTts"); }
        }
    }

    private long ResolveSpeakerId(string? speaker)
    {
        var name = string.IsNullOrWhiteSpace(speaker) ? _config.SileroSpeaker : speaker!;
        return SpeakerIds.TryGetValue(name.Trim(), out var id) ? id : SpeakerIds["xenia"];
    }

    private float[] SynthesizeSegmentLocked(string text, long speakerId, int srcRate)
    {
        var (sentIdx, cleanIdx) = SileroTextEncoding.Prepare(text);
        if (cleanIdx.Length == 0 || (cleanIdx.Length == 1 && cleanIdx[0] == 0))
            return [];

        var sw = Stopwatch.StartNew();
        float[] pcm;
        // inference_mode строже no_grad: не создаёт autograd-узлов и version
        // counter'ов вообще — меньше нативных аллокаций на каждый прогон.
        using (torch.inference_mode())
        // DisposeScope ловит ВСЕ промежуточные тензоры (squeeze/cpu-копии),
        // которые using-var'ами не покрыть — без скоупа нативная память ждёт
        // финализатор/GC и пухнет на сотни МБ за разговор.
        using (torch.NewDisposeScope())
        {
            var sentT = torch.tensor(sentIdx, dtype: torch.ScalarType.Int64);
            var cleanT = torch.tensor(cleanIdx, dtype: torch.ScalarType.Int64);
            var spkT = torch.tensor(new[] { speakerId }, dtype: torch.ScalarType.Int64);
            var audio = _module!.invoke<torch.Tensor>(
                "synth_c_sharp", sentT, cleanT, spkT, (long)srcRate, true, true);
            pcm = audio.squeeze().cpu().data<float>().ToArray();
        }

        if (srcRate != OutputRate)
            pcm = LocalTtsAudioUtils.ResampleLowPass(pcm, srcRate, OutputRate);

        // Косинусные фейды ~6 мс на краях: Silero начинает/кончает сегмент
        // скачком к DC-смещению — на стыке фраз это щелчок, а регулярные щелчки
        // каждые ~150 мс слышны как «дрожание» голоса.
        LocalTtsAudioUtils.ApplyEdgeFade(pcm, OutputRate);

        _log?.Debug($"Silero synth: \"{(text.Length <= 50 ? text : text[..47] + "…")}\" "
                    + $"spk={speakerId} за {sw.ElapsedMilliseconds} мс", "VoiceTts");
        return pcm;
    }

    private static string SearchDirsDescription()
        => string.Join("; ", LocalTtsModelResolver.EnumerateSearchRoots(new VoiceLocalConfig()));
}

/// <summary>
/// Кодирование русского текста в индексы символов Silero v4.
/// Модель обучена на ASCII-таблице ` !+,-.:;?0123456789=#abcdefghijklmnopqrstuvwxyz`:
/// кириллица транслитерируется в неё (а→a, б→b, …, ё→1, й→2, ч→4, ш→w, щ→3, ъ→5,
/// ь→6, э→7, ю→8, я→9, –→=, …→#). `sentence` — пунктуированный вариант,
/// `clean` — только [a-z1-9\- ] для акцентора. Проверено пробником на реальных WAV.
/// </summary>
internal static class SileroTextEncoding
{
    private static readonly Dictionary<char, char> CyrToAscii = new()
    {
        ['а'] = 'a', ['б'] = 'b', ['в'] = 'v', ['г'] = 'g', ['д'] = 'd',
        ['е'] = 'e', ['ё'] = '1', ['ж'] = 'j', ['з'] = 'z', ['и'] = 'i',
        ['й'] = '2', ['к'] = 'k', ['л'] = 'l', ['м'] = 'm', ['н'] = 'n',
        ['о'] = 'o', ['п'] = 'p', ['р'] = 'r', ['с'] = 's', ['т'] = 't',
        ['у'] = 'u', ['ф'] = 'f', ['х'] = 'h', ['ц'] = 'c', ['ч'] = '4',
        ['ш'] = 'w', ['щ'] = '3', ['ъ'] = '5', ['ы'] = 'y', ['ь'] = '6',
        ['э'] = '7', ['ю'] = '8', ['я'] = '9', ['–'] = '=', ['…'] = '#',
    };

    private const string Allowed = "!+,-.:;?абвгдежзийклмнопрстуфхцчшщъыьэюяё–… ";
    private const string AsciiTable = " !+,-.:;?0123456789=#abcdefghijklmnopqrstuvwxyz";

    public static (long[] SentIdx, long[] CleanIdx) Prepare(string raw)
    {
        var t = (raw ?? string.Empty).ToLowerInvariant().Replace('—', '–').Replace('‑', '-');
        var sb = new StringBuilder(t.Length);
        foreach (var ch in t)
            if (Allowed.Contains(ch)) sb.Append(ch);
        var norm = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();

        var ascii = new StringBuilder(norm.Length);
        foreach (var ch in norm)
            ascii.Append(CyrToAscii.TryGetValue(ch, out var m) ? m : ch);
        var sentence = ascii.ToString();
        var clean = Regex.Replace(sentence, @"[^a-z1-9\- ]", "");

        long[] s = sentence.Select(c => (long)Math.Max(0, AsciiTable.IndexOf(c))).ToArray();
        long[] c = clean.Select(ch => (long)Math.Max(0, AsciiTable.IndexOf(ch))).ToArray();
        return (s.Length > 0 ? s : [0L], c.Length > 0 ? c : [0L]);
    }
}
