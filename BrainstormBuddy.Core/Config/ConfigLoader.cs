using BrainstormBuddy.Ai;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Core.Speaker;
using BrainstormBuddy.Services;
using BrainstormBuddy.Tools.Impl;
using BrainstormBuddy.WebSearch;

namespace BrainstormBuddy.Config;

public class ConfigLoader
{
    // Текущая версия схемы конфига. Повышать при смене дефолтов/структуры — тогда
    // старые конфиги пройдут миграцию (чистка dev-остатков, дедуп пресетов и т.п.).
    // Схема 17 (BB-2.62): чистые установки получают дефолтный файловый корень
    // Documents\BrainstormBuddy\Workspace; FileRoots существующих конфигов миграция
    // сознательно НЕ меняет (пустой список = явный запрет файловых инструментов).
    // Схема 18 (BB-089): настройки XMLStock без реквизитов, по умолчанию платный поиск выключен.
    public const int CurrentSchemaVersion = 18;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object SaveGate = new();
    private readonly string _configPath;
    private readonly LoggingService _logger;

    public ConfigLoader(string configPath, LoggingService logger)
    {
        _configPath = configPath;
        _logger = logger;
    }

    public AppConfig Load()
    {
        _logger.Debug($"ConfigLoader.Load: path={_configPath}", "Config");
        try
        {
            if (!File.Exists(_configPath))
            {
                _logger.Info($"Config not found → creating defaults", "Config");
                var defaults = CreateDefaults();
                var profileDir = Path.GetDirectoryName(Path.GetFullPath(_configPath))!;
                defaults.Ui.FirstChatWelcomePending = !File.Exists(_configPath + ".bak")
                    && !File.Exists(Path.Combine(profileDir, "memory.db"))
                    && !Directory.Exists(Path.Combine(profileDir, "meetings"));
                // BB-2.62: единственный дефолтный корень — только у нового профиля.
                // BUDDY_DATA_DIR и каталог данных приложения сюда не подмешиваются.
                var workspace = DefaultWorkspaceFileRoot();
                if (workspace != null)
                {
                    try
                    {
                        Directory.CreateDirectory(workspace);
                        if (FileRootsGuard.NormalizeRoot(workspace) == workspace)
                            defaults.BuddyTools.FileRoots = new List<string> { workspace };
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { _logger.Warn($"Workspace root unavailable ({ex.GetType().Name})", "Config"); }
                }
                Validate(defaults);
                Save(defaults);
                return defaults;
            }

            var fileInfo = new FileInfo(_configPath);
            _logger.Debug($"Reading config: {fileInfo.Length} bytes, modified {fileInfo.LastWriteTime:yyyy-MM-dd HH:mm:ss}", "Config");

            var json = File.ReadAllText(_configPath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (config == null)
            {
                _logger.Warn("Config deserialized to null → using defaults", "Config");
                return CreateDefaults();
            }

            Validate(config);

            // Легаси "native" = GigaAM v2, который удалён из кода — прозрачно мигрируем
            // в "native3" (v3), иначе локальный STT молча ушёл бы в remote.
            bool migratedSttEngine = false;
            if (string.Equals(config.Audio.SttEngine, "native", StringComparison.OrdinalIgnoreCase))
            {
                config.Audio.SttEngine = "native3";
                migratedSttEngine = true;
                _logger.Info("Config migration: Audio.SttEngine \"native\" (GigaAM v2, удалён) → \"native3\" (GigaAM v3)", "Config");
            }

            // Миграция старых конфигов (ручные сборки без версии): чистка dev-остатков STT,
            // дедуп пресетов, сброс висячего активного пресета. Резюме/пресеты/ключи сохраняются.
            if (config.SchemaVersion < CurrentSchemaVersion || migratedSttEngine)
            {
                if (config.SchemaVersion < CurrentSchemaVersion) Migrate(config);
                Save(config);
            }

            _logger.Debug("Config validated OK", "Config");
            return config;
        }
        catch (JsonException ex)
        {
            _logger.Error($"Invalid config JSON: {ex.Message}. Falling back to defaults", ex, "Config");
            return CreateDefaults();
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to load config: {ex.Message}", ex, "Config");
            return CreateDefaults();
        }
    }

    /// <summary>Persist the displayed folder before making it available to tool workers.</summary>
    public void SaveFileRootGrant(AppConfig config, string folder)
    {
        lock (SaveGate)
        {
            if (FileAccessConsent.SuggestRoot(folder, directoryOperand: true) != folder)
                throw new IOException("The displayed folder is no longer safe to grant.");
            var roots = config.BuddyTools.FileRoots;
            if (roots.Contains(folder, StringComparer.Ordinal)) return;
            WriteFileRoots(config, [.. roots, folder]);
        }
    }

    /// <summary>Save the settings editor's snapshot, retaining folder grants made while it was open.
    /// Publish any draft owner consent only after the write succeeds.</summary>
    public void SaveFileRootEdits(AppConfig config, IReadOnlyList<string> original, IReadOnlyList<string> edited,
        bool? allowAllMainChatTools = null, XmlStockSettings? xmlStock = null)
    {
        lock (SaveGate)
        {
            var comparer = StringComparer.Ordinal;
            var before = original.ToHashSet(comparer);
            var current = config.BuddyTools.FileRoots.ToHashSet(comparer);
            var merged = edited.Where(root => !before.Contains(root) || current.Contains(root))
                .Union(config.BuddyTools.FileRoots.Where(root => !before.Contains(root)), comparer).ToList();
            WriteFileRoots(config, merged, allowAllMainChatTools, xmlStock);
        }
    }

    private void WriteFileRoots(AppConfig config, List<string> roots, bool? allowAllMainChatTools = null,
        XmlStockSettings? xmlStock = null)
    {
        var snapshot = JsonSerializer.SerializeToNode(config, JsonOptions)!;
        var buddyTools = snapshot[nameof(AppConfig.BuddyTools)]!;
        buddyTools[nameof(BuddyToolsConfig.FileRoots)] = JsonSerializer.SerializeToNode(roots);
        // Keep the owner's draft out of the live policy until the snapshot has been written.
        if (allowAllMainChatTools is bool consent)
            buddyTools[nameof(BuddyToolsConfig.AllowAllMainChatTools)] = consent;
        xmlStock = xmlStock?.Normalize();
        if (xmlStock != null)
            snapshot[nameof(AppConfig.XmlStock)] = JsonSerializer.SerializeToNode(xmlStock, JsonOptions);
        WriteConfig(snapshot.ToJsonString(JsonOptions));
        config.BuddyTools.FileRoots = roots;
        if (allowAllMainChatTools is bool savedConsent)
            config.BuddyTools.AllowAllMainChatTools = savedConsent;
        if (xmlStock != null) config.XmlStock = xmlStock;
    }

    /// <summary>Persist only the web-search preferences; do not apply other open settings drafts.</summary>
    public void SaveXmlStockSettings(AppConfig config, XmlStockSettings settings)
    {
        lock (SaveGate)
        {
            var document = JsonNode.Parse(File.ReadAllText(_configPath),
                new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
                ?? throw new JsonException("Invalid configuration object");
            var validated = settings.Normalize();
            document[nameof(AppConfig.XmlStock)] = JsonSerializer.SerializeToNode(validated, JsonOptions);
            WriteConfig(document.ToJsonString(JsonOptions));
            config.XmlStock = validated;
        }
    }

    /// <summary>
    /// Persist a narrow «always allow» grant from an approval card:
    /// ToolOverrides[actor:stableId] = "AllowAll". Grant is per displayed actor
    /// and tool — no group/global widening; revocable in the permission editor
    /// (Settings → Permissions → tool overrides). Non-actor-prefixed or
    /// malformed keys are rejected so no silent authority expansion is written.
    /// </summary>
    public void SaveToolPolicyGrant(AppConfig config, string overrideKey)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (SaveGate)
        {
            var key = (overrideKey ?? "").Trim();
            var colon = key.IndexOf(':');
            if (colon <= 0 || colon == key.Length - 1)
                throw new ArgumentException("Grant key must be \"Actor:stableId\".", nameof(overrideKey));
            var actor = key[..colon];
            if (!string.Equals(actor, "Voice", StringComparison.Ordinal)
                && !string.Equals(actor, "MainLlm", StringComparison.Ordinal))
                throw new ArgumentException("Grant actor must be Voice or MainLlm.", nameof(overrideKey));
            var suffix = key[(colon + 1)..];
            foreach (var ch in suffix)
                if (!(char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-'))
                    throw new ArgumentException("Grant key contains unsafe characters.", nameof(overrideKey));
            config.BuddyTools ??= new BuddyToolsConfig();
            var merged = new Dictionary<string, string>(
                config.BuddyTools.ToolOverrides ?? new Dictionary<string, string>());
            merged[key] = "AllowAll";
            WriteToolOverrides(config, merged);
        }
    }

    private void WriteToolOverrides(AppConfig config, Dictionary<string, string> overrides)
    {
        var snapshot = JsonSerializer.SerializeToNode(config, JsonOptions)!;
        snapshot[nameof(config.BuddyTools)]![nameof(config.BuddyTools.ToolOverrides)] =
            JsonSerializer.SerializeToNode(overrides);
        WriteConfig(snapshot.ToJsonString(JsonOptions));
        config.BuddyTools.ToolOverrides = overrides;
    }

    /// <summary>Save the immediate window preference without committing other settings edits.</summary>
    public void SaveAlwaysOnTop(AppConfig config, bool enabled)
    {
        lock (SaveGate)
        {
            var persisted = File.Exists(_configPath)
                ? JsonNode.Parse(File.ReadAllText(_configPath), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
                    ?? throw new JsonException("Invalid configuration object")
                : JsonSerializer.SerializeToNode(config, JsonOptions)!.AsObject();
            if (persisted[nameof(AppConfig.Ui)] is not JsonObject ui)
                persisted[nameof(AppConfig.Ui)] = ui = new JsonObject();
            ui[nameof(UiConfig.AlwaysOnTop)] = enabled;
            WriteConfig(persisted.ToJsonString(JsonOptions));
            config.Ui.AlwaysOnTop = enabled;
        }
    }

    /// <summary>Commit only the assistant's validated fields. Do not save unrelated settings drafts or replace the live config.</summary>
    public void SaveAssistantSettings(AppConfig config, IReadOnlyDictionary<string, string> updates)
    {
        lock (SaveGate)
        {
            if (!config.BuddyTools.AllowAssistantSettingsChanges)
                throw new UnauthorizedAccessException("Assistant settings changes are disabled.");
            var changes = new List<(SafeConfigField Field, object? Value)>(updates.Count);
            foreach (var (key, raw) in updates)
            {
                var spec = SelfConfigSafeSettings.SpecFor(key);
                if (spec == null || !SelfConfigSecurityPolicy.IsAllowedSettingKey(key))
                    throw new ArgumentException("Not an editable setting: " + key);
                if (!SelfConfigSafeSettings.TryNormalizeValue(key, raw, out var value, out var error))
                    throw new ArgumentException(error);
                changes.Add((spec.Field, spec.StorageValue(value)));
            }
            if (changes.Count == 0) return;
            var document = JsonNode.Parse(File.ReadAllText(_configPath), new JsonNodeOptions { PropertyNameCaseInsensitive = true })
                as JsonObject ?? throw new JsonException("Invalid configuration object");
            foreach (var (field, value) in changes) field.Set(document, value);
            WriteConfig(document.ToJsonString(JsonOptions));
            foreach (var (field, value) in changes) field.Set(config, value);
        }
    }

    public void Save(AppConfig config)
    {
        lock (SaveGate) WriteConfig(JsonSerializer.Serialize(config, JsonOptions));
    }

    private void WriteConfig(string json)
    {
        _logger.Debug($"ConfigLoader.Save: path={_configPath}", "Config");
        try
        {
            var dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                _logger.Debug($"Created directory: {dir}", "Config");
            }

            var temporary = _configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, json);
                if (File.Exists(_configPath)) File.Replace(temporary, _configPath, _configPath + ".bak");
                else File.Move(temporary, _configPath);
            }
            finally { File.Delete(temporary); }
            _logger.Info($"Config saved: {json.Length} chars", "Config");
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to save config: {ex.Message}", ex, "Config");
            throw;
        }
    }

    private static AppConfig CreateDefaults() => new() { SchemaVersion = CurrentSchemaVersion };

    /// <summary>
    /// Каноническая папка пользовательских файлов: Documents\BrainstormBuddy\Workspace.
    /// Зависит ТОЛЬКО от папки «Мои документы» (KnownFolder, OneDrive-aware),
    /// BUDDY_DATA_DIR и профиль приложения на неё не влияют — каталог данных
    /// изолирован от корней file.* (и без того закрыт IsProtectedPath).
    /// null — документы недоступны, корень не сидируем.
    /// </summary>
    internal static string? DefaultWorkspaceFileRoot()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(docs)) return null;
        try
        {
            return FileRootsGuard.NormalizeRoot(Path.Combine(docs, "BrainstormBuddy", "Workspace"));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // Миграция конфига старой версии к текущей схеме. НЕ трогает резюме, ключи и тексты пресетов —
    // только чистит устаревшие dev-значения и приводит структуру к актуальной.
    private void Migrate(AppConfig c)
    {
        _logger.Info($"Config migration: schema {c.SchemaVersion} → {CurrentSchemaVersion}", "Config");

        // 1) Dev-остаток STT: модель «t-one» из ранних dev-сборок — на чужой машине
        //    висит недоступным сервером (STT-шторм «task canceled»). По URL не судим:
        //    у пользователя может быть свой легитимный LAN-STT.
        if (string.Equals(c.Api.SttModel, "t-one", StringComparison.OrdinalIgnoreCase))
        {
            _logger.Warn($"Migration: чищу dev-STT (url={c.Api.SttBaseUrl}, model={c.Api.SttModel})", "Config");
            c.Api.SttBaseUrl = string.Empty;   // пусто → возьмётся адрес LLM
            c.Api.SttModel = "whisper-1";
        }

        // 2) Дедуп пресетов по имени (точные дубли от старых миграций).
        if (c.Advanced.SystemPromptPresets is { Count: > 0 })
        {
            var seen = new HashSet<string>();
            var deduped = c.Advanced.SystemPromptPresets.Where(p => p != null && seen.Add(p.Name)).ToList();
            if (deduped.Count != c.Advanced.SystemPromptPresets.Count)
                _logger.Warn($"Migration: дедуп пресетов {c.Advanced.SystemPromptPresets.Count} → {deduped.Count}", "Config");
            c.Advanced.SystemPromptPresets = deduped;
        }

        // Схема 16 (BB-081): встроенные пресеты промпта дополняются общим контрактом
        // источников/Omni + появляется новый пресет «ИИ-ассистент» (дефолт новых
        // профилей — он первый в списке). Сидирование мягкое: отсутствующий пресет
        // вставляется в каноническую позицию после ближайшего предка без смены
        // выбора; обновление текста — только если хранящийся контент равен СТАРОМУ
        // встроенному дефолту (пользовательская правка не перезаписывается никогда).
        // Выполняется ДО шага 3: висячий ActiveSystemPromptName должен проверяться
        // по уже досеянному списку, иначе выбор, резолвящийся встроенным пресетом,
        // ошибочно сбрасывался бы. Осознанный выбор пресета и правки текста не трогаем.
        if (c.SchemaVersion < 16)
        {
            c.Advanced.SystemPromptPresets ??= new List<NamedPrompt>();
            SettingsViewModel.EnsureBuiltinPromptPresets(c.Advanced.SystemPromptPresets);

            // Нетронутый профиль (ни разу не выбирал пресет И текст — заводской
            // дефолт/пуст) получает активным «ИИ-ассистент» — дефолт новых
            // профилей. Пользовательский текст и осознанный выбор не трогаем.
            if (string.IsNullOrEmpty(c.Advanced.ActiveSystemPromptName)
                && (string.IsNullOrWhiteSpace(c.Advanced.SystemPrompt)
                    || string.Equals(c.Advanced.SystemPrompt, AdvancedConfig.DefaultSystemPrompt, StringComparison.Ordinal))
                && c.Advanced.SystemPromptPresets.FirstOrDefault(
                       p => p.Name == SettingsViewModel.AssistantPresetName) is { } assistant)
            {
                c.Advanced.ActiveSystemPromptName = assistant.Name;
                c.Advanced.SystemPrompt = assistant.Content;
            }

            // Освежение активного текста: если выбран встроенный пресет, а
            // сохранённый SystemPrompt в точности равен любой канонической
            // редакции этого пресета — подтягиваем актуальную (контракт Omni,
            // правки текста). Любое расхождение = правка пользователя → не
            // трогаем, даже если активный пресет встроенный.
            if (!string.IsNullOrEmpty(c.Advanced.ActiveSystemPromptName)
                && SettingsViewModel.TryGetBuiltinPromptEditions(
                       c.Advanced.ActiveSystemPromptName, out var canon, out var legacy)
                && (string.Equals(c.Advanced.SystemPrompt, canon, StringComparison.Ordinal)
                    || string.Equals(c.Advanced.SystemPrompt, legacy, StringComparison.Ordinal)))
            {
                c.Advanced.SystemPrompt = canon!;
            }
        }

        // 3) Активный пресет указывает на несуществующий → сброс на дефолт (первый в списке).
        if (!string.IsNullOrEmpty(c.Advanced.ActiveSystemPromptName) &&
            c.Advanced.SystemPromptPresets.All(p => p.Name != c.Advanced.ActiveSystemPromptName))
        {
            _logger.Warn($"Migration: активный пресет '{c.Advanced.ActiveSystemPromptName}' не найден → сброс", "Config");
            c.Advanced.ActiveSystemPromptName = string.Empty;
        }

        // 4) Мульти-агенты по умолчанию ВЫКЛючены у ВСЕХ (требование владельца продукта):
        //    экспериментальный режим, который на старых конфигах мог остаться включённым.
        //    Разово выключаем при миграции; кто хочет — включит галочкой в Настройках → Агенты
        //    (она рабочая и применяется на лету).
        if (c.MultiAgent.Enabled)
        {
            _logger.Info("Migration: мульти-агент был включён → выключаю (дефолт для всех — выкл)", "Config");
            c.MultiAgent.Enabled = false;
        }

        // 5) Агрессивные дефолты эндпойнтинга глушили нормальную/тихую речь: MinSpeech=2000мс
        //    отбрасывал реплики короче 2с (частая причина «STT перестал распознавать»), Silence=4с.
        //    Приводим к новым разумным дефолтам ТОЛЬКО если стоят старые дефолтные значения
        //    (кастомную настройку юзера не трогаем).
        if (c.Audio.MinSpeechMs == 2000)
        {
            _logger.Info("Migration: MinSpeechMs 2000 → 400 (2с отбрасывал короткую/тихую речь)", "Config");
            c.Audio.MinSpeechMs = 400;
        }
        if (Math.Abs(c.Audio.SilenceSeconds - 4.0) < 0.001)
        {
            _logger.Info("Migration: SilenceSeconds 4.0 → 1.8", "Config");
            c.Audio.SilenceSeconds = 1.8;
        }

        // 6) Схема 5: авто-калибровка порога — ВЫКЛ у всех (решение владельца по живым замерам:
        //    на обычных микрофонах шум ~0, ручной порог предсказуемее). Порог: старый дефолт
        //    0.01 → актуальный дефолт 0.004 (выше шумового пола, ловит тихую речь/видео);
        //    кастомное значение юзера не трогаем.
        if (c.SchemaVersion < 5)
        {
            if (c.Audio.AutoCalibrateThreshold)
            {
                _logger.Info("Migration: авто-калибровка порога была включена → выключаю (дефолт для всех — выкл)", "Config");
                c.Audio.AutoCalibrateThreshold = false;
            }
            if (Math.Abs(c.Audio.RmsThreshold - 0.01) < 1e-9)
            {
                _logger.Info("Migration: RmsThreshold 0.01 (старый дефолт) → 0.004", "Config");
                c.Audio.RmsThreshold = 0.004;
            }
        }

        // 7) Схема 6: появился реестр LLM-провайдеров — бэкфиллим ProviderId по старому
        //    BaseUrl, чтобы профиль (заголовки/пути) подобрался без ручной правки.
        if (string.IsNullOrWhiteSpace(c.Api.ProviderId))
        {
            c.Api.ProviderId = LlmProviderRegistry.InferProviderId(c.Api.BaseUrl);
            _logger.Info($"Migration: ProviderId пуст → вывели по BaseUrl: '{c.Api.ProviderId}' ({c.Api.BaseUrl})", "Config");
        }

        // 8) Схема 7 (2.16.0): ScreenOcr.Enabled разделён на «фича доступна» (Enabled) и
        //    «фоновое слежение» (AutoWatchEnabled, дефолт false). У пользователей со
        //    включённым OCR авто-слежение РАБОТАЛО — не глушим его апгрейдом:
        //    поднимаем AutoWatch для старых конфигов с Enabled=true. Новые установки
        //    получают честный дефолт false (включается галочкой в «Экран OCR»).
        if (c.SchemaVersion < 7 && c.ScreenOcr.Enabled && !c.ScreenOcr.AutoWatchEnabled)
        {
            _logger.Info("Migration: ScreenOcr.Enabled=true → AutoWatchEnabled=true (раньше слежение было неотделимо)", "Config");
            c.ScreenOcr.AutoWatchEnabled = true;
        }
        // 9) Схема 8 (2.16.1): лимит ответа и память «из коробки» должны дойти до
        //    СУЩЕСТВУЮЩИХ конфигов, а не только до чистых установок. Меняем ТОЛЬКО
        //    старые дефолтные значения — кастомные настройки юзера не трогаем.
        if (c.SchemaVersion < 8)
        {
            // Старый дефолт 180 рвал ответы на полуслове (finish_reason=length в
            // логах 2026-10-08). Кастомный лимит (больше/меньше) — оставляем.
            if (c.Advanced.MaxResponseTokens == 180)
            {
                _logger.Info("Migration: MaxResponseTokens 180 → 400 (старый дефолт обрезал ответы)", "Config");
                c.Advanced.MaxResponseTokens = 400;
            }
            // Память «из коробки»: у конфигов эпохи ≤2.15 Enabled=false и
            // EmbeddingsMode="disabled" лежали как ДЕФОЛТЫ (юзер их не ставил) —
            // после апгрейда память оставалась мёртвой ровно из-за этого. Поднимаем;
            // кто осознанно выключил — выключит галочкой, это один клик.
            if (!c.Memory.Enabled)
            {
                _logger.Info("Migration: Memory.Enabled=false (старый дефолт) → true — память из коробки", "Config");
                c.Memory.Enabled = true;
            }
            if (string.Equals(c.Memory.EmbeddingsMode, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Info("Migration: EmbeddingsMode=disabled → local (e5: в Full бандлится, в Lite качается по кнопке)", "Config");
                c.Memory.EmbeddingsMode = "local";
            }
        }

        // 10) Схема 9 (2.17.0): память «из коробки» включает и чтение, и запись по
        //    умолчанию — у старых конфигов DefaultUseMemory/DefaultWriteMemory могли
        //    остаться false из эпохи до 2.16. Поднимаем false → true (кастомный true
        //    не трогаем). CooldownSec OCR стал double: допустимый диапазон 0.3–30 с,
        //    выходящие значения зажимаем.
        if (c.SchemaVersion < 9)
        {
            if (!c.Memory.DefaultUseMemory)
            {
                _logger.Info("Migration: DefaultUseMemory=false → true (память читает прошлые встречи)", "Config");
                c.Memory.DefaultUseMemory = true;
            }
            if (!c.Memory.DefaultWriteMemory)
            {
                _logger.Info("Migration: DefaultWriteMemory=false → true (память пишет новые встречи)", "Config");
                c.Memory.DefaultWriteMemory = true;
            }
            if (c.ScreenOcr.CooldownSec > 30)
            {
                _logger.Info($"Migration: ScreenOcr.CooldownSec {c.ScreenOcr.CooldownSec} → 30 (допустимый диапазон 0.3-30)", "Config");
                c.ScreenOcr.CooldownSec = 30;
            }
            else if (c.ScreenOcr.CooldownSec < 0.3)
            {
                _logger.Info($"Migration: ScreenOcr.CooldownSec {c.ScreenOcr.CooldownSec} → 0.3 (допустимый диапазон 0.3-30)", "Config");
                c.ScreenOcr.CooldownSec = 0.3;
            }
        }

        // schema 10 (2.18.0): новые дефолты «из коробки» — стриминг, шрифт 12,
        // диаризация. Меняем только точные старые дефолтные значения, чтобы не
        // переопределять осознанный кастом.
        if (c.SchemaVersion < 10)
        {
            if (!c.Advanced.StreamLlmAnswers)
            {
                _logger.Info("Migration: StreamLlmAnswers=false → true (2.18.0: стриминг по умолчанию)", "Config");
                c.Advanced.StreamLlmAnswers = true;
            }
            if (c.Ui.FontSize == 17)
            {
                _logger.Info("Migration: Ui.FontSize 17 → 12 (2.18.0: компактный дефолт)", "Config");
                c.Ui.FontSize = 12;
            }
            if (!c.SpeakerDiarization.Enabled)
            {
                _logger.Info("Migration: SpeakerDiarization.Enabled=false → true (2.18.0: диаризация по умолчанию)", "Config");
                c.SpeakerDiarization.Enabled = true;
            }
        }

        // Схема 11: дефолт лимита ответа поднят до 10000 (владелец: обычный чат и
        // вопросы по документу должны получать видимый ответ без ручной настройки;
        // 1500 не хватало reasoning-моделям — видимый ответ рвался finish=length).
        // Переписываем ТОЛЬКО известные прежние дефолты (180 → 400 → 1500 по
        // версиям); кастомные значения юзера (3500 и т.п.) не трогаем.
        if (c.SchemaVersion < 11)
        {
            if (c.Advanced.MaxResponseTokens is 180 or 400 or 1500)
            {
                _logger.Info($"Migration: Advanced.MaxResponseTokens {c.Advanced.MaxResponseTokens} -> 10000 (стандартный лимит ответа)", "Config");
                c.Advanced.MaxResponseTokens = 10000;
            }
        }

        // Схема 12 (требование владельца 2026-10-12): стандартный бюджет ответа
        // поднят до 25000. Переписываем ТОЛЬКО известные прежние дефолты —
        // включая 10000 из схемы 11 и 4096, который лежал в сохранённых конфигах
        // (лог app.1.log 12:12:31 — запрос уходил с maxTokens=4096); кастомное
        // значение юзера (8000 и т.п.) не трогаем.
        if (c.SchemaVersion < 12)
        {
            if (c.Advanced.MaxResponseTokens is 1500 or 4096 or 10000)
            {
                _logger.Info($"Migration: Advanced.MaxResponseTokens {c.Advanced.MaxResponseTokens} -> 25000 (стандартный бюджет ответа)", "Config");
                c.Advanced.MaxResponseTokens = 25000;
            }
        }

        // Схема 13: появился отдельный ключ внешнего STT (Api.SttApiKey) — до этого
        // STT-запросы уходили с LLM-ключом (ApiKey). Переносим ключ один раз и
        // ТОЛЬКО когда эффективный адрес STT совпадает с LLM (пустой SttBaseUrl
        // значит «тот же, что у LLM» — OpenAiClient фолбэкает на BaseUrl): для
        // другого адреса чужой ключ не копируем, STT идёт без авторизации, пока
        // юзер не впишет ключ. Пустой/неоднозначный адрес — без копирования
        // (не гадаем). Ключей в лог не пишем — только факт наличия.
        if (c.SchemaVersion < 13 && string.IsNullOrEmpty(c.Api.SttApiKey))
        {
            var llmUrl = ApiConfig.NormalizeEndpointUrl(c.Api.BaseUrl);
            var sttUrl = ApiConfig.NormalizeEndpointUrl(
                string.IsNullOrWhiteSpace(c.Api.SttBaseUrl) ? c.Api.BaseUrl : c.Api.SttBaseUrl);
            if (llmUrl.Length > 0 && string.Equals(sttUrl, llmUrl, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(c.Api.ApiKey))
                {
                    c.Api.SttApiKey = c.Api.ApiKey;
                    _logger.Info("Migration: SttApiKey заполнен из ApiKey (адрес STT совпадает с LLM)", "Config");
                }
            }
            else if (sttUrl.Length > 0 && !string.IsNullOrEmpty(c.Api.ApiKey))
            {
                _logger.Warn($"Migration: адрес STT ({c.Api.SttBaseUrl}) отличается от LLM — " +
                    "SttApiKey оставлен пустым, укажите ключ внешнего STT в настройках", "Config");
            }
        }

        // Схема 14 (2.43.0): голосовой режим Cloud Omni (Config.Voice + Hotkeys.ToggleVoiceWindow).
        // ВАЖНО: VoiceApiKey полностью изолирован — НЕ копируем туда ApiKey/SttApiKey автоматически
        // и не перезаписываем существующие ключи пользователя.
        if (c.SchemaVersion < 14)
        {
            c.Voice ??= new VoiceConfig();
            if (string.IsNullOrWhiteSpace(c.Hotkeys.ToggleVoiceWindow))
                c.Hotkeys.ToggleVoiceWindow = "Ctrl+Shift+V";
            _logger.Info("Migration: инициализирована секция Voice (схема 14, VoiceApiKey изолирован)", "Config");
        }

        // Схема 15 (BB-079): секция единой системы инструментов Voice/Main LLM.
        // Создаём ТОЛЬКО при отсутствии — мигрированные конфиги получают AskEach-дефолты
        // и НИКОГДА не AllowAll. Существующие значения (в т.ч. осознанные в файле)
        // не переписываем; ключи/URL из других секций сюда не копируем вообще.
        if (c.SchemaVersion < 15)
        {
            c.BuddyTools ??= new BuddyToolsConfig();
        }
        c.SchemaVersion = CurrentSchemaVersion;
    }

    private void Validate(AppConfig config)
    {
        // System.Text.Json присваивает null явным «"Section": null» в JSON — раньше
        // первая же null-секция роняла Validate/миграцию (NRE), общий catch отдавал
        // CreateDefaults() и терял ВЕСЬ конфиг (ключи, резюме, пресеты). Теперь
        // восстанавливаем только отсутствующие секции дефолтами, остальное сохраняем.
        config.Api ??= new ApiConfig();
        config.Audio ??= new AudioConfig();
        config.Ui ??= new UiConfig();
        config.Hotkeys ??= new HotkeysConfig();
        config.LocalStt ??= new LocalSttConfig();
        config.Advanced ??= new AdvancedConfig();
        config.MultiAgent ??= new MultiAgentConfig();
        config.Logging ??= new LoggingConfig();
        config.Karaoke ??= new KaraokeConfig();
        config.ScreenOcr ??= new ScreenOcrConfig();
        config.Memory ??= new MemoryConfig();
        config.SpeakerDiarization ??= new SpeakerDiarizationConfig();
        config.Mcp ??= new McpConfig();
        config.Images ??= new ImageConfig();
        config.Attachments ??= new AttachmentsConfig();
        config.Voice ??= new VoiceConfig();
        config.BuddyTools ??= new BuddyToolsConfig();
        config.XmlStock = (config.XmlStock ?? new XmlStockSettings()).Normalize();
        // Вложенные коллекции/объекты: тоже приходят null из явного JSON-null
        // (поля с инициализаторами null НЕ заменяют — десериализатор затирает их).
        config.Api.CustomProviders ??= new List<LlmProviderProfile>();
        config.Advanced.SystemPromptPresets ??= new List<NamedPrompt>();
        config.MultiAgent.Scenarios ??= new List<ScenarioConfig>();
        config.MultiAgent.UserProfile ??= new UserProfile();
        config.MultiAgent.UserProfile.Cases ??= new List<string>();
        config.MultiAgent.UserProfile.TechnicalSkills ??= new List<string>();
        config.MultiAgent.UserProfile.SoftSkills ??= new List<string>();
        config.MultiAgent.UserProfile.CannotDo ??= "";
        config.Mcp.Connections ??= new List<McpConnectionEntry>();
        config.Mcp.OutgoingServers ??= new List<McpOutgoingServer>();
        config.Attachments.PickerWindow ??= new WindowGeometryConfig();
        config.Voice.Window ??= new WindowGeometryConfig();
        config.Voice.Local ??= new VoiceLocalConfig();
        config.Voice.BaseUrl ??= "";
        config.Voice.VoiceApiKey ??= "";
        var bt = config.BuddyTools;
        bt.GroupOverrides ??= new Dictionary<string, string>();
        bt.ToolOverrides ??= new Dictionary<string, string>();
        bt.FileRoots ??= new List<string>();
        bt.VoiceCommands ??= new List<BuddyVoiceCommand>();

        // Null-записи внутри коллекций и null-поля элементов: STJ допускает
        // [null] / "Name": null в JSON — без чистки досев сценариев ниже ловил
        // NRE (s.Id), а SettingsViewModel/AgentOrchestrator падали на p.Name /
        // a.SystemPrompt. Чистим всегда (не только при миграции): уже
        // мигрированный конфиг с такими записями Migrate не прогоняется.
        config.Advanced.SystemPromptPresets.RemoveAll(p => p == null);
        foreach (var p in config.Advanced.SystemPromptPresets)
        {
            p.Name ??= "";
            p.Content ??= "";
        }
        config.MultiAgent.Scenarios.RemoveAll(s => s == null);
        var agentDefaults = new AgentConfig(); // инициализаторы = канонические дефолты
        foreach (var s in config.MultiAgent.Scenarios)
        {
            s.Id ??= "";
            s.Name ??= "";
            s.Agents ??= new List<AgentConfig>();
            s.Agents.RemoveAll(a => a == null);
            foreach (var a in s.Agents)
            {
                a.Id ??= "";
                a.Name ??= "";
                a.SystemPrompt ??= "";
                a.Color ??= agentDefaults.Color;
                a.Tone ??= agentDefaults.Tone;
                a.Style ??= agentDefaults.Style;
                a.Language ??= agentDefaults.Language;
                a.ExtraInstructions ??= agentDefaults.ExtraInstructions;
            }
        }

        var builtinScenarios = MultiAgentConfig.BuiltinScenarios();
        if (config.MultiAgent.Scenarios.Count == 0)
        {
            // Пустые сценарии = мульти-агенты молча не работают (ProcessAsync вернёт []).
            // Досеиваем ТОЛЬКО список: Enabled/ActiveScenarioId/UserProfile — выбор
            // пользователя из JSON, их сохраняем (раньше CreateDefaults сбрасывал
            // их на дефолты; висячий Id кастомного сценария даёт null-разрешение,
            // как при удалённом сценарии — осознанно не угадываем).
            _logger.Warn("MultiAgent.Scenarios empty → filling defaults (7 scenarios)", "Config");
            config.MultiAgent.Scenarios = builtinScenarios;
        }
        else
        {
            // Старым конфигам доезжают новые встроенные сценарии (BB-081: «ИИ-ассистент»),
            // в каноничной позиции после ближайшего существующего предка.
            for (var i = 0; i < builtinScenarios.Count; i++)
            {
                if (config.MultiAgent.Scenarios.Any(s => s.Id == builtinScenarios[i].Id)) continue;
                // ai_assistant (i==0) — первый элемент списка (дефолт новых профилей);
                // ActiveScenarioId при этом не трогаем — выбор пользователя сохраняется.
                var insertAt = i == 0 ? 0 : -1;
                for (var j = i - 1; j >= 0 && insertAt < 0; j--)
                {
                    var pos = config.MultiAgent.Scenarios.FindIndex(s => s.Id == builtinScenarios[j].Id);
                    if (pos >= 0) insertAt = pos + 1;
                }
                if (insertAt < 0) insertAt = config.MultiAgent.Scenarios.Count;
                config.MultiAgent.Scenarios.Insert(insertAt, builtinScenarios[i]);
                _logger.Info($"Migration: scenario '{builtinScenarios[i].Id}' added to config", "Config");
            }
        }

        // Освежение текстов агентов встроенных сценариев (та же мягкая политика,
        // что у пресетов промпта): хранящийся SystemPrompt, равный любой
        // канонической редакции агента (до/после контракта Omni — агенты сценариев
        // из конфигов до схемы 16 несут тексты без него), подтягиваем к актуальному
        // канону. Правку пользователя и кастомных агентов НЕ трогаем; состав
        // сценария (добавленные/удалённые агенты) тоже сохраняем. Выбор
        // ActiveScenarioId не меняется — обновляется только нетронутый текст.
        foreach (var canon in builtinScenarios)
        {
            var stored = config.MultiAgent.Scenarios.FirstOrDefault(s => s.Id == canon.Id);
            if (stored == null || ReferenceEquals(stored, canon)) continue;
            foreach (var canonAgent in canon.Agents)
            {
                var storedAgent = stored.Agents.FirstOrDefault(a => a.Id == canonAgent.Id);
                if (storedAgent == null) continue;
                if (string.Equals(storedAgent.SystemPrompt, canonAgent.SystemPrompt, StringComparison.Ordinal)
                    || string.Equals(storedAgent.SystemPrompt,
                           BuiltinPrompts.StripOmniContract(canonAgent.SystemPrompt), StringComparison.Ordinal))
                {
                    storedAgent.SystemPrompt = canonAgent.SystemPrompt;
                }
            }
        }
        // Пустое резюме вырождает фактологичность агентов (нечего цитировать → выдумки).
        // Заполняем ТОЛЬКО Summary дефолтным текстом: кейсы/навыки/CannotDo пользователя
        // не трогаем — раньше весь UserProfile заменялся демо-персонажем и реальные
        // кейсы юзера затирались вымышленными.
        if (string.IsNullOrWhiteSpace(config.MultiAgent.UserProfile?.Summary))
        {
            _logger.Warn("UserProfile.Summary пуст → подставляю дефолтное резюме (прочие поля профиля сохраняются)", "Config");
            config.MultiAgent.UserProfile!.Summary = UserProfile.CreateDefault().Summary;
        }
        // Режим совместимости STT-запроса: неизвестное или пустое значение → «standard»
        // (строгие OpenAI-поля без beam_size/vad_filter). Старые конфиги без поля
        // получают безопасный дефолт, выбранный «faster-whisper» сохраняется.
        var sttCompat = SttCompatModes.Normalize(config.Api.SttCompatMode);
        if (!string.Equals(sttCompat, config.Api.SttCompatMode, StringComparison.Ordinal))
        {
            _logger.Warn($"Unknown SttCompatMode '{config.Api.SttCompatMode}' → '{sttCompat}'", "Config");
            config.Api.SttCompatMode = sttCompat;
        }
        if (config.Audio.SampleRate <= 0)
        {
            _logger.Warn("Invalid SampleRate, using 16000", "Config");
            config.Audio.SampleRate = 16000;
        }
        if (config.Audio.ChunkMaxSeconds <= 0)
        {
            _logger.Warn("Invalid ChunkMaxSeconds, using 60", "Config");
            config.Audio.ChunkMaxSeconds = 60;
        }
        if (config.Audio.SilenceSeconds < 0)
        {
            _logger.Warn("Invalid SilenceSeconds, using 0.5", "Config");
            config.Audio.SilenceSeconds = 0.5;
        }
        if (config.Audio.RmsThreshold <= 0)
        {
            _logger.Warn($"Invalid RmsThreshold, using {AudioConfig.DefaultRmsThreshold}", "Config");
            config.Audio.RmsThreshold = AudioConfig.DefaultRmsThreshold;
        }
        if (config.Api.RequestTimeoutSeconds <= 0)
        {
            _logger.Warn("Invalid RequestTimeoutSeconds, using 30", "Config");
            config.Api.RequestTimeoutSeconds = 30;
        }
        if (config.Api.MaxRetries < 0)
        {
            _logger.Warn("Invalid MaxRetries, using 2", "Config");
            config.Api.MaxRetries = 2;
        }
        // Пользовательские провайдеры: выбрасываем неработоспособные (без Id/Name),
        // протокол из белого списка — иначе openai-chat.
        if (config.Api.CustomProviders.Count > 0)
        {
            var bad = config.Api.CustomProviders.RemoveAll(p =>
                string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.Name));
            if (bad > 0) _logger.Warn($"CustomProviders: отброшено {bad} профилей без Id/Name", "Config");
            foreach (var p in config.Api.CustomProviders)
                if (p.Protocol is not ("openai-chat" or "openai-responses" or "anthropic"))
                {
                    _logger.Warn($"CustomProviders[{p.Id}]: неизвестный протокол '{p.Protocol}' → openai-chat", "Config");
                    p.Protocol = "openai-chat";
                }
        }
        // ProviderId должен быть всегда (для всяких «голых» конфигов без миграции).
        if (string.IsNullOrWhiteSpace(config.Api.ProviderId))
            config.Api.ProviderId = LlmProviderRegistry.InferProviderId(config.Api.BaseUrl);
        if (config.Ui.WindowOpacity <= 0 || config.Ui.WindowOpacity > 1)
        {
            _logger.Warn("Invalid WindowOpacity, using 0.98", "Config");
            config.Ui.WindowOpacity = 0.98;
        }
        // 2.77.0: область поиска по встречам — active|all|global; пустое или
        // неизвестное значение (старый конфиг без поля, ручная правка) → "active".
        config.Memory.MeetingSearchScope = NormalizeMeetingSearchScope(config.Memory.MeetingSearchScope);
        // Пустые строки override'ов промптов приводим к null — «нетронутый»
        // встроенный текст остаётся дефолтом и обновляется с версией.
        if (config.Advanced.CoreSystemPromptOverride != null
            && string.IsNullOrWhiteSpace(config.Advanced.CoreSystemPromptOverride))
            config.Advanced.CoreSystemPromptOverride = null;
        if (config.Advanced.ToolsPromptAddendum != null
            && string.IsNullOrWhiteSpace(config.Advanced.ToolsPromptAddendum))
            config.Advanced.ToolsPromptAddendum = null;
        if (config.Advanced.HistorySize <= 0)
        {
            _logger.Warn("Invalid HistorySize, using 6", "Config");
            config.Advanced.HistorySize = 6;
        }
        if (config.Advanced.MaxResponseTokens <= 0)
        {
            _logger.Warn("Invalid MaxResponseTokens, using 25000", "Config");
            config.Advanced.MaxResponseTokens = 25000;
        }
        if (string.IsNullOrWhiteSpace(config.Voice.TransportMode) ||
            config.Voice.TransportMode is not ("cloud-omni" or "local-cascade"))
        {
            config.Voice.TransportMode = "cloud-omni";
        }
        if (string.IsNullOrWhiteSpace(config.Voice.Protocol) ||
            config.Voice.Protocol is not ("auto" or "openai-realtime" or "gemini-live" or "grok-realtime" or "gpt-live"))
        {
            config.Voice.Protocol = "auto";
        }
        if (string.IsNullOrWhiteSpace(config.Voice.Model))
            config.Voice.Model = VoiceConfig.DefaultModel;
        if (string.IsNullOrWhiteSpace(config.Voice.VoiceName))
            config.Voice.VoiceName = VoiceConfig.DefaultVoiceName;
        config.Voice.ContextBudgetTokens = Math.Clamp(config.Voice.ContextBudgetTokens <= 0 ? 3000 : config.Voice.ContextBudgetTokens, 500, 32000);
        if (!(config.Voice.CostRubPerUsd > 0) || config.Voice.CostRubPerUsd > 1000)
            config.Voice.CostRubPerUsd = 92.0;
        if (string.IsNullOrWhiteSpace(config.Voice.DelegationMode) ||
            config.Voice.DelegationMode is not ("strict" or "balanced" or "custom"))
        {
            config.Voice.DelegationMode = "strict";
        }
        if (string.IsNullOrWhiteSpace(config.Voice.SystemInstructions))
            config.Voice.SystemInstructions = VoiceConfig.GetPresetPrompt(config.Voice.DelegationMode);
        config.Voice.StartupMemoryFactsCount = Math.Clamp(config.Voice.StartupMemoryFactsCount, 0, 50);
        config.Voice.StartupRecentMeetingsCount = Math.Clamp(config.Voice.StartupRecentMeetingsCount, 0, 20);
        if (string.IsNullOrWhiteSpace(config.Voice.ListenMode) ||
            config.Voice.ListenMode is not ("mic_only" or "mic_and_loopback"))
        {
            config.Voice.ListenMode = "mic_only";
        }
        config.Voice.LoopbackGateTailMs = Math.Clamp(config.Voice.LoopbackGateTailMs, 0, 1000);
        config.Voice.WindowOpacity = Math.Clamp(
            config.Voice.WindowOpacity <= 0 ? 1.0 : config.Voice.WindowOpacity, 0.25, 1.0);
        config.Voice.BargeInRmsThreshold = Math.Clamp(
            config.Voice.BargeInRmsThreshold <= 0 ? 0.022 : config.Voice.BargeInRmsThreshold, 0.005, 0.15);
        config.Voice.BargeInMinSpeechMs = Math.Clamp(
            config.Voice.BargeInMinSpeechMs <= 0 ? 45 : config.Voice.BargeInMinSpeechMs, 20, 200);
        config.Voice.Local.SpeechSpeed = Math.Clamp(
            config.Voice.Local.SpeechSpeed <= 0 ? 1.0 : config.Voice.Local.SpeechSpeed, 0.5, 2.0);
        config.Voice.Local.EndpointSilenceMs = Math.Clamp(
            config.Voice.Local.EndpointSilenceMs <= 0 ? 550 : config.Voice.Local.EndpointSilenceMs, 300, 2000);
        if (string.IsNullOrWhiteSpace(config.Hotkeys.ToggleVoiceWindow))
            config.Hotkeys.ToggleVoiceWindow = "Ctrl+Shift+V";

        // ==== BB-079: BuddyTools — нормализация режимов и команда ====
        // Валидные режимы актора: AllowAll | AskEach | Deny; неизвестное/пустое → AskEach
        // (дефолт безопасного согласия, НИКОГДА не AllowAll). Существующие осознанные
        // значения (AllowAll включительно) сохраняем — только формы приводим к канону.
        bt.VoicePolicy = NormalizeBuddyPolicyMode(bt.VoicePolicy, allowInherit: false);
        bt.MainLlmPolicy = NormalizeBuddyPolicyMode(bt.MainLlmPolicy, allowInherit: false);
        bt.MemoryToolsPolicy = NormalizeBuddyPolicyMode(bt.MemoryToolsPolicy, allowInherit: false);
        // В групповых override'ах допустим "inherit" (наследовать базовый режим),
        // в поинструментных — только явные режимы.
        foreach (var key in bt.GroupOverrides.Keys.ToList())
            bt.GroupOverrides[key] = NormalizeBuddyPolicyMode(bt.GroupOverrides[key], allowInherit: true);
        foreach (var key in bt.ToolOverrides.Keys.ToList())
            bt.ToolOverrides[key] = NormalizeBuddyPolicyMode(bt.ToolOverrides[key], allowInherit: false);

        // Голосовые команды: восстановить null-поля, выбросить null-записи и дедуп
        // по Id (победитель — первая в списке; конфликт alias → та же первая).
        var commands = bt.VoiceCommands;
        var dropped = commands.RemoveAll(c => c == null!);
        if (dropped > 0)
            _logger.Warn($"BuddyTools.VoiceCommands: отброшено {dropped} null-записей", "Config");
        foreach (var cmd in commands)
        {
            cmd.Id ??= "";
            cmd.Title ??= "";
            cmd.Aliases ??= new List<string>();
            cmd.ToolId ??= "";
            cmd.ArgumentsJson ??= "";
        }
        // Полностью пустые записи (остаток пустой строки из старых версий) не
        // несут данных, но блокировали бы валидатор при сохранении любых настроек.
        var emptyDropped = commands.RemoveAll(c =>
            string.IsNullOrWhiteSpace(c.Id)
            && string.IsNullOrWhiteSpace(c.Title)
            && string.IsNullOrWhiteSpace(c.ToolId)
            && (string.IsNullOrWhiteSpace(c.ArgumentsJson) || c.ArgumentsJson.Trim() == "{}")
            && c.Aliases.All(string.IsNullOrWhiteSpace));
        if (emptyDropped > 0)
            _logger.Warn($"BuddyTools.VoiceCommands: отброшено {emptyDropped} полностью пустых записей", "Config");
        var seenCmdIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dupes = commands.RemoveAll(c => !seenCmdIds.Add(c.Id));
        if (dupes > 0)
            _logger.Warn($"BuddyTools.VoiceCommands: дедуп по Id убрал {dupes} повторов (осталась первая)", "Config");
    }

    // 2.77.0: нормализация области поиска по встречам к канону active|all|global.
    private static string NormalizeMeetingSearchScope(string? scope) =>
        scope?.Trim().ToLowerInvariant() switch
        {
            "all" => "all",
            "global" => "global",
            _ => "active",
        };

    // Нормализация режима BuddyTools-политики к канону: AllowAll | AskEach | Deny,
    // плюс "inherit" там, где оно допустимо. Неизвестное/пустое → "AskEach".
    private static string NormalizeBuddyPolicyMode(string? mode, bool allowInherit)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return "AskEach";
        if (allowInherit && string.Equals(mode, "inherit", StringComparison.OrdinalIgnoreCase))
            return "inherit";
        return mode.Trim().ToLowerInvariant() switch
        {
            "allowall" => "AllowAll",
            "askeach" => "AskEach",
            "deny" => "Deny",
            _ => "AskEach",
        };
    }
}
