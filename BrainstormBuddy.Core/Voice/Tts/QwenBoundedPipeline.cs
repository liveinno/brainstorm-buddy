using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using ElBruno.QwenTTS.VoiceCloning.Pipeline;
using Microsoft.ML.OnnxRuntime;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Обёртка над компонентами ElBruno.QwenTTS.VoiceCloning 1.11.0, дающая честные
/// maxNewTokens и CancellationToken ВНУТРИ AR-декодера и — главное в 2.55.0 —
/// контроль над RAM набором компонентов:
///
///   • <b>SpeakerEncoder стал ТРАНЗИЕНТНЫМ</b>. Раньше VoiceClonePipeline держал
///     его постоянным полем (сессия ~200-400 МБ + арена жила весь срок пайплайна,
///     а попытка досрочного Dispose оставляла «зомби»-поле → NRE на 2-м голосе).
///     Теперь encoder создаётся на один ExtractSpeakerEmbedding и умирает в using.
///   • <b>text_embedding.npy (1 187 МБ) читается без byte[]-двойника</b>: пакетный
///     NpyReader грузил весь файл в byte[] и копировал в float[,] — транзиентный
///     пик ~2,4 ГБ. EmbeddingStore собирается вручную: float[,] заполняется
///     построчно из MemoryMappedNpyReader (страничный кеш ОС, ноль лишних копий).
///   • Vocoder создаётся EAGER в конструкторе (как в пакете) — и порядок плана
///     сессий фиксирует это: QwenSessionPlan ждёт Vocoder ПЕРВЫМ вызовом factory,
///     prefill/decode/code_predictor материализуются лениво внутри Generate*.
///
/// Компоненты создаются напрямую (Activator на internal-классах пакета —
/// VoiceClonePipeline сам пропускал бы text_embedding.npy через byte[]-reader).
/// Все отражённые члены разрешаются один раз в конструкторе; при смене API
/// пакета бросаем осмысленный InvalidOperationException, а не молчаливый NRE.
/// Пакет зафиксирован на 1.11.0.
/// </summary>
public sealed class QwenBoundedPipeline : IDisposable
{
    private readonly string _modelDir;
    private readonly Func<SessionOptions> _sessionFactory;
    private readonly object _tokenizer;          // ElBruno.QwenTTS.Models.TextTokenizer (internal)
    private readonly object _embeddings;         // ElBruno.QwenTTS.Models.EmbeddingStore (internal)
    private readonly object _languageModel;      // ElBruno.QwenTTS.Models.LanguageModel (internal)
    private readonly object _vocoder;            // ElBruno.QwenTTS.Models.Vocoder (internal)

    private readonly MethodInfo _buildPrompt;    // TextTokenizer.BuildCustomVoicePrompt
    private readonly MethodInfo _encodeText;     // TextTokenizer.Encode
    private readonly MethodInfo _generate;       // LanguageModel.GenerateWithSpeakerEmbedding
    private readonly MethodInfo _generateIcl;    // LanguageModel.GenerateWithSpeakerEmbeddingAndRefText
    private readonly MethodInfo _decode;         // Vocoder.Decode

    private static readonly MethodInfo EncodeFromWavMethod = RequiredMethod(
        typeof(ElBruno.QwenTTS.VoiceCloning.Models.SpeakerEncoder),
        "EncodeFromWav", [typeof(string)]);

    public QwenBoundedPipeline(string modelDir, Func<SessionOptions> sessionOptionsFactory)
    {
        _modelDir = modelDir;
        _sessionFactory = sessionOptionsFactory;

        object? tok = null, emb = null, lm = null, voc = null;
        try
        {
            var asm = typeof(ElBruno.QwenTTS.Pipeline.TtsPipeline).Assembly;

            var tokenizerType = RequiredType(asm, "ElBruno.QwenTTS.Models.TextTokenizer");
            var lmType = RequiredType(asm, "ElBruno.QwenTTS.Models.LanguageModel");
            var vocoderType = RequiredType(asm, "ElBruno.QwenTTS.Models.Vocoder");
            var embeddingsType = RequiredType(asm, "ElBruno.QwenTTS.Models.EmbeddingStore");

            // TextTokenizer пакета ждёт каталог tokenizer\ (vocab.json+merges.txt
            // внутри), VoiceClonePipeline передаёт modelDir/tokenizer — как в пакете.
            tok = Activator.CreateInstance(tokenizerType, Path.Combine(modelDir, "tokenizer"))
                ?? throw new InvalidOperationException("TextTokenizer не создан");
            emb = BuildEmbeddingStore(embeddingsType, modelDir);
            lm = Activator.CreateInstance(lmType, modelDir, emb, sessionOptionsFactory)
                ?? throw new InvalidOperationException("LanguageModel не создан");
            // Vocoder — eager в пакете: сессия материализуется ПЕРВЫМ вызовом
            // factory (план ставит SessionKind.Vocoder в очередь до конструктора).
            voc = Activator.CreateInstance(vocoderType,
                    Path.Combine(modelDir, "vocoder.onnx"), sessionOptionsFactory)
                ?? throw new InvalidOperationException("Vocoder не создан");

            _tokenizer = tok;
            _embeddings = emb;
            _languageModel = lm;
            _vocoder = voc;

            _buildPrompt = RequiredMethod(tokenizerType,
                "BuildCustomVoicePrompt", [typeof(string), typeof(string), typeof(string), typeof(string)]);
            _encodeText = RequiredMethod(tokenizerType, "Encode", [typeof(string)]);
            _generate = RequiredMethod(lmType,
                "GenerateWithSpeakerEmbedding",
                [typeof(int[]), typeof(float[]), typeof(string), typeof(int), typeof(float),
                 typeof(int), typeof(float), typeof(float), typeof(CancellationToken)]);
            _generateIcl = RequiredMethod(lmType,
                "GenerateWithSpeakerEmbeddingAndRefText",
                [typeof(int[]), typeof(float[]), typeof(string), typeof(int[]), typeof(long[,,]), typeof(int),
                 typeof(float), typeof(int), typeof(float), typeof(float), typeof(CancellationToken)]);
            _decode = RequiredMethod(vocoderType,
                "Decode", [typeof(long[,,]), typeof(CancellationToken)]);
        }
        catch
        {
            DisposeComponent(voc);
            DisposeComponent(lm);
            DisposeComponent(emb);
            DisposeComponent(tok);
            throw;
        }
    }

    /// <summary>ECAPA-TDNN embedding референс-голоса (1024 float). Encoder транзиентный — освобождается сразу.</summary>
    public float[] ExtractSpeakerEmbedding(string wavPath)
    {
        // Сессия encoder'а живёт ровно на время извлечения embedding —
        // ~200-400 МБ ONNX + арена не висят весь срок пайплайна.
        using var encoder = new ElBruno.QwenTTS.VoiceCloning.Models.SpeakerEncoder(
            Path.Combine(_modelDir, "speaker_encoder.onnx"), _sessionFactory);
        return (float[])Invoke(EncodeFromWavMethod, encoder, [wavPath])!;
    }

    /// <summary>BPE-коды транскрипта референса для ICL-режима.</summary>
    public int[] EncodeRefText(string refTranscript) =>
        (int[])Invoke(_encodeText, _tokenizer, [refTranscript])!;

    /// <summary>
    /// Сегмент синтеза: токенизация → AR-декод с жёстким maxNewTokens → vocoder → float[] 24 кГц.
    /// Отмена действует внутри AR-цикла и vocoder (пакет проверяет ct), а не только
    /// при входе в Task.Run.
    /// </summary>
    public float[] Synthesize(string text, float[] speakerEmbedding, string language,
        int[]? refTokenIds, long[,,]? refAudioCodes, int maxNewTokens, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tokenIds = (int[])Invoke(_buildPrompt, _tokenizer,
            [text, "none", language, null!])!;

        long[,,] codes;
        if (refTokenIds is not null && refAudioCodes is not null)
        {
            codes = (long[,,])Invoke(_generateIcl, _languageModel,
                [tokenIds, speakerEmbedding, language, refTokenIds, refAudioCodes,
                 maxNewTokens, 0.9f, 50, 1.0f, 1.05f, ct])!;
        }
        else
        {
            codes = (long[,,])Invoke(_generate, _languageModel,
                [tokenIds, speakerEmbedding, language, maxNewTokens,
                 0.9f, 50, 1.0f, 1.05f, ct])!;
        }

        return (float[])Invoke(_decode, _vocoder, [codes, ct])!;
    }

    public void Dispose()
    {
        DisposeComponent(_languageModel);
        DisposeComponent(_vocoder);
        DisposeComponent(_embeddings);
        DisposeComponent(_tokenizer);
    }

    // ───────────────────── EmbeddingStore вручную ─────────────────────

    /// <summary>
    /// Собирает internal EmbeddingStore без вызова его конструктора: тот читает
    /// каждый .npy через byte[]-двойник (пик ~2,4 ГБ на text_embedding.npy).
    /// Здесь все таблицы заполняются построчно из MemoryMappedNpyReader —
    /// транзиентный мусор сводится к одной строке.
    /// Логика полей повторяет ctor пакета 1.11.0 один в один.
    /// </summary>
    private static object BuildEmbeddingStore(Type storeType, string modelDir)
    {
        var embeddingsDir = Path.Combine(modelDir, "embeddings");
        // config.json лежит ВНУТРИ embeddings\ (как в пакете: configPath =
        // Path.Combine(embeddingsDir, "config.json")) — подтверждено layout'ом кита.
        var configPath = Path.Combine(embeddingsDir, "config.json");
        var store = RuntimeHelpers.GetUninitializedObject(storeType);

        // Config — реальный ModelConfig пакета (internal): десериализуем тем же
        // System.Text.Json, что и ctor (не-generic overload принимает internal-тип).
        var configJson = File.ReadAllText(configPath);
        var cfg = JsonSerializer.Deserialize(configJson,
            RequiredPropertyType(storeType, "Config"))
            ?? throw new InvalidDataException("Failed to parse config.json");
        SetBackingField(store, "Config", cfg);

        // Матрицы эмбеддингов — построчно через mmap (без byte[]-двойника файла).
        var textEmbedding = ReadNpy2D(Path.Combine(embeddingsDir, "text_embedding.npy"));
        var fc1Weight = ReadNpy2D(Path.Combine(embeddingsDir, "text_projection_fc1_weight.npy"));
        var fc1Bias = ReadNpy1D(Path.Combine(embeddingsDir, "text_projection_fc1_bias.npy"));
        var fc2Weight = ReadNpy2D(Path.Combine(embeddingsDir, "text_projection_fc2_weight.npy"));
        var fc2Bias = ReadNpy1D(Path.Combine(embeddingsDir, "text_projection_fc2_bias.npy"));
        var talkerCodecEmbedding = ReadNpy2D(Path.Combine(embeddingsDir, "talker_codec_embedding.npy"));
        var cpCodecEmbeddings = new float[15][,];
        for (var i = 0; i < 15; i++)
            cpCodecEmbeddings[i] = ReadNpy2D(Path.Combine(embeddingsDir, $"cp_codec_embedding_{i}.npy"));

        var speakerIdsPath = Path.Combine(embeddingsDir, "speaker_ids.json");
        var speakerIds = JsonSerializer.Deserialize<Dictionary<string, int>>(
            File.ReadAllText(speakerIdsPath))
            ?? throw new InvalidDataException("Failed to parse speaker_ids.json");

        SetField(store, "_textEmbedding", textEmbedding);
        SetField(store, "_fc1Weight", fc1Weight);
        SetField(store, "_fc1Bias", fc1Bias);
        SetField(store, "_fc2Weight", fc2Weight);
        SetField(store, "_fc2Bias", fc2Bias);
        SetField(store, "_talkerCodecEmbedding", talkerCodecEmbedding);
        SetField(store, "_cpCodecEmbeddings", cpCodecEmbeddings);
        SetField(store, "_speakerIds", speakerIds);

        var textHiddenSize = textEmbedding.GetLength(1);
        var hiddenSize = fc2Weight.GetLength(0);
        var cpHiddenSize = cpCodecEmbeddings[0].GetLength(1);
        SetField(store, "_textHiddenSize", textHiddenSize);
        SetField(store, "_fc1OutSize", fc1Weight.GetLength(0));
        SetField(store, "_hiddenSize", hiddenSize);
        SetField(store, "_cpHiddenSize", cpHiddenSize);

        // Authoritative CP hidden_size: config.json > производное из массива (как у пакета).
        var cpCfgHidden = GetIntMember(GetMemberValue(cfg, "code_predictor"), "hidden_size");
        var cpModelHiddenSize = cpCfgHidden > 0 ? cpCfgHidden : cpHiddenSize;
        SetField(store, "_cpModelHiddenSize", cpModelHiddenSize);

        // CP-проекция (только 1.7B): файлы есть → грузим и прекомпьютим таблицы.
        var projWeightPath = Path.Combine(embeddingsDir, "cp_projection_weight.npy");
        var projBiasPath = Path.Combine(embeddingsDir, "cp_projection_bias.npy");
        if (File.Exists(projWeightPath) && File.Exists(projBiasPath))
        {
            var projWeight = ReadNpy2D(projWeightPath);
            var projBias = ReadNpy1D(projBiasPath);
            if (projWeight.GetLength(0) != projBias.Length)
                throw new InvalidDataException(
                    $"CP projection dimension mismatch: weight rows ({projWeight.GetLength(0)}) != bias length ({projBias.Length})");
            if (projWeight.GetLength(1) != hiddenSize)
                throw new InvalidDataException(
                    $"CP projection input mismatch: weight columns ({projWeight.GetLength(1)}) != hidden_size ({hiddenSize})");

            SetField(store, "_cpProjectionWeight", projWeight);
            SetField(store, "_cpProjectionBias", projBias);

            var projOutDim = projWeight.GetLength(0);
            var projectedCp = new float[15][,];
            for (var g = 0; g < 15; g++)
            {
                var vocab = cpCodecEmbeddings[g].GetLength(0);
                projectedCp[g] = new float[vocab, projOutDim];
                for (var t = 0; t < vocab; t++)
                    ProjectRow(projWeight, projBias, cpCodecEmbeddings[g], t, projectedCp[g], t);
            }
            var talkerVocab = talkerCodecEmbedding.GetLength(0);
            var projectedTalker = new float[talkerVocab, projOutDim];
            for (var t = 0; t < talkerVocab; t++)
                ProjectRow(projWeight, projBias, talkerCodecEmbedding, t, projectedTalker, t);

            SetField(store, "_projectedCpCodecEmbeddings", projectedCp);
            SetField(store, "_projectedTalkerCodecEmbedding", projectedTalker);
        }
        return store;
    }

    /// <summary>Строка t матрицы src × weight + bias → строка t в dst (CpProjection пакета: MatMul + bias, без SiLU).</summary>
    private static void ProjectRow(float[,] weight, float[] bias, float[,] src, int srcRow, float[,] dst, int dstRow)
    {
        var inDim = weight.GetLength(1);
        var outDim = weight.GetLength(0);
        for (var i = 0; i < outDim; i++)
        {
            var acc = 0f;
            for (var j = 0; j < inDim; j++)
                acc += weight[i, j] * src[srcRow, j];
            dst[dstRow, i] = acc + bias[i];
        }
    }

    private static float[,] ReadNpy2D(string path)
    {
        using var r = MemoryMappedNpyReader.Open(path);
        return r.ReadAllFloat2D();
    }

    private static float[] ReadNpy1D(string path)
    {
        using var r = MemoryMappedNpyReader.Open(path);
        return r.ReadAllFlat();
    }

    // ───────────────────── reflection helpers ─────────────────────

    private static Type RequiredType(Assembly asm, string name) =>
        asm.GetType(name)
        ?? throw new InvalidOperationException(
            $"ElBruno.QwenTTS 1.11.0 API изменился: тип {name} не найден.");

    private static Type RequiredPropertyType(object instanceOrType, string propName)
    {
        var t = instanceOrType as Type ?? instanceOrType.GetType();
        var p = t.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                $"ElBruno.QwenTTS 1.11.0 API изменился: свойство {t.Name}.{propName} не найдено.");
        return p.PropertyType;
    }

    private static void SetBackingField(object target, string propName, object? value) =>
        SetField(target, $"<{propName}>k__BackingField", value);

    private static void SetField(object target, string fieldName, object? value)
    {
        var f = target.GetType().GetField(fieldName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                $"ElBruno.QwenTTS 1.11.0 API изменился: поле {target.GetType().Name}.{fieldName} не найдено.");
        f.SetValue(target, value);
    }

    private static object? GetMemberValue(object instance, string name)
    {
        var t = instance.GetType();
        var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (p is not null) return p.GetValue(instance);
        var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return f?.GetValue(instance);
    }

    private static int GetIntMember(object? instance, string name) =>
        instance is null ? 0 : Convert.ToInt32(GetMemberValue(instance, name) ?? 0);

    private static void DisposeComponent(object? component)
    {
        try { (component as IDisposable)?.Dispose(); }
        catch { /* полуинициализированный компонент — не маскируем исходный сбой */ }
    }

    private static MethodInfo RequiredMethod(Type type, string name, Type[] args)
    {
        var m = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, types: args, modifiers: null);
        if (m is null)
            throw new InvalidOperationException(
                $"ElBruno.QwenTTS 1.11.0 API изменился: метод {type.Name}.{name}({args.Length} арг.) не найден.");
        return m;
    }

    private static object? Invoke(MethodInfo m, object target, object?[] args)
    {
        try
        {
            return m.Invoke(target, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
