using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrainstormBuddy.Context;
using BrainstormBuddy.Config;
using BrainstormBuddy.Memory;
using BrainstormBuddy.Memory.Storage;
using BrainstormBuddy.Memory.Spaces;
using BrainstormBuddy.Routines;
using BrainstormBuddy.Services;
using BrainstormBuddy.Tools;
using BrainstormBuddy.Tools.Host;
using BrainstormBuddy.Tools.Impl;

namespace BrainstormBuddy;

/// <summary>
/// BB-084: реализация шва самонастройки и самодиагностики (<see cref="ISelfConfigHost"/>)
/// для 12 встроенных инструментов (routine_*, space_*, scenario_set, thread_set_goal,
/// settings_update_safe, buddy_diagnose).
/// </summary>
public partial class App
{
    private AppSelfConfigHost? _selfConfigHost;

    internal AppSelfConfigHost SelfConfigHost => _selfConfigHost ??= new AppSelfConfigHost(this);

    /// <summary>Хост самонастройки и самодиагностики Buddy поверх App.</summary>
    internal sealed class AppSelfConfigHost : ISelfConfigHost
    {
        private readonly App _app;
        public AppSelfConfigHost(App app) => _app = app;

        // ====================== Рутины ======================

        public async Task<IReadOnlyList<SelfConfigRoutineInfo>> ListRoutinesAsync(CancellationToken ct)
        {
            var store = RequireRoutineStore();
            var routines = await store.ListRoutinesAsync(enabledOnly: false, ct).ConfigureAwait(false);
            var spacesById = BuildSpacesMap();
            return routines.Select(r => ToRoutineInfo(r, spacesById)).ToList();
        }

        public async Task<SelfConfigRoutineInfo> UpsertRoutineAsync(SelfConfigRoutineSpec spec,
            BuddyToolContext context, CancellationToken ct)
        {
            if ((spec.PaidSearch == true) != (spec.PaidSearchQuery != null))
                throw new SelfConfigException("invalid-value", "paid_search_query is required only when paid_search is true");
            if (spec.PaidSearch == true)
                RoutinePaidSearchGrant.RequireDirectOwner(context);
            var store = RequireRoutineStore();
            var all = await store.ListRoutinesAsync(enabledOnly: false, ct).ConfigureAwait(false);

            ScheduledRoutine? existing = null;
            if (spec.Id.HasValue && spec.Id.Value > 0)
                existing = all.FirstOrDefault(r => r.Id == spec.Id.Value);
            if (spec.PaidSearch == true && spec.Id.HasValue && existing == null)
                throw new SelfConfigException("not-found", "The requested routine no longer exists. Nothing was saved.");
            if (existing == null && !string.IsNullOrWhiteSpace(spec.Name))
                existing = all.FirstOrDefault(r => string.Equals(r.Name, spec.Name.Trim(), StringComparison.OrdinalIgnoreCase));

            var isNew = existing == null;
            var routine = (spec.PaidSearch == true ? existing?.CopyForEdit() : existing) ?? new ScheduledRoutine
            {
                Name = spec.Name?.Trim() ?? "",
                ScheduleKind = RoutineScheduleKind.Daily,
                TimeLocal = "09:00",
                // 2.63: без явного delivery локальный дефолт — обычное локальное
                // напоминание не должно молча уходить в Telegram.
                DeliveryChannel = RoutineDeliveryChannel.Buddy,
                MaxSteps = 50,
                TimeoutSec = 300,
                CreatedUtc = DateTime.UtcNow,
            };

            if (!string.IsNullOrWhiteSpace(spec.Name))
                routine.Name = spec.Name.Trim();
            else if (isNew)
                routine.Name = "Новая рутина";
            if (spec.Prompt != null)
                routine.PromptText = spec.Prompt.Trim();
            else if (isNew && routine.Kind == RoutineKind.Custom)
                throw new SelfConfigException("invalid-value", "Routine prompt is required when creating a custom routine");

            if (!string.IsNullOrWhiteSpace(spec.ScheduleKind))
                routine.ScheduleKind = RoutineDbNames.ScheduleFromDb(spec.ScheduleKind);
            if (!string.IsNullOrWhiteSpace(spec.TimeLocal))
                routine.TimeLocal = spec.TimeLocal.Trim();
            if (spec.IntervalMinutes.HasValue && spec.IntervalMinutes.Value > 0)
                routine.IntervalMinutes = Math.Clamp(spec.IntervalMinutes.Value, 1, 1440 * 7);
            if (spec.DaysOfWeek != null)
                routine.DaysOfWeek = spec.DaysOfWeek.Trim();
            if (spec.Date != null)
            {
                var d = spec.Date.Trim();
                if (d.Length > 0 && !DateOnly.TryParseExact(d, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new SelfConfigException("invalid-value",
                        $"Invalid date '{spec.Date}': expected yyyy-MM-dd");
                routine.DateLocal = d;
            }
            if (spec.PaidSearch != true && routine.ScheduleKind == RoutineScheduleKind.OneTime && routine.ParseDateLocal() is null)
                throw new SelfConfigException("invalid-value",
                    "schedule_kind=one_time requires date in yyyy-MM-dd");
            if (spec.Enabled.HasValue)
                routine.Enabled = spec.Enabled.Value;
            if (spec.DedupEnabled.HasValue)
                routine.DedupEnabled = spec.DedupEnabled.Value;
            // Канал доставки: явный delivery > легаси send_to_telegram > «не менять».
            // Явный Telegram-интент гейтится пререквизитами ДО записи: не утверждаем
            // «запланировано в Telegram», когда бот не настроен/не запущен.
            var requestedChannel = spec.Delivery?.Trim().ToLowerInvariant()
                ?? (spec.SendToTelegram.HasValue
                    ? (spec.SendToTelegram.Value ? "both" : "buddy")
                    : null);
            if (requestedChannel != null && requestedChannel is not ("buddy" or "telegram" or "both"))
                throw new SelfConfigException("invalid-value",
                    $"delivery must be buddy|telegram|both, got '{spec.Delivery}'");
            var explicitTelegram = requestedChannel is "telegram" or "both";
            var toolCatalog = await ListRoutineToolsAsync(ct).ConfigureAwait(false);
            SelfConfigRoutineToolEntry? senderEntry = toolCatalog.FirstOrDefault(e =>
                string.Equals(e.Name, "telegram_send_message", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.StableId, "telegram.send_message", StringComparison.OrdinalIgnoreCase));
            if (explicitTelegram)
            {
                var deliveryStatus = await RoutineDeliveryStatusAsync(ct).ConfigureAwait(false);
                if (!deliveryStatus.Ready)
                    throw new SelfConfigException("needs-setup",
                        (deliveryStatus.Reason ??
                         "Telegram delivery needs setup (Settings → Telegram). ") +
                        "Nothing was saved — the routine is not scheduled to Telegram yet.");
            }
            if (requestedChannel != null)
                routine.DeliveryChannel = RoutineDbNames.ChannelFromDb(requestedChannel);

            if (!string.IsNullOrWhiteSpace(spec.SpaceIdOrName))
            {
                var sp = ResolveSpaceOrThrow(spec.SpaceIdOrName);
                routine.SpaceId = sp?.Id;
            }
            else if (isNew && spec.PaidSearch == true)
            {
                routine.SpaceId = context.PolicySpaceId;
            }

            // Выбор инструментов: общая семантика SpecForDelivery — Telegram-канал
            // обязывает отправителя (telegram_send_message) в персистированном выборе;
            // без Telegram обычное «не передано» → выбор сохраняется.
            var wantsTelegram = routine.DeliveryChannel is
                RoutineDeliveryChannel.Telegram or RoutineDeliveryChannel.Both;
            var currentSelection = RoutineToolSelection.Inspect(routine.AllowedToolsJson);
            var search = spec.PaidSearch == true
                ? toolCatalog.FirstOrDefault(e => e.StableId == "web.search")
                    ?? throw new SelfConfigException("unavailable", "Web search is not available to routines. Nothing was saved.")
                : null;
            IReadOnlyList<string>? toolIds = spec.ToolIds;
            if (search != null && toolIds != null && !RoutineToolSelection.ContainsTool(toolIds, search))
                toolIds = [.. toolIds, search.Name];
            // Revoking consent without tool or delivery edits must not require a live sender.
            var toolSpec = spec.PaidSearch == false && requestedChannel == null && toolIds == null
                ? null
                : RoutineToolSelection.SpecForDelivery(toolCatalog, toolIds,
                    currentSelection.Ids, currentSelection.Mode, wantsTelegram, senderEntry);

            long id;
            if (search != null)
            {
                if (existing != null && existing.SpaceId != context.PolicySpaceId)
                    throw PaidSearchScopeChanged();
                var selection = SpaceToolPolicy.Parse(routine.AllowedToolsJson);
                if (selection.ParseError != null)
                    throw new SelfConfigException("space-policy-denied", "Invalid routine tool policy. Nothing was saved.");
                // Change the selection, not the Deny, Confirm or preset rules of an existing routine.
                if (toolSpec != null) selection.AllowedTools = toolSpec.AllowedTools;
                if (!RoutineToolSelection.ContainsTool(selection.AllowedTools, search))
                    selection.AllowedTools.Add(search.Name);
                routine.AllowedToolsJson = selection.ToJson();

                var grant = RoutinePaidSearchGrant.Authorize(context, routine, spec.PaidSearchQuery!,
                    () => _app.Config.XmlStock, _app.XmlStockCredentials.GetAccountScope,
                    () =>
                    {
                        var space = _app.ActiveSpaceProject();
                        if (_app._routineStore != store || _app.ActiveSpaceProjectId != context.PolicySpaceId ||
                            space?.Id != context.PolicySpaceId || space?.ToolAllowlistJson != context.SpaceToolAllowlistJson ||
                            !_app.Config.Ui.ChatToolsEnabled)
                            throw PaidSearchScopeChanged();
                        if (!_app.RoutinePaidSearchToolAllowed(routine, space))
                            throw new SelfConfigException("space-policy-denied", "Current tool policy does not permit web search for this routine. Nothing was saved.");
                    });
                id = await store.SaveRoutineFromOwnerRequestAsync(routine, existing, grant, ct).ConfigureAwait(false);
            }
            else
            {
                if (toolSpec != null)
                    routine.AllowedToolsJson = toolSpec.ToJson();
                id = spec.PaidSearch == false
                    ? await store.UpsertRoutineRevokingPaidSearchAsync(routine, ct).ConfigureAwait(false)
                    : await store.UpsertRoutineAsync(routine, ct).ConfigureAwait(false);
            }
            var saved = await store.GetRoutineAsync(id, ct).ConfigureAwait(false)
                ?? throw new SelfConfigException("not-found", "The routine no longer exists.");
            return ToRoutineInfo(saved, BuildSpacesMap());
        }

        private static SelfConfigException PaidSearchScopeChanged() => new("paid-search-scope-changed",
            "The paid routine must stay in the current desktop chat's space. Nothing was saved.");

        /// <summary>Живой каталог инструментов фонового актора рутин — та же
        /// выборка, что видит tool-loop рутины и чекбокс-пикер настроек:
        /// собственные регистрации, browser_*, динамические MCP (не whitelist).</summary>
        public Task<IReadOnlyList<SelfConfigRoutineToolEntry>> ListRoutineToolsAsync(CancellationToken ct)
        {
            var catalog = _app.BuddyToolCatalog;
            if (catalog == null)
                return Task.FromResult<IReadOnlyList<SelfConfigRoutineToolEntry>>(Array.Empty<SelfConfigRoutineToolEntry>());
            var tools = catalog.VisibleFor(BuddyToolActor.BackgroundJob, BuddyToolScope.Full);
            var entries = tools.Select(t => new SelfConfigRoutineToolEntry(
                Name: t.Descriptor.Name,
                StableId: t.Descriptor.StableId,
                Group: t.Descriptor.Group.ToString(),
                Risk: t.Descriptor.Risk.ToString().ToLowerInvariant(),
                Description: (t.Descriptor.Description ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim()))
                .OrderBy(e => e.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Task.FromResult<IReadOnlyList<SelfConfigRoutineToolEntry>>(entries);
        }

        /// <summary>Честный статус Telegram-канала доставки рутин (2.63): конфиг
        /// (Enabled + BotToken + AdminUserIds) + живой бот. Статус канала итога
        /// рутины — мягче preflight telegram_send_* (AllowMediaSend не требуется:
        /// короткий текстовый итог — не медиа-отправка инструментом).</summary>
        public async Task<SelfConfigRoutineDeliveryStatus> RoutineDeliveryStatusAsync(CancellationToken ct)
        {
            var catalog = await ListRoutineToolsAsync(ct).ConfigureAwait(false);
            var sender = catalog.FirstOrDefault(e =>
                string.Equals(e.Name, "telegram_send_message", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.StableId, "telegram.send_message", StringComparison.OrdinalIgnoreCase));

            var cfg = _app.Config.Telegram;
            if (cfg == null || !cfg.Enabled)
                return new(false, sender?.Name,
                    "Telegram bot is disabled. Enable it in Settings → Telegram (bot token + Admin user IDs).");
            if (string.IsNullOrWhiteSpace(cfg.BotToken))
                return new(false, sender?.Name,
                    "Telegram bot token is empty. Set it in Settings → Telegram.");
            if (cfg.ParseAdminIds().Count == 0)
                return new(false, sender?.Name,
                    "No admin user IDs configured. Add your numeric Telegram user_id in Settings → Telegram.");
            if (_app._telegramBot == null)
                return new(false, sender?.Name,
                    "Telegram bot is not running yet. Enable it in Settings → Telegram " +
                    "or wait for it to start.");
            return new(true, sender?.Name, null);
        }


        public async Task DeleteRoutineAsync(string idOrName, CancellationToken ct)
        {
            var store = RequireRoutineStore();
            var target = await ResolveRoutineOrThrowAsync(store, idOrName, ct).ConfigureAwait(false);
            await store.DeleteRoutineAsync(target.Id, ct).ConfigureAwait(false);
        }

        public async Task<SelfConfigRoutineRunResult> RunRoutineNowAsync(string idOrName, CancellationToken ct)
        {
            var store = RequireRoutineStore();
            var scheduler = _app._routineScheduler
                ?? throw new SelfConfigException("unavailable", "Routine scheduler is not initialized");
            var target = await ResolveRoutineOrThrowAsync(store, idOrName, ct).ConfigureAwait(false);
            var run = await scheduler.RunNowFromAgentAsync(target.Id, ct).ConfigureAwait(false);
            if (run == null)
                throw new SelfConfigException("not-found", $"Routine '{idOrName}' not found");

            var ok = run.Status is RoutineRunResult.Ok or RoutineRunResult.Fallback or RoutineRunResult.Skipped;
            var statusText = run.Status switch
            {
                RoutineRunResult.Skipped => "skipped: no new items",
                RoutineRunResult.Ok => "ok",
                RoutineRunResult.Fallback => "ok",
                RoutineRunResult.Blocked => "blocked",
                _ => "error",
            };
            var sent = run.Deliveries?.Count(mark => mark.Channel == "telegram" && mark.Status == "ok") ?? 0;
            return new SelfConfigRoutineRunResult(
                Ok: ok,
                Status: statusText,
                SentMessages: sent,
                Summary: run.OutputText,
                Error: run.ErrorText,
                FinishedUtc: run.FinishedUtc ?? DateTime.UtcNow);
        }

        // ====================== Пространства ======================

        public Task<IReadOnlyList<SelfConfigSpaceInfo>> ListSpacesAsync(CancellationToken ct)
        {
            var store = _app.MemoryStore;
            var activeId = _app.ActiveSpaceProjectId;
            var routerMode = _app.IsSpacePinned ? "pinned" : "auto";
            var spaces = new List<SelfConfigSpaceInfo> { GeneralSpaceInfo(activeId, routerMode) };
            if (store != null) spaces.AddRange(store.ListProjects().Select(p => ToSpaceInfo(p, activeId, routerMode)));
            return Task.FromResult<IReadOnlyList<SelfConfigSpaceInfo>>(spaces);
        }

        public async Task<SelfConfigSpaceInfo> CreateSpaceAsync(SelfConfigSpaceCreateSpec spec, CancellationToken ct)
        {
            var store = RequireMemoryStore();
            var name = spec.Name?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(name))
                throw new SelfConfigException("invalid-value", "Space name is required");

            var existing = store.ListProjects()
                .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
                throw new SelfConfigException("already-exists", $"Space '{name}' already exists (id={existing.Id})");
            // kind: «life_area» — сфера жизни (группа «Сферы» меню оверлея);
            // «project»/null — обычное пространство. Прочее — отказ валидации.
            var kind = spec.Kind?.Trim().ToLowerInvariant() ?? "project";
            if (kind is not ("project" or "life_area"))
                throw new SelfConfigException("invalid-value",
                    $"kind '{spec.Kind}' is invalid — 'project' or 'life_area'");
            var project = new MemoryProject
            {
                Name = name,
                Description = spec.Description?.Trim() ?? "",
                PlaybookMarkdown = spec.Playbook?.Trim() ?? "",
                WorkspacePath = string.IsNullOrWhiteSpace(spec.WorkspacePath) ? null : spec.WorkspacePath.Trim(),
                IsIsolated = spec.IsIsolated,
                IsSystemArea = false,
                Kind = kind,
                CreatedAtUtc = DateTime.UtcNow,
            };
            if (string.IsNullOrWhiteSpace(project.WorkspacePath))
                project.WorkspacePath = SpaceWorkspaceResolver.DefaultWorkspacePath(_app.AppDataDir, project, store.ListProjects());
            SpaceWorkspaceResolver.EnsureDirectory(project.WorkspacePath);

            var id = store.UpsertProject(project);
            var created = store.ListProjects().FirstOrDefault(p => p.Id == id) ?? project;
            created.Id = id;
            await _app.RefreshOverlaySpaceStateAsync().ConfigureAwait(false);
            return ToSpaceInfo(created, _app.ActiveSpaceProjectId, _app.IsSpacePinned ? "pinned" : "auto");
        }

        public async Task<SelfConfigSpaceInfo> SwitchSpaceAsync(string spaceIdOrName, string? pinMode, CancellationToken ct)
        {
            var sp = ResolveSpaceOrThrow(spaceIdOrName);
            var pin = string.Equals(pinMode, "auto", StringComparison.OrdinalIgnoreCase)
                ? false
                : string.Equals(pinMode, "pinned", StringComparison.OrdinalIgnoreCase)
                    ? true
                    : _app.IsSpacePinned;

            await _app.SwitchSpaceAsync(sp?.Id, pin: pin, source: "self-config").ConfigureAwait(false);
            var mode = _app.IsSpacePinned ? "pinned" : "auto";
            if (sp == null)
                return GeneralSpaceInfo(_app.ActiveSpaceProjectId, mode);
            return ToSpaceInfo(sp, _app.ActiveSpaceProjectId, mode);
        }

        public async Task<SelfConfigSpaceInfo> UpdateSpacePlaybookAsync(
            string spaceIdOrName, string playbookText, bool append, CancellationToken ct)
        {
            var store = RequireMemoryStore();
            var sp = ResolveSpaceOrThrow(spaceIdOrName)
                ?? throw new SelfConfigException("invalid-value", "General chat has no playbook; specify a space");

            var updatedText = append && !string.IsNullOrWhiteSpace(sp.PlaybookMarkdown)
                ? sp.PlaybookMarkdown.TrimEnd() + "\n\n" + playbookText.Trim()
                : playbookText.Trim();

            var updated = new MemoryProject
            {
                Id = sp.Id,
                Name = sp.Name,
                AutoMatchRulesJson = sp.AutoMatchRulesJson,
                Archived = sp.Archived,
                CreatedAtUtc = sp.CreatedAtUtc,
                Kind = sp.Kind,
                IsSystemArea = sp.IsSystemArea,
                PlaybookMarkdown = updatedText,
                WorkspacePath = sp.WorkspacePath,
                DefaultScenarioId = sp.DefaultScenarioId,
                LastActivityUtc = sp.LastActivityUtc,
                IsIsolated = sp.IsIsolated,               // НИКОГДА не меняется через BB-084
            };
            store.UpsertProject(updated);
            await _app.RefreshOverlaySpaceStateAsync().ConfigureAwait(false);
            return ToSpaceInfo(updated, _app.ActiveSpaceProjectId, _app.IsSpacePinned ? "pinned" : "auto");
        }

        // ====================== Сценарий и цель треда ======================

        public async Task SetScenarioAsync(string scenarioNameOrId, CancellationToken ct)
        {
            var key = scenarioNameOrId?.Trim() ?? "";
            if (key.Length == 0)
                throw new SelfConfigException("invalid-value", "Scenario name or id is required");

            await _app.Dispatcher.InvokeAsync(() =>
            {
                _app.RequireViewedTurn();
                var preset = _app.SettingsVm.SystemPromptPresets.FirstOrDefault(p =>
                    string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                if (preset != null)
                {
                    _app.SettingsVm.ActivateSystemPromptPreset(preset);
                    _app._overlay?.SetActivePresets(_app.SettingsVm.SystemPromptPresets, preset.Name);
                }
                else
                {
                    var scenario = _app.Config.MultiAgent.Scenarios.FirstOrDefault(s =>
                        string.Equals(s.Id, key, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
                    if (scenario == null)
                        throw new SelfConfigException("not-found", $"Scenario or preset '{key}' not found");
                    _app.SettingsVm.ActiveScenarioId = scenario.Id;
                }
                _app.SaveConfigSafe();
            }, System.Windows.Threading.DispatcherPriority.Normal, ct);
        }

        public async Task SetThreadGoalAsync(string goalText, CancellationToken ct)
        {
            // Путь инструмента thread_set_goal: нормализация маркера «Цель · N:»
            // и эхо-защита завершённой цели (см. SaveThreadGoalAsync) — вызов,
            // записавшийся ПОСЛЕ GOAL_DONE, не реанимирует выполненную цель.
            await _app.SaveThreadGoalAsync(goalText, suppressCompletedEcho: true, ct).ConfigureAwait(false);
        }

        // ====================== Безопасные настройки ======================

        public bool AssistantSettingsChangesAllowed
            => _app.Config.BuddyTools?.AllowAssistantSettingsChanges == true;

        /// <summary>Точечное чтение одной whitelisted настройки (settings_read):
        /// канонический ключ → актуальное значение + локализованные метаданные +
        /// deeplink. Метаданные ресурсов читаем на UI-потоке (TryFindResource).</summary>
        public async Task<SelfConfigSettingValue> ReadSafeSettingAsync(string key, CancellationToken ct)
        {
            var canonical = SelfConfigSafeSettings.ResolveKey(key)
                ?? throw new SelfConfigException("unknown_setting", $"Unknown whitelisted setting '{key}'");
            var spec = SelfConfigSafeSettings.SpecFor(canonical)!;
            return await _app.Dispatcher.InvokeAsync(() =>
            {
                var entry = SettingsCatalog.Resolve(spec.CatalogId);
                return new SelfConfigSettingValue(
                    canonical,
                    spec.Read(_app.Config),
                    spec.Link,
                    entry != null ? ResolveSettingResource(entry.TitleKey) : spec.CatalogId,
                    entry != null ? ResolveSettingResource(entry.SectionKey) : "",
                    entry != null ? ResolveSettingResource(entry.DescriptionKey) : "");
            }, System.Windows.Threading.DispatcherPriority.Normal, ct);
        }

        /// <summary>Сохраняем только запрошенные поля и обновляем их редакторы, не трогая остальные черновики.</summary>
        public async Task UpdateSafeSettingsAsync(IReadOnlyDictionary<string, string> updates, CancellationToken ct)
        {
            if (!AssistantSettingsChangesAllowed)
                throw new SelfConfigException("settings_changes_disabled",
                    "Assistant settings changes are disabled by the owner. Enable: " +
                    SelfConfigSecurityPolicy.AssistantSettingsLink);

            var cfg = _app.Config;

            // ---- фаза 1: нормализация ВСЕХ значений до мутации (all-or-nothing) ----
            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, rawVal) in updates)
            {
                var key = SelfConfigSafeSettings.ResolveKey(k);
                if (key == null)
                    throw new SelfConfigException("unknown_setting",
                        $"Unknown whitelisted setting '{k}' — not editable by the assistant");
                if (!SelfConfigSafeSettings.TryNormalizeValue(key, rawVal, out var canonical, out var err))
                    throw new SelfConfigException("invalid-value", err);
                normalized[key] = canonical;
            }
            if (normalized.Count == 0)
                return;

            await _app.Dispatcher.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!AssistantSettingsChangesAllowed)
                    throw new SelfConfigException("settings_changes_disabled", SelfConfigSecurityPolicy.AssistantSettingsLink);
                try { new ConfigLoader(_app.ConfigPath, _app.Logger!).SaveAssistantSettings(cfg, normalized); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    throw new SelfConfigException("settings-io-failed", $"Could not save config.json: {ex.Message}");
                }
                if (normalized.ContainsKey("theme")) _app.ApplyTheme(cfg.Ui.Theme);
                if (normalized.ContainsKey("language")) _app.ApplyLanguage(cfg.Ui.Language);
                _app._settingsWindow?.RefreshAssistantSettings(normalized);
                _app.ApplyLiveConfigChanges();
                _app._voiceWindow?.ApplyConfig(cfg.Voice);
                _app._voiceWindow?.ApplyFaceTheme(cfg.Voice.FaceTheme);
            }, System.Windows.Threading.DispatcherPriority.Normal, ct);
            if (normalized.ContainsKey("router_mode")) await _app.RefreshOverlaySpaceStateAsync().ConfigureAwait(false);
        }


        public async Task<IReadOnlyList<SelfConfigSettingLink>> SearchSettingsAsync(
            string query, int limit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return await _app.Dispatcher.InvokeAsync<IReadOnlyList<SelfConfigSettingLink>>(() =>
                SettingsCatalog.Search(query, ResolveSettingResource)
                    .Take(Math.Clamp(limit, 1, 100))
                    .Select(hit => ToSettingLink(hit.Entry))
                    .ToArray(), System.Windows.Threading.DispatcherPriority.Normal, ct);
        }

        public async Task<SelfConfigSettingLink> OpenSettingsAsync(string settingId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var entry = SettingsCatalog.Resolve(settingId)
                ?? throw new SelfConfigException("not-found", "Setting not found");
            return await _app.Dispatcher.InvokeAsync(() =>
            {
                _app.OpenSettingsAndHighlight(entry.Id);
                return ToSettingLink(entry);
            }, System.Windows.Threading.DispatcherPriority.Normal, ct);
        }

        private string ResolveSettingResource(string key)
            => _app.TryFindResource(key)?.ToString() ?? key;

        private SelfConfigSettingLink ToSettingLink(SettingsCatalogEntry entry)
        {
            var key = SelfConfigSafeSettings.ResolveKey(entry.Id) ?? SelfConfigSafeSettings.ResolveKey("control." + entry.ControlName);
            var spec = key == null ? null : SelfConfigSafeSettings.SpecFor(key);
            return new(entry.Id, ResolveSettingResource(entry.TitleKey), ResolveSettingResource(entry.SectionKey),
                ResolveSettingResource(entry.DescriptionKey), entry.Link, key, spec?.ValueDomain);
        }

        // ====================== Самодиагностика ======================

        public async Task<BuddyDiagnosticReport> RunDiagnosticsAsync(string? focus, CancellationToken ct)
        {
            var f = string.IsNullOrWhiteSpace(focus) ? "all" : focus.Trim().ToLowerInvariant();
            bool want(string section) => f == "all" || f == section;

            var cfg = _app.Config;
            DiagProviderInfo? provider = null;
            if (want("llm"))
            {
                provider = new DiagProviderInfo(
                    ProviderName: cfg.Api.ProviderId,
                    Model: cfg.Api.ChatModel,
                    BaseUrl: cfg.Api.BaseUrl,
                    Configured: !string.IsNullOrWhiteSpace(cfg.Api.BaseUrl) && !string.IsNullOrWhiteSpace(cfg.Api.ChatModel));
            }

            DiagSpaceInfo? activeSpace = null;
            DiagThreadInfo? thread = null;
            if (want("space"))
            {
                var store = _app._memoryStore;
                var pid = _app.ActiveSpaceProjectId;
                var sp = pid.HasValue ? store?.ListProjects().FirstOrDefault(p => p.Id == pid.Value) : null;
                activeSpace = sp != null
                    ? new DiagSpaceInfo(sp.Id, sp.Name, _app.IsSpacePinned ? "pinned" : "auto", sp.WorkspacePath, sp.IsIsolated)
                    : new DiagSpaceInfo(0, "Общий чат", _app.IsSpacePinned ? "pinned" : "auto", null, false);

                MemoryMeeting? m = null;
                var mid = _app._currentMemoryMeetingId;
                if (mid.HasValue && store != null)
                {
                    try { m = store.GetMeeting(mid.Value); } catch { }
                }
                var agenda = m?.Agenda;
                var agendaPreview = string.IsNullOrWhiteSpace(agenda)
                    ? null
                    : (agenda!.Length <= 200 ? agenda : agenda[..200] + "…");
                thread = new DiagThreadInfo(
                    MeetingId: m?.Id.ToString(CultureInfo.InvariantCulture),
                    Title: m?.Title,
                    HasAgenda: !string.IsNullOrWhiteSpace(agenda),
                    AgendaPreview: agendaPreview,
                    HasThreadGoal: !string.IsNullOrWhiteSpace(_app.ActiveThreadGoalMarkdown),
                    MessageCount: _app._meetingContext?.TotalMessageCount ?? 0);
            }

            DiagContextTokens? ctxTokens = null;
            if (want("llm") || want("space"))
            {
                var mc = _app._meetingContext;
                if (mc != null)
                {
                    var st = mc.State;
                    var sumTokens = ContextBudgetResolver.EstimateTokens(st.RollingSummary);
                    var tailTokens = mc.ArchiveSnapshot()
                        .Where(e => e.Index > st.SummarizedThroughIndex)
                        .Sum(e => ContextBudgetResolver.EstimateTokens(e.Content));
                    var est = sumTokens + tailTokens;
                    var limit = Math.Max(1, ContextBudgetResolver.InputBudget(cfg.Api.ChatModel, cfg.Api.BaseUrl));
                    ctxTokens = new DiagContextTokens(
                        TotalTokens: est,
                        WindowLimit: limit,
                        FillRatio: Math.Round((double)est / limit, 3),
                        Sections: new Dictionary<string, int> { ["summary"] = sumTokens, ["tail"] = tailTokens });
                }
            }

            DiagBrowserRelayStatus? browser = null;
            if (want("browser"))
            {
                var client = _app._browserClient;
                var extConnected = false;
                var cdpAvailable = false;
                string? reason = null;
                if (client != null)
                {
                    try
                    {
                        var available = await client.IsAvailableAsync(ct).ConfigureAwait(false);
                        var diag = client as IBrowserRelayDiagnostics;
                        extConnected = diag?.ExtensionConnected == true;
                        cdpAvailable = available;
                        if (!available) reason = diag?.LastUnavailableReason;
                    }
                    catch (Exception ex) { reason = ex.Message; }
                }
                else
                {
                    reason = "browser client not initialized";
                }
                browser = new DiagBrowserRelayStatus(extConnected, cdpAvailable, reason);
            }

            DiagTelegramStatus? tg = null;
            if (want("telegram"))
            {
                var admins = (cfg.Telegram.AdminUserIds ?? "")
                    .Split(new[] { ',', ' ', ';', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
                var tgs = _app.GetTelegramBotStatus();
                tg = new DiagTelegramStatus(
                    Enabled: cfg.Telegram.Enabled,
                    Mode: (cfg.Telegram.ParseMode ?? "Rich").ToLowerInvariant(),
                    Connected: tgs.IsRunning,
                    AdminCount: admins,
                    LastError: tgs.LastError);
            }


            IReadOnlyList<DiagMcpServerStatus>? mcpServers = null;
            if (want("mcp"))
            {
                var list = new List<DiagMcpServerStatus>();
                foreach (var s in cfg.Mcp.OutgoingServers)
                {
                    var st = _app.McpOutgoing?.GetStatus(s);
                    var statusStr = !s.Enabled ? "disabled" : st?.Status switch
                    {
                        Core.Mcp.Outgoing.McpServerConnectionStatus.Connected => "connected",
                        Core.Mcp.Outgoing.McpServerConnectionStatus.Connecting => "connecting",
                        Core.Mcp.Outgoing.McpServerConnectionStatus.Failed => "failed",
                        _ => "disconnected",
                    };
                    list.Add(new DiagMcpServerStatus(
                        Id: s.Id,
                        Name: s.Name,
                        Enabled: s.Enabled,
                        Status: statusStr,
                        ToolCount: st?.ToolCount ?? 0,
                        LastError: st?.Error));
                }
                mcpServers = list;
            }

            DiagRoutinesSummary? routinesSummary = null;
            if (want("routines") && _app._routineStore != null)
            {
                var allR = await _app._routineStore.ListRoutinesAsync(enabledOnly: false, ct).ConfigureAwait(false);
                var last = allR.Where(r => r.LastRunUtc.HasValue)
                    .OrderByDescending(r => r.LastRunUtc)
                    .FirstOrDefault();
                routinesSummary = new DiagRoutinesSummary(
                    TotalCount: allR.Count,
                    EnabledCount: allR.Count(r => r.Enabled),
                    LastRunUtc: last?.LastRunUtc,
                    LastRunStatus: last?.LastStatus,
                    LastRoutineName: last?.Name);
            }

            IReadOnlyList<string>? recentErrors = null;
            if (want("errors") && _app.Logger != null)
            {
                recentErrors = _app.Logger.GetRecent(200)
                    .Where(e => e.Level is LogLevel.Warn or LogLevel.Error)
                    .TakeLast(15)
                    .Select(e => $"[{e.Timestamp:HH:mm:ss}] [{e.Level}] [{e.Category}] {e.Message}")
                    .ToList();
            }

            DiagSttMemoryStatus? sttMem = null;
            if (want("all") || want("space"))
            {
                var store = _app._memoryStore;
                long facts = 0, people = 0;
                if (store != null)
                {
                    try
                    {
                        var stats = store.GetStats();
                        facts = stats.Items;
                        people = store.ListPeople().Count;
                    }
                    catch { }
                }
                sttMem = new DiagSttMemoryStatus(
                    SttEngine: cfg.Audio.SttEngine,
                    MemoryEnabled: cfg.Memory.Enabled,
                    E5Ready: _app.MemoryEmbedder != null,
                    FactCount: facts,
                    PeopleCount: people);
            }

            return new BuddyDiagnosticReport(
                GeneratedUtc: DateTime.UtcNow,
                ActiveProvider: provider,
                ActiveSpace: activeSpace,
                CurrentThread: thread,
                LastContextTokens: ctxTokens,
                BrowserRelayStatus: browser,
                TelegramStatus: tg,
                McpServers: mcpServers,
                RoutinesSummary: routinesSummary,
                RecentErrors: recentErrors,
                SttAndMemoryStatus: sttMem);
        }

        // ====================== Helpers ======================

        private RoutineStore RequireRoutineStore()
            => _app._routineStore ?? throw new SelfConfigException("unavailable", "Routines subsystem is not initialized (enable Memory)");

        private SqliteMemoryStore RequireMemoryStore()
            => _app._memoryStore ?? throw new SelfConfigException("unavailable", "Memory subsystem is not initialized");

        private Dictionary<long, string> BuildSpacesMap()
        {
            var map = new Dictionary<long, string>();
            try
            {
                if (_app._memoryStore != null)
                    foreach (var p in _app._memoryStore.ListProjects())
                        map[p.Id] = p.Name;
            }
            catch { }
            return map;
        }

        private MemoryProject? ResolveSpaceOrThrow(string idOrName)
        {
            var trimmed = idOrName.Trim();
            if (trimmed.Equals("general", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("general chat", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("общий чат", StringComparison.OrdinalIgnoreCase) ||
                trimmed == "0")
                return null;

            var store = RequireMemoryStore();
            var all = store.ListProjects();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                var byId = all.FirstOrDefault(p => p.Id == id);
                if (byId != null) return byId;
            }
            var byName = all.FirstOrDefault(p =>
                string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (byName != null) return byName;

            throw new SelfConfigException("not-found", $"Space '{trimmed}' not found");
        }

        private static async Task<ScheduledRoutine> ResolveRoutineOrThrowAsync(
            RoutineStore store, string idOrName, CancellationToken ct)
        {
            var trimmed = idOrName.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                var byId = await store.GetRoutineAsync(id, ct).ConfigureAwait(false);
                if (byId != null) return byId;
            }
            var all = await store.ListRoutinesAsync(enabledOnly: false, ct).ConfigureAwait(false);
            var byName = all.FirstOrDefault(r => string.Equals(r.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (byName != null) return byName;

            throw new SelfConfigException("not-found", $"Routine '{trimmed}' not found");
        }

        private static SelfConfigRoutineInfo ToRoutineInfo(ScheduledRoutine r, Dictionary<long, string> spaces)
        {
            string? spaceName = r.SpaceId.HasValue && spaces.TryGetValue(r.SpaceId.Value, out var sn) ? sn : null;
            var preview = string.IsNullOrEmpty(r.PromptText)
                ? ""
                : (r.PromptText.Length <= 160 ? r.PromptText : r.PromptText[..160] + "…");
            var nextLocal = r.NextOccurrenceLocal(DateTime.Now)?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var selection = RoutineToolSelection.Inspect(r.AllowedToolsJson);
            return new SelfConfigRoutineInfo(
                Id: r.Id,
                Name: r.Name,
                Kind: RoutineDbNames.ToDb(r.Kind),
                Enabled: r.Enabled,
                ScheduleKind: RoutineDbNames.ToDb(r.ScheduleKind),
                TimeLocal: r.TimeLocal,
                DaysOfWeek: r.DaysOfWeek,
                IntervalMinutes: r.IntervalMinutes,
                DateLocal: r.DateLocal,
                SpaceId: r.SpaceId,
                SpaceName: spaceName,
                DeliveryChannel: RoutineDbNames.ToDb(r.DeliveryChannel),
                DedupEnabled: r.DedupEnabled,
                MaxTelegramMessages: 2,
                PromptPreview: preview,
                LastRunUtc: r.LastRunUtc,
                LastStatus: r.LastStatus,
                LastError: r.LastError,
                NextRunLocal: nextLocal,
                ToolIds: selection.Ids,
                ToolsMode: selection.Mode)
            {
                PaidSearch = r.PaidSearch,
                PaidSearchApproval = r.PaidSearchApproval,
            };
        }


        private SelfConfigSpaceInfo GeneralSpaceInfo(long? activeId, string mode) => new(
            Id: 0, Name: UiText.Tr("Общий чат", "General chat"), Slug: "general", IsSystemArea: false,
            IsIsolated: false, Kind: "general", WorkspacePath: SpaceWorkspaceResolver.GlobalWorkspacePath(_app.AppDataDir),
            Description: null, RouterMode: mode, IsActive: activeId == null);

        private static SelfConfigSpaceInfo ToSpaceInfo(MemoryProject p, long? activeId, string routerMode)
            => new(
                Id: p.Id,
                Name: p.Name,
                Slug: SpaceWorkspaceResolver.SlugFor(p.Name),
                IsSystemArea: p.IsSystemArea,
                IsIsolated: p.IsIsolated,
                Kind: p.IsSystemArea ? "life_area" : p.Kind,
                WorkspacePath: p.WorkspacePath,
                Description: p.Description,
                RouterMode: routerMode,
                IsActive: activeId == p.Id);


    }
}
