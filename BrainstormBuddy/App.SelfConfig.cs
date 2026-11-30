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

        public async Task<SelfConfigRoutineInfo> UpsertRoutineAsync(SelfConfigRoutineSpec spec, CancellationToken ct)
        {
            var store = RequireRoutineStore();
            var all = await store.ListRoutinesAsync(enabledOnly: false, ct).ConfigureAwait(false);

            ScheduledRoutine? existing = null;
            if (spec.Id.HasValue && spec.Id.Value > 0)
                existing = all.FirstOrDefault(r => r.Id == spec.Id.Value);
            if (existing == null && !string.IsNullOrWhiteSpace(spec.Name))
                existing = all.FirstOrDefault(r => string.Equals(r.Name, spec.Name.Trim(), StringComparison.OrdinalIgnoreCase));

            var isNew = existing == null;
            var routine = existing ?? new ScheduledRoutine
            {
                Name = spec.Name?.Trim() ?? "",
                ScheduleKind = RoutineScheduleKind.Daily,
                TimeLocal = "09:00",
                DeliveryChannel = RoutineDeliveryChannel.Both,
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
            if (routine.ScheduleKind == RoutineScheduleKind.OneTime && routine.ParseDateLocal() is null)
                throw new SelfConfigException("invalid-value",
                    "schedule_kind=one_time requires date in yyyy-MM-dd");
            if (spec.Enabled.HasValue)
                routine.Enabled = spec.Enabled.Value;
            if (spec.SendToTelegram.HasValue)
                routine.DeliveryChannel = spec.SendToTelegram.Value
                    ? RoutineDeliveryChannel.Both
                    : RoutineDeliveryChannel.Buddy;

            if (!string.IsNullOrWhiteSpace(spec.SpaceIdOrName))
            {
                var sp = ResolveSpaceOrThrow(spec.SpaceIdOrName);
                routine.SpaceId = sp?.Id;
            }

            if (spec.ToolIds != null)
            {
                // Живой каталог + общая семантика RoutineToolSelection:
                // unknown → отказ до сохранения; [] → deny по всем группам.
                var toolCatalog = await ListRoutineToolsAsync(ct).ConfigureAwait(false);
                routine.AllowedToolsJson = RoutineToolSelection.SpecFor(toolCatalog, spec.ToolIds).ToJson();
            }

            routine.UpdatedUtc = DateTime.UtcNow;
            var id = await store.UpsertRoutineAsync(routine, ct).ConfigureAwait(false);
            var saved = await store.GetRoutineAsync(id, ct).ConfigureAwait(false) ?? routine;
            saved.Id = id;
            return ToRoutineInfo(saved, BuildSpacesMap());
        }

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
            var run = await scheduler.RunNowAsync(target.Id, ct).ConfigureAwait(false);
            if (run == null)
                throw new SelfConfigException("not-found", $"Routine '{idOrName}' not found");

            var ok = run.Status is RoutineRunResult.Ok or RoutineRunResult.Fallback or RoutineRunResult.Skipped;
            var statusText = run.Status switch
            {
                RoutineRunResult.Skipped => "skipped: no new items",
                RoutineRunResult.Ok => "ok",
                RoutineRunResult.Fallback => "ok",
                _ => "error",
            };
            var sent = run.Status == RoutineRunResult.Skipped ? 0 : (ok ? 1 : 0);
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
            var store = RequireMemoryStore();
            var activeId = _app.ActiveSpaceProjectId;
            var routerMode = _app.IsSpacePinned ? "pinned" : "auto";
            var projects = store.ListProjects();
            return Task.FromResult<IReadOnlyList<SelfConfigSpaceInfo>>(
                projects.Select(p => ToSpaceInfo(p, activeId, routerMode)).ToList());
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
            var project = new MemoryProject
            {
                Name = name,
                Description = spec.Description?.Trim() ?? "",
                PlaybookMarkdown = spec.Playbook?.Trim() ?? "",
                WorkspacePath = string.IsNullOrWhiteSpace(spec.WorkspacePath) ? null : spec.WorkspacePath.Trim(),
                IsIsolated = spec.IsIsolated,
                IsSystemArea = false,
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
                return new SelfConfigSpaceInfo(0, "Общий чат", "general", true, false, null, null, mode, true);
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
            if (string.IsNullOrWhiteSpace(key))
                throw new SelfConfigException("invalid-value", "Scenario name or id is required");

            // 1. Ищем среди системных пресетов (Advanced.SystemPromptPresets)
            var presets = _app.Config.Advanced.SystemPromptPresets;
            var preset = presets?.FirstOrDefault(p =>
                string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
            if (preset != null)
            {
                _app.Config.Advanced.ActiveSystemPromptName = preset.Name;
                _app.Config.Advanced.SystemPrompt = preset.Content;
                _app.SaveConfigSafe();
                await _app.Dispatcher.InvokeAsync(() =>
                {
                    _app._overlay?.SetActivePresets(_app.SettingsVm.SystemPromptPresets, preset.Name);
                });
                return;
            }

            // 2. Ищем среди MultiAgent сценариев
            var ma = _app.Config.MultiAgent.Scenarios?.FirstOrDefault(s =>
                string.Equals(s.Id, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Name, key, StringComparison.OrdinalIgnoreCase));
            if (ma != null)
            {
                _app.Config.MultiAgent.ActiveScenarioId = ma.Id;
                _app.SaveConfigSafe();
                return;
            }

            throw new SelfConfigException("not-found", $"Scenario or preset '{key}' not found");
        }

        public async Task SetThreadGoalAsync(string goalText, CancellationToken ct)
        {
            await _app.SaveThreadGoalAsync(goalText).ConfigureAwait(false);
        }

        // ====================== Безопасные настройки ======================

        public Task<IReadOnlyDictionary<string, string>> GetSafeSettingsAsync(CancellationToken ct)
        {
            var cfg = _app.Config;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["router_mode"] = _app.IsSpacePinned ? "pinned" : "auto",
                ["theme"] = cfg.Ui.Theme == "LightTheme" ? "light" : "dark",
                ["language"] = cfg.Ui.Language ?? "ru",
                ["tts_voice"] = EffectiveTtsVoice(cfg.Voice.Local),
                ["tts_speed"] = cfg.Voice.Local.SpeechSpeed.ToString("0.##", CultureInfo.InvariantCulture),
                ["telegram_format"] = (cfg.Telegram.ParseMode ?? "Rich").ToLowerInvariant(),
                ["skip_precall_brief_text_chat"] = cfg.Memory.SkipPreCallBriefForTextChat ? "true" : "false",
                ["auto_recall"] = cfg.Memory.AutoRecall ? "true" : "false",
                ["window_opacity"] = cfg.Ui.WindowOpacity.ToString("0.##", CultureInfo.InvariantCulture),
                ["karaoke_enabled"] = cfg.Karaoke.Enabled ? "true" : "false",
                ["voice_listen_mode"] = cfg.Voice.ListenMode ?? "auto",
            };
            return Task.FromResult<IReadOnlyDictionary<string, string>>(map);
        }

        public async Task UpdateSafeSettingsAsync(IReadOnlyDictionary<string, string> updates, CancellationToken ct)
        {
            var cfg = _app.Config;
            string? newTheme = null;
            string? newLang = null;
            bool uiChanged = false;

            foreach (var (k, rawVal) in updates)
            {
                if (!SelfConfigSecurityPolicy.AllowedSettingKeys.Contains(k)) continue;
                var val = rawVal?.Trim() ?? "";
                switch (k.ToLowerInvariant())
                {
                    case "router_mode":
                        if (val.Equals("pinned", StringComparison.OrdinalIgnoreCase))
                            _app.IsSpacePinned = true;
                        else if (val.Equals("auto", StringComparison.OrdinalIgnoreCase))
                            _app.IsSpacePinned = false;
                        else
                            throw new SelfConfigException("invalid-value", "router_mode must be 'auto' or 'pinned'");
                        break;

                    case "theme":
                        if (!val.Equals("dark", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("light", StringComparison.OrdinalIgnoreCase))
                            throw new SelfConfigException("invalid-value", "theme must be 'dark' or 'light'");
                        cfg.Ui.Theme = val.Equals("light", StringComparison.OrdinalIgnoreCase) ? "LightTheme" : "HackerTheme";
                        newTheme = cfg.Ui.Theme;
                        break;

                    case "language":
                        if (!val.Equals("ru", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("en", StringComparison.OrdinalIgnoreCase))
                            throw new SelfConfigException("invalid-value", "language must be 'ru' or 'en'");
                        cfg.Ui.Language = val.ToLowerInvariant();
                        newLang = cfg.Ui.Language;
                        break;

                    case "tts_voice":
                        if (!val.Equals("xenia", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("kseniya", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("baya", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("aidar", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("eugene", StringComparison.OrdinalIgnoreCase))
                            throw new SelfConfigException("invalid-value", "tts_voice must be a Silero speaker: xenia|kseniya|baya|aidar|eugene");
                        cfg.Voice.Local.SileroSpeaker = val.ToLowerInvariant();
                        break;

                    case "tts_speed":
                        if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var spd)
                            || spd < 0.5 || spd > 2.0)
                            throw new SelfConfigException("invalid-value", "tts_speed must be between 0.5 and 2.0");
                        cfg.Voice.Local.SpeechSpeed = spd;
                        break;

                    case "telegram_format":
                        if (!val.Equals("rich", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("html", StringComparison.OrdinalIgnoreCase))
                            throw new SelfConfigException("invalid-value", "telegram_format must be 'rich' or 'html'");
                        cfg.Telegram.ParseMode = val.ToLowerInvariant();
                        break;

                    case "skip_precall_brief_text_chat":
                        cfg.Memory.SkipPreCallBriefForTextChat = ParseBoolOrThrow(k, val);
                        break;

                    case "auto_recall":
                        cfg.Memory.AutoRecall = ParseBoolOrThrow(k, val);
                        break;

                    case "window_opacity":
                        if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var op)
                            || op < 0.25 || op > 1.0)
                            throw new SelfConfigException("invalid-value", "window_opacity must be between 0.25 and 1.0");
                        cfg.Ui.WindowOpacity = op;
                        uiChanged = true;
                        break;

                    case "karaoke_enabled":
                        cfg.Karaoke.Enabled = ParseBoolOrThrow(k, val);
                        break;

                    case "voice_listen_mode":
                        if (!val.Equals("mic_only", StringComparison.OrdinalIgnoreCase) &&
                            !val.Equals("mic_and_loopback", StringComparison.OrdinalIgnoreCase))
                            throw new SelfConfigException("invalid-value", "voice_listen_mode must be 'mic_only' or 'mic_and_loopback'");
                        cfg.Voice.ListenMode = val.ToLowerInvariant();
                        break;
                }
            }

            _app.SaveConfigSafe();

            if (newTheme != null || newLang != null || uiChanged)
            {
                await _app.Dispatcher.InvokeAsync(() =>
                {
                    if (newTheme != null) _app.ApplyTheme(newTheme);
                    if (newLang != null) _app.ApplyLanguage(newLang);
                    if (uiChanged) _app._overlay?.ApplyUiConfig(cfg.Ui);
                });
            }
            await _app.RefreshOverlaySpaceStateAsync().ConfigureAwait(false);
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
            => new(entry.Id, ResolveSettingResource(entry.TitleKey),
                ResolveSettingResource(entry.SectionKey), ResolveSettingResource(entry.DescriptionKey), entry.Link);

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
                DedupEnabled: true,
                MaxTelegramMessages: 2,
                PromptPreview: preview,
                LastRunUtc: r.LastRunUtc,
                LastStatus: r.LastStatus,
                LastError: r.LastError,
                NextRunLocal: nextLocal,
                ToolIds: selection.Ids,
                ToolsMode: selection.Mode);
        }


        private static SelfConfigSpaceInfo ToSpaceInfo(MemoryProject p, long? activeId, string routerMode)
            => new(
                Id: p.Id,
                Name: p.Name,
                Slug: SpaceWorkspaceResolver.SlugFor(p.Name),
                IsSystemArea: p.IsSystemArea,
                IsIsolated: p.IsIsolated,
                WorkspacePath: p.WorkspacePath,
                Description: p.Description,
                RouterMode: routerMode,
                IsActive: activeId == p.Id);

        private static bool ParseBoolOrThrow(string key, string val)
        {
            if (bool.TryParse(val, out var b)) return b;
            if (val is "1" or "yes" or "on") return true;
            if (val is "0" or "no" or "off") return false;
            throw new SelfConfigException("invalid-value", $"{key} must be true/false");
        }

        /// <summary>Отображаемое имя TTS-голоса по движку: Silero speaker для silero-v4,
        /// иначе id движка.</summary>
        private static string EffectiveTtsVoice(VoiceLocalConfig local) =>
            local.TtsEngine.Equals("silero-v4", StringComparison.OrdinalIgnoreCase)
                ? local.SileroSpeaker
                : local.TtsEngine;
    }
}
