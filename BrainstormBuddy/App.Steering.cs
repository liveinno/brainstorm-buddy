using BrainstormBuddy.Core.Mcp.Outgoing;

namespace BrainstormBuddy;

/// <summary>
/// Подмешивание (steering) финальных реплик юзера в уже работающий turn
/// (настройка Ui.SteeringEnabled, Настройки → Главное окно). Одновременно
/// живых turn'ов может быть НЕСКОЛЬКО — цель и ручной ask продолжают работать
/// и вне экрана/треда: очереди лежат в словаре линий по СТАБИЛЬНОМУ id
/// журнала (MeetingJournal.CurrentId; пока журнал лениво не создан — пара
/// Space+ThreadGeneration). Внутри одного журнала приоритет у цели — во
/// время цели весь ввод юзера идёт ей. Навигация сама выбирает адресата:
/// TrySteer смотрит линии ТЕКУЩЕГО журнала — реплика, набранная в другом
/// треде, в чужую задачу не попадает (после закрытого/покинутого треда ввод
/// туда не маршрутизируется — идёт обычным путём), а возврат к возобновлённому
/// журналу (ResumeJournal) снова находит его живую очередь по тому же id.
/// Каждая принятая реплика видна как отдельное сообщение пользователя. Карточка
/// ответа сохраняет запрос и прогресс и перемещается под реплику. Принятое, но
/// не доехавшее до модели (конец/отмена turn'а) продолжается на ТОМ ЖЕ пузыре —
/// QueueSteerContinuation повторно использует карточку: вопрос и пройденные
/// инструменты не перезапускаются. Динамик
/// (loopback) сюда не маршрутизируется никогда — речь собеседника не источник
/// прав/команд.
/// </summary>
public partial class App
{
    /// <summary>Активная steering-сессия turn'а: очередь + пузырь текущего ответа
    /// + ключ журнала на момент регистрации. У цели пузырь переключается на
    /// каждой вехе; null → реплика уйдёт только в контекст (запись в журнале
    /// маршрут всё равно уже сделал).</summary>
    private sealed class SteeringSink
    {
        public SteeringSink(TurnSteeringQueue queue, string journalKey, long generation, long? spaceId)
        {
            Queue = queue;
            JournalKey = journalKey;
            ThreadGeneration = generation;
            SpaceId = spaceId;
        }
        public TurnSteeringQueue Queue { get; }
        /// <summary>Стабильная привязка к треду: «j:&lt;journalId&gt;», а пока журнал
        /// лениво не создан — «g:&lt;space&gt;:&lt;generation&gt;». Навигация тредов меняет
        /// CurrentId/поколение — id журнала переживает возвраты к тому же треду.</summary>
        public string JournalKey { get; }
        /// <summary>Поколение треда на старте turn'а (диагностика; маршрут — по JournalKey).</summary>
        public long ThreadGeneration { get; }
        public long? SpaceId { get; }
        public QaPair? Bubble;
    }

    /// <summary>Линии одного журнала: цель и главный чат могут работать в одном
    /// треде — реплики отдаются цели, чат получает ввод, когда цели нет.</summary>
    private sealed class SteeringLanes
    {
        public SteeringSink? Goal;
        public SteeringSink? Chat;
    }

    private readonly object _steeringGate = new();
    private readonly Dictionary<string, SteeringLanes> _steeringLanes = new(StringComparer.Ordinal);

    /// <summary>Ключ журнала текущего (видимого) треда: стабильный id журнала,
    /// ленивый → пара Space+Generation (тот же детерминизм, что у SameThread).</summary>
    private string CurrentSteeringKey()
    {
        var journal = MeetingJournal;
        var id = journal?.CurrentId;
        if (id != null) return "j:" + id;
        return $"g:{ActiveSpaceProjectId?.ToString() ?? "-"}:{journal?.ThreadGeneration ?? 0}";
    }

    /// <summary>Регистрация steering-очереди работающего turn'а под ключом его
    /// журнала (BoundJournalId — id треда owner-turn'а, иначе текущий). null при
    /// выключенной настройке — turn работает без подмешивания, как раньше.</summary>
    private SteeringSink? BeginSteering(bool goal)
    {
        if (!Config.Ui.SteeringEnabled) return null;
        // Журнал материализуем ДО привязки: ленивый CurrentId сменил бы ключ
        // «g:…» → «j:…» при первой же записи — очередь потеряла бы адресатов.
        var id = BoundJournalId;
        if (id == null) { try { id = MeetingJournal?.EnsureCurrentMeeting(); } catch { /* журнал best-effort */ } }
        var key = id != null ? "j:" + id : CurrentSteeringKey();
        var sink = new SteeringSink(new TurnSteeringQueue(), key,
            MeetingJournal?.ThreadGeneration ?? 0, ActiveSpaceProjectId);
        lock (_steeringGate)
        {
            if (!_steeringLanes.TryGetValue(key, out var lanes))
                _steeringLanes[key] = lanes = new SteeringLanes();
            // Последняя регистрация в линии выигрывает: параллельные запросы
            // редки, свежие реплики адреснее новейшему turn'у. Вытесненная
            // очередь остаётся живой для своего цикла — дочитает то, что успело
            // попасть до подмены.
            if (goal) lanes.Goal = sink; else lanes.Chat = sink;
        }
        return sink;
    }

    /// <summary>Снять регистрацию и закрыть очередь: конец turn'а, отмена.
    /// Возвращает недоставленный остаток — вызывающий направляет его обычным
    /// путём (QueueSteerContinuation — тот же пузырь), принятое уточнение не теряется.</summary>
    private IReadOnlyList<string> EndSteering(SteeringSink sink, bool goal)
    {
        var rest = sink.Queue.Close();
        lock (_steeringGate)
        {
            if (_steeringLanes.TryGetValue(sink.JournalKey, out var lanes))
            {
                if (goal) { if (lanes.Goal == sink) lanes.Goal = null; }
                else if (lanes.Chat == sink) lanes.Chat = null;
                if (lanes.Goal == null && lanes.Chat == null)
                    _steeringLanes.Remove(sink.JournalKey);
            }
        }
        return rest;
    }

    /// <summary>Подмешать финальную реплику юзера (метка канала внутри текста:
    /// «[Микрофон] …», «[secret] …») в работающий turn ТЕКУЩЕГО журнала (цель
    /// приоритетнее чата). true → принято: реплика показана отдельным сообщением
    /// перед карточкой ответа и доедет до модели перед её следующим вызовом;
    /// запись в журнал/караоке — на маршруте вызывающего (без дублирования).
    /// false → обычный путь: выключено, пауза, «LLM выкл», очередь полна/закрыта
    /// ИЛИ у текущего журнала нет живого turn'а — реплика другого треда в чужую
    /// задачу не попадает.</summary>
    private bool TrySteer(string labeledText, bool alreadyMirrored = false)
    {
        if (!Config.Ui.SteeringEnabled || IsLlmPaused || Config.Ui.LlmDisabled || _shuttingDown)
            return false;
        SteeringSink? sink;
        lock (_steeringGate)
            sink = _steeringLanes.TryGetValue(CurrentSteeringKey(), out var lanes)
                ? lanes.Goal ?? lanes.Chat
                : null;
        if (sink == null || alreadyMirrored && sink.Bubble?.Status != QaStatus.Sending) return false;
        if (!sink.Queue.TryEnqueue(labeledText)) return false;
        var at = DateTime.Now;
        void Present()
        {
            if (sink.JournalKey == CurrentSteeringKey())
                _overlay?.ShowSteeringMessage(sink.Bubble, alreadyMirrored ? null : labeledText, at);
        }
        if (Dispatcher.CheckAccess()) Present(); else Dispatcher.Invoke(Present);
        return true;
    }

    private async Task<bool> AttachOmniClarificationAsync(Voice.VoiceToolContext context, string text, CancellationToken ct)
    {
        return await Dispatcher.InvokeAsync(() =>
            context.IsCurrentChat?.Invoke() == true && context.MemoryMeetingId == _currentMemoryMeetingId &&
            TrySteer($"{TT("L_Label_OmniUser", "[Omni · Вы]")} {text}", alreadyMirrored: true),
            System.Windows.Threading.DispatcherPriority.Normal, ct);
    }

    /// <summary>Принятые, но недоставленные модели реплики (конец/отмена turn'а:
    /// слив Pause/Finish/Close уже прошёл, остаток атомарно забран Close) —
    /// продолжаются на ТОМ ЖЕ пузыре turn'а (sink.Bubble): ReopenForRetry + тот
    /// же RunManualAskAsync, без нового пузыря вопроса и без повторного прогона
    /// инструментов предшественника (fromRetry — агенты/ retry-args не
    /// перезапускаются). Прежний ответ не стирается: дельта-стрим продолжения
    /// дописывается за ним. Журнал/караоке реплик записаны на приёме (TrySteer)
    /// — дубля записей нет. Маршрутизация только пока журнал sink'а текущий:
    /// тред закрыт/покинут → остаток в чужой чат не перетекает. Fire-and-forget
    /// из finally завершённого turn'а.</summary>
    private void QueueSteerContinuation(SteeringSink sink, IReadOnlyList<string>? items, CancellationToken ct,
        bool toolLoopRan)
    {
        bool CanContinue() => !ct.IsCancellationRequested && !_shuttingDown && !Config.Ui.LlmDisabled && !IsLlmPaused &&
            sink.JournalKey == CurrentSteeringKey();
        var pair = sink.Bubble;
        if (items is not { Count: > 0 } || pair == null || !CanContinue()) return;
        if (toolLoopRan)
        {
            _overlay?.FlashStatus(UiText.Tr("Уточнение сохранено в чате, но ответ уже завершён.",
                "The clarification is in the chat, but the reply has already ended."));
            return;
        }
        var labeled = string.Join('\n', items);
        _ = Task.Run(async () =>
        {
            try
            {
                // A closed/cancelled chat never gets a fresh request. The input remains in its original journal.
                await Dispatcher.InvokeAsync(async () =>
                {
                    if (!CanContinue()) return;
                    var prior = pair.FullAnswer;
                    _overlay?.ReopenForRetry(pair);
                    if (!string.IsNullOrEmpty(prior))
                    {
                        // Тот же пузырь: прежний ответ остаётся на месте, дельта-
                        // стрим продолжения дописывается за разделителем.
                        pair.FullAnswer = prior;
                        pair.AppendAnswerDelta("\n\n"); // сырой аппенд — Trim сеттера не съест
                    }
                    await RunManualAskAsync(pair, labeled, isScreen: false, isManual: true,
                        interactiveMainChat: true, fromRetry: true, speechUtterance: labeled);
                    // MarkAnswered перезаписывает FullAnswer — сливаем прежний ответ
                    // с продолжением; при ошибке/пустом исходе восстанавливаем prior.
                    if (!string.IsNullOrEmpty(prior))
                    {
                        var cur = pair.FullAnswer;
                        pair.FullAnswer = string.IsNullOrEmpty(cur) ? prior : prior + "\n\n" + cur;
                    }
                }).Task.Unwrap().ConfigureAwait(false);
            }
            catch (Exception ex) { Logger?.Warn($"steering continuation failed: {ex.Message}", "Steering"); }
        });
    }
}
