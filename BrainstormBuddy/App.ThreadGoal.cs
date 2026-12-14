using System.Diagnostics;
using System.IO;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy;

public partial class App
{
    private readonly SemaphoreSlim _goalChange = new(1);
    private sealed class GoalTask(CancellationTokenSource stop)
    {
        public CancellationTokenSource Stop { get; } = stop;
        public Task Completion { get; set; } = Task.CompletedTask;
        public void Cancel() { try { Stop.Cancel(); } catch (ObjectDisposedException) { } }
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GoalTask> _goals = new();
    /// <summary>Вложения цели треда: imageIds, привязанные к ТЕКСТУ цели на
    /// конкретном журнале (ключ — стабильный id журнала, то же пространство
    /// ключей, что у <see cref="_goals"/>). Пауза их не снимает — «/goal resume»
    /// и редактор подхватывают сохранённый набор. Смена текста цели любым путём
    /// (слеш-команда, редактор, thread_set_goal) делает старую запись чужой —
    /// <see cref="ActiveThreadGoalImageIds"/> сверяет текст цели, прежде чем
    /// отдать id. Журнальная строка «Цель: …» дополнительно несёт img-refs
    /// (source="goal") — это и есть персистентность наборa через рестарт.</summary>
    private sealed record GoalImages(string Goal, string[] Ids);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GoalImages> _goalImages = new();
    /// <summary>Потолок вложений одной цели: payload'ы уходят байтами в запрос
    /// первой вехи — и по токенам, и по размеру запроса. Тот же лимит, что у
    /// composer'а (MaxGoalImages=10).</summary>
    private const int GoalMaxImages = 10;
    private bool IsThreadGoalRunning => MeetingJournal?.CurrentId is { } id && _goals.ContainsKey(id);

    /// <summary>imageIds, привязанные к активной цели ТЕКУЩЕГО журнала — редактор
    /// цели восстанавливает выбор при переоткрытии/переключении треда. Пустой
    /// список — цели нет или у неё нет вложений.</summary>
    internal IReadOnlyList<string> ActiveThreadGoalImageIds
    {
        get
        {
            var goal = ActiveThreadGoalMarkdown;
            var journal = MeetingJournal;
            var id = journal?.CurrentId;
            if (id == null || string.IsNullOrEmpty(goal)) return Array.Empty<string>();
            if (_goalImages.TryGetValue(id, out var bound))
                // Набор принадлежит тексту цели: чужая редакция свои вложения не отдаёт.
                return bound.Goal == goal ? bound.Ids : Array.Empty<string>();
            // Восстановление после рестарта: последняя goal-строка журнала,
            // и только если она записана для ЭТОГО текста цели.
            var restored = RestoreGoalImageIds(journal!, id, goal);
            _goalImages[id] = new GoalImages(goal, restored);
            return restored;
        }
    }

    /// <summary>Ленивое восстановление imageIds из jsonl-журнала: последняя
    /// строка с src="goal" — её imageIds, если текст совпадает с активной целью
    /// («Цель: &lt;goal&gt;» заканчивается текстом цели). Строка чужой редакции
    /// цели возвращает пусто — вложения привязаны к конкретной цели.</summary>
    private static string[] RestoreGoalImageIds(BrainstormBuddy.Transcription.MeetingTranscriptStore journal,
        string journalId, string goal)
    {
        try
        {
            var path = journal.CurrentPath;
            if (journal.CurrentId != journalId || string.IsNullOrEmpty(path)) return Array.Empty<string>();
            var entries = journal.ReadEntries(path!);
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                if (e.Source != "goal") continue;
                return e.Role == "user" && (e.Text == "Цель: " + goal || e.Text == "Goal: " + goal)
                    ? e.ImageIds ?? Array.Empty<string>()
                    : Array.Empty<string>();
            }
        }
        catch { /* журнал best-effort — нет записи, нет вложений */ }
        return Array.Empty<string>();
    }

    /// <summary>Проверка набора вложений цели ДО остановки текущего прогона:
    /// сервис недоступен, известный no-vision вердикт или недоступные файлы
    /// отклоняют весь набор (частичное прикрепление запрещено). Сверх
    /// <see cref="GoalMaxImages"/> берутся первые — Note честно сообщает об усечении.</summary>
    private (IReadOnlyList<string>? Ids, string? Error, string? Note) CheckGoalImages(IReadOnlyList<string>? imageIds)
    {
        if (imageIds is not { Count: > 0 }) return (null, null, null);
        var flow = ChatImages;
        if (flow == null)
            return (null, UiText.Tr("Вложения изображений недоступны.", "Image attachments are unavailable."), null);
        var distinct = imageIds.Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 0) return (null, null, null);
        var take = distinct.Length <= GoalMaxImages ? distinct : distinct[..GoalMaxImages];
        var note = distinct.Length > take.Length
            ? UiText.Tr($"В цель взяты первые {take.Length} из {distinct.Length} изображений.",
                        $"Only the first {take.Length} of {distinct.Length} images were attached to the goal.")
            : null;
        // Известный no-vision вердикт (каталог/проба/зафиксированный отказ API) —
        // честный отказ до запуска, как у обычной отправки с картинками.
        if (flow.GetSupportInfo().State == Core.Images.ImageSupportState.Unsupported)
            return (null, UiText.Tr("Выбранная модель не принимает изображения",
                                    "The selected model does not accept images"), null);
        var missing = 0;
        long totalBytes = 0;
        foreach (var x in take)
        {
            var t = flow.Store.Get(x);
            var path = t?.SendPath ?? t?.OriginalPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) missing++;
            else totalBytes += t!.SendByteSize > 0 ? t.SendByteSize : new FileInfo(path).Length;
        }
        if (totalBytes > new ChatImageSendBudget().MaxImageBytesPerRequest)
            return (null, GoalImageBudgetMessage(), null);
        if (missing > 0)
            return (null, UiText.Tr($"Не удалось прикрепить {missing} из {take.Length} изображений — файлы недоступны.",
                                    $"Could not attach {missing} of {take.Length} images — files unavailable."), null);
        return (take, null, note);
    }

    private static string GoalImageBudgetMessage() => UiText.Tr(
        "Изображения цели превышают общий лимит 3 МиБ. Уменьшите их или уберите часть вложений.",
        "Goal images exceed the combined 3 MiB limit. Resize them or remove some attachments.");
    // Application shutdown / memory subsystem disposal only. Navigation never cancels a remote thread.
    private void StopThreadGoal() { foreach (var run in _goals.Values) run.Cancel(); }
    private async Task StopGoalForAsync(string? id)
    {
        if (id == null || !_goals.TryGetValue(id, out var run)) return;
        run.Cancel();
        // Прогон, упавший в преамбуле (BindOwnerTurn/IO журнала), завершён —
        // его ошибка не пробрасывается в обработчик слеш-команды/сохранения.
        try { await run.Completion; }
        catch (Exception ex) { Logger.Warn($"Goal run faulted before stop: {ex.Message}", "Goal"); }
    }
    private async Task InterruptOwnerGoalAsync()
    {
        // The journal id is read INSIDE the semaphore: while we wait for
        // _goalChange (a Replace can hold it through a full old-goal drain),
        // the visible thread may switch — a stale id would cancel another
        // thread's background goal instead of the current one.
        await _goalChange.WaitAsync();
        try { await StopGoalForAsync(MeetingJournal?.CurrentId); }
        finally { _goalChange.Release(); }
    }

    /// <summary>Слеш-команда «/goal …» из поля «Секрет»: постановка/пауза/
    /// возобновление/снятие/статус цели треда. Текст в LLM и журнал не уходит —
    /// перехват в OverlayWindow.SendChatInput до любой отправки.
    /// Формы: «/goal» (панель цели), «/goal &lt;текст&gt;» (поставить и запустить),
    /// «/goal drop|clear» (снять), «/goal pause», «/goal resume», «/goal status».
    /// Вложения принимает только постановка («/goal &lt;текст&gt;»): контрольные
    /// команды и голый «/goal» черновик картинок НЕ потребляют.</summary>
    /// <returns>true — команда принята вместе с вложениями (или вложений не было):
    /// UI снимает черновик. false — вложения не приняты (контрольная команда либо
    /// невалидный/неподдерживаемый набор): черновик остаётся.</returns>
    internal async Task<bool> HandleGoalSlashCommandAsync(string text, IReadOnlyList<string>? imageIds = null)
    {
        var hasImages = imageIds is { Count: > 0 };
        var arg = text.Length > "/goal".Length ? text["/goal".Length..].Trim() : "";
        if (arg.Length == 0)
        {
            // Голая команда — открыть панель редактора с текущей целью.
            _overlay?.OpenThreadGoalPanel();
            return !hasImages;
        }
        var verb = arg.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        switch (verb)
        {
            case "drop":
            case "clear":
                // Остановить прогон и снять цель (текст стирается и из БД треда).
                _overlay?.FlashStatus((await ReplaceOwnerGoalAsync("")).Message);
                return !hasImages;
            case "pause":
                // Остановить активный прогон БЕЗ снятия: ActiveThreadGoalMarkdown,
                // PinnedGoalMarkdown и привязанные imageIds сохраняются —
                // «/goal resume» продолжит с тем же набором.
                await InterruptOwnerGoalAsync();
                _overlay?.FlashStatus(string.IsNullOrWhiteSpace(ActiveThreadGoalMarkdown)
                    ? UiText.Tr("Активной цели нет.", "No active goal.")
                    : UiText.Tr("Цель приостановлена — «/goal resume» продолжит.",
                                "Goal paused — /goal resume continues it."));
                return !hasImages;
            case "resume":
                if (IsThreadGoalRunning)
                    _overlay?.FlashStatus(UiText.Tr("Цель уже выполняется.", "The goal is already running."));
                else if (ActiveThreadGoalMarkdown is { Length: > 0 } saved)
                {
                    // Вложения берутся из привязки цели этого треда (сохранённые
                    // при постановке), а не из черновика команды.
                    var savedIds = ActiveThreadGoalImageIds;
                    _overlay?.FlashStatus((await ReplaceOwnerGoalAsync(saved,
                        imageIds: savedIds.Count > 0 ? savedIds : null)).Message);
                }
                else
                    _overlay?.FlashStatus(UiText.Tr("Нет сохранённой цели — «/goal <текст>» запустит её.",
                                                    "No saved goal — /goal <text> starts one."));
                return !hasImages;
            case "status":
                _overlay?.FlashStatus(GoalSlashStatusText());
                return !hasImages;
            case "help":
                _overlay?.FlashStatus(UiText.Tr("/goal <текст> · /goal pause · /goal resume · /goal drop · /goal status",
                    "/goal <text> · /goal pause · /goal resume · /goal drop · /goal status"));
                return !hasImages;
            default:
            {
                // «/goal <текст>» — поставить и запустить новую цель; вложения
                // атомарно проверяются внутри ReplaceOwnerGoalAsync до
                // остановки прежнего прогона (Accepted=false → цель не тронута).
                var r = await ReplaceOwnerGoalAsync(arg, imageIds: imageIds);
                _overlay?.FlashStatus(r.Message);
                return r.Accepted;
            }
        }
    }

    /// <summary>Сохранение цели из верхнего редактора (текст + выбранные
    /// вложения). Пустой текст — снятие цели (контрольная операция, вложения
    /// не принимаются). Набор вложений атомарен: невалидный/неполный —
    /// отклоняет подачу целиком, цель не меняется.</summary>
    /// <returns>true — подача принята (UI снимает выбор вложений); false —
    /// отклонено: выбор вложений остаётся в редакторе.</returns>
    internal async Task<bool> AcceptGoalEditorAsync(string goal, IReadOnlyList<string>? imageIds)
    {
        var hasImages = imageIds is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(goal))
        {
            _overlay?.FlashStatus((await ReplaceOwnerGoalAsync("")).Message);
            return !hasImages;
        }
        var r = await ReplaceOwnerGoalAsync(goal, imageIds: imageIds);
        _overlay?.FlashStatus(r.Message);
        return r.Accepted;
    }

    /// <summary>Короткий статус цели для «/goal status» (вспышка в статус-строке).</summary>
    private string GoalSlashStatusText()
    {
        var goal = ActiveThreadGoalMarkdown;
        var suffix = string.IsNullOrWhiteSpace(goal) ? ""
            : ": " + (goal.Length <= 120 ? goal : goal[..120] + "…");
        if (IsThreadGoalRunning)
            return UiText.Tr("Цель выполняется", "Goal is running") + suffix;
        return !string.IsNullOrWhiteSpace(goal)
            ? UiText.Tr("Цель на паузе", "Goal paused") + suffix
            : UiText.Tr("Цель не задана.", "No goal set.");
    }

    /// <returns>Accepted — вложения приняты (или их не было): UI снимает
    /// выбор/черновик. false — набор отклонён (неполный/неподдерживаемый):
    /// цель и действующий прогон не тронуты.</returns>
    private async Task<(bool Accepted, string Message)> ReplaceOwnerGoalAsync(string text,
        long? telegramChat = null, CancellationToken ct = default, IReadOnlyList<string>? imageIds = null)
    {
        // Вложения проверяются ДО остановки действующего прогона: неполный или
        // неподдерживаемый набор отклоняется, не трогая текущую цель.
        var check = CheckGoalImages(imageIds);
        if (check.Error != null) return (false, check.Error);
        imageIds = check.Ids;
        // Честное усечение по потолку: сообщаем о взятых первых N из M.
        string Note(string msg) => check.Note is { } n ? msg + " " + n : msg;
        var id = MeetingJournal?.EnsureCurrentMeeting();
        if (id == null) return (false, UiText.Tr("Журнал треда недоступен.", "Thread journal unavailable."));
        await _goalChange.WaitAsync(ct);
        try
        {
            await StopGoalForAsync(id);
            if (MeetingJournal?.CurrentId != id) return (false, UiText.Tr("Тред сменился. Цель не изменена.", "Thread switched. The goal was not changed."));
            await SaveThreadGoalAsync(text);
            if (string.IsNullOrWhiteSpace(text))
            {
                _goalImages.TryRemove(id, out _);
                return (true, UiText.Tr("Цель снята.", "Goal cleared."));
            }
            var goal = ThreadGoalRun.NormalizeGoalText(text);
            // Привязка imageIds к тексту цели этого треда — до проверки
            // возможности запуска: «сохранена, но не запущена» тоже сохраняет
            // вложения, «/goal resume» подхватит их.
            _goalImages[id] = new GoalImages(goal, imageIds?.ToArray() ?? Array.Empty<string>());
            IReadOnlyList<Core.Images.ChatImageRef>? goalRefs = null;
            if (imageIds is { Count: > 0 })
            {
                var flow = ChatImages;
                goalRefs = flow == null ? null : imageIds
                    .Select(x => flow!.GetTile(x))
                    .Where(t => t != null)
                    .Select(t => new Core.Images.ChatImageRef(
                        t!.ImageId, t.FileName, t.Mime, t.Width, t.Height, t.SendByteSize))
                    .ToList();
                if (goalRefs is { Count: 0 }) goalRefs = null;
            }
            if (MeetingJournal?.CurrentId != id) return (false, UiText.Tr("Тред сменился. Цель не запущена.", "Thread switched. The goal was not started."));
            var messageId = Guid.NewGuid().ToString("N");
            if (goalRefs != null && ChatImages is { } images)
                for (var i = 0; i < goalRefs.Count; i++)
                    images.Store.Link(goalRefs[i].ImageId, id, messageId, i);
            AppendJournalWithMemory("user", $"{UiText.Tr("Цель", "Goal")}: {goal}",
                messageId: messageId, imgs: goalRefs, source: "goal");
            if (Config.Ui.LlmDisabled || IsLlmPaused || !Config.Ui.ChatToolsEnabled || McpChat == null || _toolPolicyProvider == null)
                return (true, UiText.Tr("Цель сохранена, но не запущена. Включите LLM и инструменты главного чата, затем запустите цель снова.", "Goal saved but not started. Enable the LLM and main chat tools, then start it again."));
            var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var run = new GoalTask(source);
            _goals[id] = run;
            run.Completion = RunOwnerGoalAsync(goal, telegramChat, source, goalRefs);
            // A run that faults before reaching its own finally (journal bind /
            // workspace IO in the preamble) never hits _goals.TryRemove — the dead
            // slot would rethrow that stale fault on every later replace/interrupt
            // for this thread until restart. Evict only THIS registration
            // (key+value): a newer run registered for the thread afterwards stays.
            _ = run.Completion.ContinueWith(t =>
            {
                if (t.IsFaulted && _goals.TryRemove(new KeyValuePair<string, GoalTask>(id, run)))
                {
                    source.Dispose();
                    Logger.Warn($"Goal run faulted: {t.Exception?.GetBaseException().GetType().Name}", "Goal");
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return (true, Note(UiText.Tr("Buddy начал выполнять цель.", "Buddy started the goal.")));
        }
        finally { _goalChange.Release(); }
    }

    private async Task RunOwnerGoalAsync(string goal, long? telegramChat, CancellationTokenSource source,
        IReadOnlyList<Core.Images.ChatImageRef>? imageRefs = null)
    {
        var ct = source.Token;
        using var owner = BindOwnerTurn() ?? throw new InvalidOperationException("Thread journal unavailable");
        var clock = Stopwatch.StartNew();
        var goalMeetingId = _currentMemoryMeetingId;
        var thread = owner.Id;
        var history = new List<ChatMessage>();
        // Текст цели — доказательство владельца только для цели, созданной на
        // десктопе (главный чат). Цель из Telegram — другой канал: её текст
        // не привязываем, type-шорткат остаётся под щитом-карточкой.
        var state = new BuddyToolTurnState
        {
            OwnerUtterance = telegramChat == null ? goal : null,
            RequireGoalTelegramDelivery = ThreadGoalRun.RequestsTelegramDelivery(goal),
        };
        var origin = new BuddyToolOrigin(BuddyToolActor.MainLlm) { IsInteractiveMainChat = telegramChat == null };
        var scope = new BuddyToolScope(new HashSet<BuddyToolGroup>{ BuddyToolGroup.MemoryMeetings, BuddyToolGroup.Web, BuddyToolGroup.Browser, BuddyToolGroup.LocalFiles });
        int tokens = 0, steps = 0; bool estimated = false;
        var status = UiText.Tr("Цель не завершена", "Goal incomplete");
        var last = "";
        QaPair? active = null;
        bool SameThread() => owner.Viewed && !_shuttingDown;
        var context = BuildBuddyGateContext(origin, scope, state);
        var goalTable = GoalTableRequirement.FromGoal(goal);
        var goalPrompt = Config.Advanced.SystemPrompt + "\n" + BrainstormBuddy.Config.BuiltinPrompts.EffectiveCorePrompt(Config.Advanced)
            + "\n" + ThreadGoalRun.Instructions
            + "\n" + ThreadGoalRun.BrowserResearch + "\n" + goalTable?.ModelInstructions
            + ThreadWorkspacePromptSuffix(context);
        if (!string.IsNullOrWhiteSpace(Config.Advanced.ToolsPromptAddendum))
            goalPrompt += "\n\n" + Config.Advanced.ToolsPromptAddendum;
        owner.Ready();
        // Steering (Ui.SteeringEnabled): одна очередь на весь прогон цели —
        // реплики микрофона/[secret] сливаются в контекст вехи перед следующим
        // запросом к модели; на границе последнего ответа цикл сам продлевает
        // ход. Отмена/смена треда/снятие цели — очередь закрывается в finally.
        var steering = BeginSteering(goal: true);
        // Перенос реплик владельца через вехи: цикл дренирует relay-очередь
        // carry; насос перекладывает в неё реплики очереди sink'а и дублирует
        // каждую в ownerNotes — принятое уточнение (применённое внутри вехи или
        // ещё не доехавшее) попадает в контекст КАЖДОЙ следующей вехи. Иначе
        // уточнение жило бы только в сообщениях вехи, где его слил цикл, — а
        // контекст вехи строится заново из history+goal.
        var carry = steering == null ? null : new TurnSteeringQueue();
        var ownerNotes = new List<string>();
        var stagedSteering = new Queue<string>();
        var undeliveredSteering = new List<string>();
        // Замок staged+ownerNotes: насос пишет с фонового потока, вопрос вехи
        // читает со своего — одна точка сериализации (queue-gate берётся внутри,
        // порядок замков notesGate→queue-gate единый, обратного захвата нет).
        var notesGate = new object();
        void RecordOwnerNote(string item)
        {
            ownerNotes.Add(item);
            while (ownerNotes.Count > 8) ownerNotes.RemoveAt(0);
        }
        void PumpSteering()
        {
            if (steering == null || carry == null) return;
            lock (notesGate)
            {
                foreach (var it in steering.Queue.Drain()) stagedSteering.Enqueue(it);
                while (stagedSteering.Count > 0)
                {
                    var it = stagedSteering.Peek();
                    if (!carry.TryEnqueue(it)) break; // carry полна — реплика ждёт в staged
                    stagedSteering.Dequeue();
                    RecordOwnerNote(it);
                }
            }
        }
        using var pumpStop = carry == null ? null : new CancellationTokenSource();
        var pump = pumpStop == null ? Task.CompletedTask : Task.Run(async () =>
        {
            var ps = pumpStop!;
            while (!ps.IsCancellationRequested)
            {
                try { PumpSteering(); } catch { /* очередь best-effort */ }
                try { await Task.Delay(120, ps.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        });
        // Вложения цели: реальные payload'ы (байты send-копии) читаются с диска
        // на старте прогона и уходят ТОЛЬКО в запрос первой вехи — набор
        // ограничен GoalMaxImages на приёме и не тиражируется по вехам.
        IReadOnlyList<Core.Images.ChatImagePayload>? goalPayloads = null;
        try
        {
            if (imageRefs is { Count: > 0 })
            {
                var flow = ChatImages;
                var tiles = imageRefs.Select(r => flow?.GetTile(r.ImageId)).OfType<ChatImageTileVm>().ToArray();
                goalPayloads = await Task.Run(() => BuildImagePayloads(tiles), ct);
                if (goalPayloads == null || goalPayloads.Count != imageRefs.Count)
                {
                    status = UiText.Tr("Цель остановлена: одно или несколько изображений недоступны.",
                        "Goal stopped: one or more attached images are unavailable.");
                    return;
                }
                if (goalPayloads.Sum(p => (long)p.Bytes.Length) > new ChatImageSendBudget().MaxImageBytesPerRequest)
                {
                    status = GoalImageBudgetMessage();
                    return;
                }
                context.HasUntrustedInputInTurn = true;
            }
            for (int milestone = 1; ; milestone++)
            {
                ct.ThrowIfCancellationRequested();
                if (_shuttingDown || !Config.Ui.ChatToolsEnabled || Config.Ui.LlmDisabled || IsLlmPaused) break;
                int? Left(int limit,int spent) => limit <= 0 ? null : limit - spent;
                var budget = new McpTaskBudget(Left(Config.Mcp.ChatMaxTokens,tokens), Left(Config.Mcp.ChatMaxActiveSeconds,(int)clock.Elapsed.TotalSeconds), Left(Config.Mcp.ChatMaxSteps,steps));
                if (budget.MaxSteps is <= 0 || budget.MaxActiveSeconds is <= 0 || budget.MaxTotalTokens is <= 0) { status += ": " + UiText.Tr("достигнут лимит", "budget reached"); break; }
                var title = UiText.Tr("Цель", "Goal") + $" · {milestone}";
                var stageBubble = SameThread() ? _overlay?.AddSendingItem(milestone == 1 ? title + ": " + goal : title, 0, DateTime.Now, null, null, 0,
                    imageTiles: milestone == 1 && imageRefs != null
                        ? imageRefs.Select(r => ChatImages?.GetTile(r.ImageId)).OfType<ChatImageTileVm>().ToArray() : null)
                    : new QaPair { Question = title, Status = QaStatus.Sending };
                active = stageBubble;
                if (steering != null) steering.Bubble = stageBubble;
                var request = stageBubble == null ? null : _overlay?.BeginRequest(stageBubble, true, thread);
                using var step = CancellationTokenSource.CreateLinkedTokenSource(ct,request?.Cts.Token ?? default);
                using var preview = stageBubble != null && _overlay != null && Config.Advanced.StreamLlmAnswers
                    ? new LiveAnswerPreview(_overlay, null, stageBubble, step.Token, SameThread) : null;
                // Уточнения, принятые за прогон: контекст вехи строится заново —
                // подмешиваем свежие реплики владельца в вопрос явно (метки
                // каналов сохранены). Недодоставленные ранее — уже в вопросе.
                string[] ownerNoteSnapshot;
                lock (notesGate) ownerNoteSnapshot = ownerNotes.ToArray();
                var milestoneQuestion = ownerNoteSnapshot.Length == 0 ? goal
                    : goal + "\n\n" + TurnSteeringQueue.FormatForModel(ownerNoteSnapshot);
                McpChatAnswer? answer;
                try
                {
                    answer = await McpChat!.AskWithToolsAsync(milestoneQuestion,history, goalPrompt,
                        maxTokens:Config.Advanced.MaxResponseTokens,images: milestone == 1 ? goalPayloads : null,
                        baseBudget:budget,gateContext:context,policyProvider:_toolPolicyProvider,
                        progressEvents:e => { OnMcpToolProgressEvent(stageBubble,e); AddGoalMilestoneEvent(stageBubble,e); },ct:step.Token,ownerGoal:true,
                        steering: carry, preview: preview, goalTable: goalTable);
                }
                finally { if (request != null) _overlay?.EndRequest(request); }
                if (answer == null) break;
                // Остаток relay-очереди вехи: реплики уже в ownerNotes — доедут
                // вопросом следующей вехи; при обрыве прогона уйдут продолжением
                // из finally (вместе с staged и хвостом sink-очереди). Список
                // перезаписывается только после ответа — прежний остаток этот
                // вопрос уже обработал; null-ответ (обрыв) его не теряет.
                undeliveredSteering = answer.PendingSteering is { Count: > 0 } pendingCarry
                    ? pendingCarry.ToList() : new List<string>();
                tokens += answer.PromptTokens + answer.CompletionTokens; estimated |= answer.Estimated;
                steps += Math.Max(1,answer.Steps);
                // Расход прогона цели — в счётчик цели её треда (не в счётчик
                // встречи чужого видимого треда).
                AccountGoalUsage(thread, new AskResult(answer.Text,answer.PromptTokens,answer.CompletionTokens,answer.PromptTokens+answer.CompletionTokens){UsageReported=!answer.Estimated});
                var checkpoint = ThreadGoalRun.ReadCheckpoint(answer.Text);
                if (checkpoint.State == "GOAL_DONE" && state.RequireGoalTelegramDelivery && !state.GoalTelegramDelivered)
                    checkpoint = (checkpoint.Text + "\n\n" + UiText.Tr("Отправка в Telegram не подтверждена.",
                        "Telegram delivery is not confirmed."), "GOAL_BLOCKED");
                if (checkpoint.State == "GOAL_DONE" && goalTable is { } requirement)
                {
                    var (verified, required) = requirement.CountVerifiedRows(checkpoint.Text);
                    if (verified < required)
                    {
                        var missing = UiText.Tr($"В таблице {verified} из {required} позиций с прямыми ссылками на прочитанные карточки.",
                            $"The table has {verified} of {required} rows with direct links to product pages read during this goal.");
                        checkpoint = (checkpoint.Text + "\n\n" + missing, "GOAL_MORE");
                    }
                }
                // Обрыв вехи без текста: вместо голого «нет результата» показываем
                // последний подтверждённый частичный результат прогона + причину.
                var stopText = answer.Error?.Message ?? McpStopReasonText(answer) ?? UiText.Tr("Нет подтверждённого результата.","No confirmed result.");
                var body = checkpoint.Text.Length == 0
                    ? (last.Length == 0 ? stopText : last + "\n\n" + stopText)
                    : checkpoint.Text;
                var repeated = body == last;
                if (checkpoint.Text.Length > 0) last = body;
                if (stageBubble != null) _overlay?.MarkAnswered(stageBubble,body,DateTime.Now,answer.ElapsedActive.TotalMilliseconds);
                // Первый содержательный абзац промежуточного ответа этапа — как живая
                // строка в пузыре (стиль Codex «….нашел X….»), только в режиме Цели.
                if (stageBubble != null)
                {
                    var interim = body.Replace("\r\n","\n").Split("\n\n",StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault()?.Trim();
                    if (!string.IsNullOrEmpty(interim)) stageBubble.AddGoalMilestone(interim);
                }
                active = null;
                if (SameThread())
                {
                    AppendJournalWithMemory("answer", body, source: "main");
                    _meetingContext?.AddPair(title + ": " + goal, body); SaveMeetingContextState();
                }
                else AppendOwnedResult(owner, body);
                if (step.IsCancellationRequested || answer.StopReason == McpLoopStopReason.Cancelled) { status = UiText.Tr("Цель остановлена", "Goal stopped"); break; }
                // Лимит ОДНОЙ вехи (шаги/активное время/проекция токенов/стоимость) —
                // граница вехи, а не обрыв прогона: частичный ответ вехи уже
                // опубликован выше, следующая веха продолжит с остатком бюджета
                // (истинный потолок прогона проверяется при расчёте budget).
                var milestoneLimit = answer.StopReason is McpLoopStopReason.MaxSteps or McpLoopStopReason.TimeExhausted
                    or McpLoopStopReason.BudgetExhausted or McpLoopStopReason.BudgetExceeded;
                if (answer.Error != null || (answer.StopReason != McpLoopStopReason.FinalText && !milestoneLimit)) break;
                if (checkpoint.State == "GOAL_DONE")
                {
                    // Снятие цели — под _goalStateLock (тот же замок, что у
                    // SaveThreadGoalAsync): поздний thread_set_goal не вклинивается
                    // между проверкой «та ли цель» и сбросом. Store чистим по
                    // meeting, которому цель реально записана (_activeGoalMeetingId —
                    // привязка на момент save), а не по стартовому снимку id.
                    bool cleared;
                    lock (_goalStateLock)
                    {
                        var boundId = goalMeetingId;
                        if (boundId is long id) _memoryStore?.ClearCompletedThreadGoal(id, goal);
                        cleared = SameThread() && _currentMemoryMeetingId == goalMeetingId
                            && ActiveThreadGoalMarkdown == goal;
                        if (cleared)
                        {
                            ActiveThreadGoalMarkdown = null;
                            _activeGoalMeetingId = null;
                            if (boundId is long doneId) _completedGoalEcho = (doneId, goal);
                        }
                    }
                    if (cleared)
                    {
                        // Вложения принадлежали завершённой цели — привязка снимается.
                        if (_goalImages.TryGetValue(thread, out var gi) && gi.Goal == goal)
                            _goalImages.TryRemove(new KeyValuePair<string, GoalImages>(thread, gi));
                        _overlay?.ApplyThreadGoal(null);
                    }
                    status = UiText.Tr("Выполнение завершено", "Goal run finished");
                    owner.Success = true;
                    break;
                }
                if (checkpoint.State != "GOAL_MORE" || repeated || !answer.ToolCalls.Any(t => t.Success)) break;
                history.Add(ChatMessage.Assistant(body.Length <= 4000 ? body : body[^4000..]));
                if (history.Count > 4) history.RemoveAt(1); // Keep first milestone and recent receipts.
            }
        }
        catch (OperationCanceledException) { status = UiText.Tr("Цель остановлена", "Goal stopped"); }
        catch (Exception ex) { Logger.Warn($"Goal execution failed: {ex.GetType().Name}", "Goal"); status += ": " + ex.Message; }
        finally
        {
            if (steering != null)
            {
                pumpStop?.Cancel();
                try { await pump; } catch { /* насос best-effort */ }
                // Сохраняем FIFO: staged расположен после carry, но до хвоста sink.
                // После терминального ответа реплики остаются в журнале; новый
                // запрос с инструментами сам по себе не запускается.
                var rest = undeliveredSteering
                    .Concat(carry!.Close())
                    .Concat(stagedSteering)
                    .Concat(EndSteering(steering, goal: true))
                    .ToArray();
                QueueSteerContinuation(steering, rest, ct, toolLoopRan: true);
            }
            try
            {
                if (active != null) _overlay?.MarkCancelled(active);
                if (!_shuttingDown)
                {
                    var stats = $"{status} · {clock.Elapsed.TotalSeconds:F1} {UiText.Tr("с","s")} · {(estimated ? "≈" : "")}{tokens:N0} {UiText.Tr("токенов","tokens")}";
                    if (SameThread())
                    {
                        _overlay?.AddSendingItem(stats,0,DateTime.Now,null,null,0,transcriptOnly:true);
                        AppendJournalWithMemory("answer",stats,source:"main");
                    }
                    else AppendOwnedResult(owner, stats);
                    if (telegramChat is long id && !ct.IsCancellationRequested && Config.Telegram.Enabled && Config.Telegram.ParseAdminIds().Contains(id) && _telegramBot != null)
                        await _telegramBot.SendFormattedTextToAdminAsync(state.RequireGoalTelegramDelivery || state.GoalTelegramDelivered || last.Length == 0 ? stats : last + "\n\n" + stats, id, ct:ct);
                }
            }
            catch(Exception ex) { Logger.Warn($"Goal completion notice: {ex.GetType().Name}","Goal"); }
            finally { _goals.TryRemove(thread, out _); source.Dispose(); }
        }
    }

    /// <summary>Режим «Цель»: короткая живая строка в пузыре этапа — имя инструмента
    /// при старте вызова (ToolInvokeBegin) и измеримый счётчик (ToolProgress с
    /// done/total). Обычный чат этот колбэк не получает → шум только в goal-пузырях.</summary>
    private static void AddGoalMilestoneEvent(QaPair? bubble, McpToolProgressEvent e)
    {
        if (bubble == null) return;
        switch (e.Kind)
        {
            case McpProgressKind.ToolInvokeBegin when e.Stage is { Length: > 0 } tool:
                bubble.AddGoalMilestone(tool);
                break;
            case McpProgressKind.ToolProgress when e.Stage is { Length: > 0 } stage && (e.Done != null || e.Total != null):
                var suffix = e.Done is int done && e.Total is int total && total > 0
                    ? $" {Math.Clamp(done, 0, total)}/{total}" : string.Empty;
                bubble.AddGoalMilestone(stage + suffix);
                break;
        }
    }
}
