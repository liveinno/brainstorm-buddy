using BrainstormBuddy.Config;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Снимок разрешённых путей локальных TTS-артефактов Buddy (каталоги ONNX-модели
/// Qwen3-TTS, веса Silero 5.6 и референсы голосов).
/// Все пути абсолютные; null/пусто = артефакт не найден.
/// </summary>
public sealed record LocalTtsModelLayout(
    /// <summary>Каталог ONNX-экспорта Qwen3-TTS 0.6B (talker_*/code_predictor/vocoder/speaker_encoder + embeddings/ + tokenizer/).</summary>
    string? QwenModelDir,
    /// <summary>Официальный пакет весов Silero 5.6 (v5_6_ru.pt).</summary>
    string? SileroModelPath,
    /// <summary>Корень, из которого разрешён Qwen-комплект (для диагностики).</summary>
    string? QwenResolvedFromRoot,
    /// <summary>Корень, из которого разрешён Silero (для диагностики).</summary>
    string? SileroResolvedFromRoot);

/// <summary>
/// Референс голоса для клонирования (WAV + опциональный транскрипт).
/// Transcript null = режим по вектору динамика (x_vector_only_mode).
/// </summary>
public sealed record LocalTtsVoiceReference(
    string WavPath,
    string? Transcript,
    string PresetName,
    string? License);

/// <summary>
/// Поиск локальных TTS-моделей Buddy на диске — чистая функция над файловой системой,
/// покрывается юнит-тестами без WPF и без загрузки весов.
/// Приоритет корней: config.ModelsDirectory → BUDDY_DATA_DIR/models/tts
/// (%APPDATA%\BrainstormBuddy/models/tts по умолчанию) → {app}/models/tts → {repo}/artifacts/tts.
/// Онлайн-резолв запрещён: ничего не скачивается, отсутствующие файлы — честный "не найдено".
/// Каталоги Tolmach/ekzamen здесь НЕ перебираются — это источники для разового копирования,
/// а не рабочие пути приложения.
/// </summary>
public static class LocalTtsModelResolver
{
    /// <summary>Каноническое имя подкаталога ONNX-экспорта Qwen3-TTS 0.6B.</summary>
    public const string QwenModelDirName = "qwen3-tts-0.6b-onnx";

    /// <summary>Канонический файл весов Silero 5.6 RU.</summary>
    public const string SileroModelFileName = SileroV56Assets.ModelFileName;

    /// <summary>Файлы ONNX-экспорта Qwen3-TTS, обязательные для запуска движка.</summary>
    public static readonly string[] QwenRequiredOnnxFiles =
    {
        "talker_prefill.onnx",
        "talker_decode.onnx",
        "code_predictor.onnx",
        "vocoder.onnx",
        "speaker_encoder.onnx",
    };

    /// <summary>Известные пресеты голосов (reference.wav + reference.txt + source.json).</summary>
    public static readonly string[] KnownVoicePresets = { "denis", "dmitri" };

    /// <summary>
    /// Корни поиска в порядке приоритета. dataDirOverride — для тестов и изолированных
    /// профилей; null = BUDDY_DATA_DIR → %APPDATA%\BrainstormBuddy.
    /// repoRootHint — явный путь к корню репозитория (тесты); null = автообнаружение
    /// подъёмом от AppContext.BaseDirectory и от текущего каталога.
    /// </summary>
    public static IReadOnlyList<string> EnumerateSearchRoots(
        VoiceLocalConfig? config,
        string? dataDirOverride = null,
        string? repoRootHint = null)
    {
        var roots = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path.Trim());
                if (seen.Add(full)) roots.Add(full);
            }
            catch (Exception)
            {
                // Битый путь в конфиге не должен ломать разрешение остальных корней.
            }
        }

        // 1. Явный путь пользователя из настроек.
        Add(config?.ModelsDirectory);

        // 2. Каталог данных приложения: BUDDY_DATA_DIR/models/tts (иначе %APPDATA%).
        var dataDir = !string.IsNullOrWhiteSpace(dataDirOverride)
            ? dataDirOverride
            : Environment.GetEnvironmentVariable("BUDDY_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "BrainstormBuddy");
        }
        Add(Path.Combine(dataDir, "models", "tts"));

        // 3. {app}/models/tts рядом с исполняемой сборкой.
        Add(Path.Combine(AppContext.BaseDirectory, "models", "tts"));

        // 4. {repo}/artifacts/tts — dev-развёртка из репозитория.
        var repoRoot = ResolveRepoRoot(repoRootHint);
        if (repoRoot != null)
        {
            Add(Path.Combine(repoRoot, "artifacts", "tts"));
        }

        return roots;
    }

    /// <summary>
    /// Разрешает полный набор локальных TTS-артефактов по корням приоритета.
    /// Пустой config.ModelsDirectory = автообнаружение.
    /// </summary>
    public static LocalTtsModelLayout Resolve(
        VoiceLocalConfig? config,
        string? dataDirOverride = null,
        string? repoRootHint = null) =>
        Resolve(EnumerateSearchRoots(config, dataDirOverride, repoRootHint));

    /// <summary>Разрешение по уже готовому списку корней (единый проход для Qwen и Silero).</summary>
    public static LocalTtsModelLayout Resolve(IEnumerable<string> searchRoots)
    {
        string? qwenDir = null;
        string? qwenRoot = null;
        string? sileroPath = null;
        string? sileroRoot = null;

        foreach (var root in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            if (qwenDir == null)
            {
                qwenDir = ResolveQwenModelDir(root, out var qr);
                if (qwenDir != null) qwenRoot = qr;
            }

            if (sileroPath == null && TryResolveSileroPath(root, out var sp))
            {
                sileroPath = sp;
                sileroRoot = root;
            }

            if (qwenDir != null && sileroPath != null) break;
        }

        return new LocalTtsModelLayout(qwenDir, sileroPath, qwenRoot, sileroRoot);
    }

    /// <summary>
    /// Каталог Qwen3-TTS внутри корня: сам корень как каталог модели,
    /// либо вложенный {root}/qwen3-tts-0.6b-onnx, либо {root}/qwen3-tts-0.6b-onnx/{sub}.
    /// Каталог считается моделью, когда все обязательные .onnx-файлы, embeddings/ и
    /// tokenizer/ на месте.
    /// </summary>
    public static string? ResolveQwenModelDir(string root, out string? resolvedFromRoot)
    {
        resolvedFromRoot = null;
        if (string.IsNullOrWhiteSpace(root)) return null;

        string[] candidates =
        {
            root,
            Path.Combine(root, QwenModelDirName),
            // Допуск: пользователь указал корень artifacts, где модели лежат на уровень ниже.
            Path.Combine(root, "tts", QwenModelDirName),
        };

        foreach (var dir in candidates)
        {
            if (IsCompleteQwenModelDir(dir))
            {
                resolvedFromRoot = root;
                return Path.GetFullPath(dir);
            }
        }
        return null;
    }

    /// <summary>Структурная проверка комплекта ONNX-экспорта Qwen3-TTS (без загрузки весов).</summary>
    public static bool IsCompleteQwenModelDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        foreach (var file in QwenRequiredOnnxFiles)
        {
            if (!File.Exists(Path.Combine(dir, file))) return false;
        }
        // Большие графы экспортированы с внешними весами: без .data рядом сессия не создастся.
        foreach (var file in QwenRequiredOnnxFiles)
        {
            var sidecar = Path.Combine(dir, file + ".data");
            if (File.Exists(sidecar)) continue;
            // .data обязателен только если файл крошечный (чистый граф без весов).
            // speaker_encoder/vocoder/code_predictor могут быть самодостаточными — не требуем.
            if (file is "talker_prefill.onnx" or "talker_decode.onnx" && !File.Exists(sidecar))
            {
                var fi = new FileInfo(Path.Combine(dir, file));
                if (fi.Length < 16 * 1024 * 1024) return false;
            }
        }
        return Directory.Exists(Path.Combine(dir, "embeddings"))
            && Directory.Exists(Path.Combine(dir, "tokenizer"));
    }

    /// <summary>Разрешает только v5_6_ru.pt: пакет v4 не является совместимой моделью.</summary>
    public static bool TryResolveSileroPath(string root, out string? sileroPath)
    {
        sileroPath = null;
        if (string.IsNullOrWhiteSpace(root)) return false;

        string[] candidates =
        {
            Path.Combine(root, SileroModelFileName),
            Path.Combine(root, SileroV56Assets.DirectoryName, SileroModelFileName),
            Path.Combine(root, "silero", SileroModelFileName),
            Path.Combine(root, "tts", SileroV56Assets.DirectoryName, SileroModelFileName),
        };
        if (File.Exists(root) && string.Equals(
                Path.GetFileName(root), SileroModelFileName, StringComparison.OrdinalIgnoreCase))
        {
            sileroPath = Path.GetFullPath(root);
            return true;
        }

        foreach (var c in candidates)
        {
            if (File.Exists(c))
            {
                sileroPath = Path.GetFullPath(c);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Разрешает референс голоса по конфигу: пресеты "denis"/"dmitri" ищутся как
    /// {root}/voices/{preset}/reference.wav (+reference.txt +source.json); "custom" —
    /// пользовательский config.ReferenceWavPath (+config.ReferenceTranscript).
    /// Возвращает null, если WAV не найден; Error описывает причину для статуса.
    /// </summary>
    public static LocalTtsVoiceReference? ResolveVoiceReference(
        VoiceLocalConfig? config,
        IEnumerable<string> searchRoots,
        out string? error)
    {
        error = null;
        var preset = config?.VoicePreset?.Trim() ?? "denis";
        var isCustom = string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase);

        if (isCustom)
        {
            var wav = config?.ReferenceWavPath?.Trim();
            if (string.IsNullOrWhiteSpace(wav))
            {
                error = "Пресет 'custom': не задан ReferenceWavPath.";
                return null;
            }
            if (!File.Exists(wav))
            {
                error = $"Пресет 'custom': файл референса не найден: {wav}";
                return null;
            }
            var transcript = config?.ReferenceTranscript?.Trim();
            return new LocalTtsVoiceReference(
                Path.GetFullPath(wav),
                string.IsNullOrWhiteSpace(transcript) ? null : transcript,
                "custom",
                License: null);
        }

        foreach (var root in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var dir in VoiceReferenceCandidateDirs(root, preset))
            {
                var wavPath = Path.Combine(dir, "reference.wav");
                if (!File.Exists(wavPath)) continue;
                var txtPath = Path.Combine(dir, "reference.txt");
                var transcript = File.Exists(txtPath)
                    ? File.ReadAllText(txtPath).Trim()
                    : null;
                var license = TryReadLicense(Path.Combine(dir, "source.json"));
                return new LocalTtsVoiceReference(
                    Path.GetFullPath(wavPath),
                    string.IsNullOrWhiteSpace(transcript) ? null : transcript,
                    preset,
                    license);
            }
        }

        error = $"Референс голоса '{preset}' не найден: нет voices/{preset}/reference.wav в каталогах моделей TTS.";
        return null;
    }

    /// <summary>Список голосовых пресетов, реально присутствующих на диске (для настроек).</summary>
    public static IReadOnlyList<string> EnumerateAvailableVoicePresets(IEnumerable<string> searchRoots)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            foreach (var preset in KnownVoicePresets)
            {
                if (!seen.Add(preset)) continue;
                foreach (var dir in VoiceReferenceCandidateDirs(root, preset))
                {
                    if (File.Exists(Path.Combine(dir, "reference.wav")))
                    {
                        found.Add(preset);
                        break;
                    }
                }
            }
        }
        // 'custom' доступен всегда (файл выбирает пользователь).
        found.Add("custom");
        return found;
    }

    private static IEnumerable<string> VoiceReferenceCandidateDirs(string root, string preset)
    {
        // {root}/voices/{preset} — штатная раскладка artifacts/tts;
        // {root}/{preset} — пользователь положил референсы прямо в каталог моделей;
        // {root}/tts/voices/{preset} — корень указан на artifacts, а не на artifacts/tts.
        // preset — значение из конфига: «../../x» в нём не должно выводить поиск
        // за пределы root (пользовательский wav любой — только через preset 'custom').
        var fullRoot = Path.GetFullPath(root);
        foreach (var cand in new[]
        {
            Path.Combine(root, "voices", preset),
            Path.Combine(root, preset),
            Path.Combine(root, "tts", "voices", preset),
        })
        {
            var full = Path.GetFullPath(cand);
            if (full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                yield return full;
        }
    }

    private static string? TryReadLicense(string sourceJsonPath)
    {
        try
        {
            if (!File.Exists(sourceJsonPath)) return null;
            // Избегаем зависимости от JSON-схемы: ищем "license": "..." текстово.
            var json = File.ReadAllText(sourceJsonPath);
            const string key = "\"license\"";
            var ki = json.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (ki < 0) return null;
            var ci = json.IndexOf(':', ki + key.Length);
            if (ci < 0) return null;
            var q1 = json.IndexOf('"', ci + 1);
            if (q1 < 0) return null;
            var q2 = json.IndexOf('"', q1 + 1);
            return q2 > q1 ? json[(q1 + 1)..q2] : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ResolveRepoRoot(string? hint)
    {
        if (!string.IsNullOrWhiteSpace(hint))
        {
            return Directory.Exists(hint) ? Path.GetFullPath(hint) : null;
        }
        // Подъём от каталога сборки (net10.0(-windows)/Debug/…) и от текущего каталога.
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var found = WalkUpForArtifacts(start);
            if (found != null) return found;
        }
        return null;
    }

    private static string? WalkUpForArtifacts(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(startDir));
            for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "artifacts", "tts"))
                    || File.Exists(Path.Combine(dir.FullName, "BrainstormBuddy.sln")))
                {
                    return dir.FullName;
                }
            }
        }
        catch (Exception)
        {
            // Игнорируем недоступные каталоги.
        }
        return null;
    }
}
