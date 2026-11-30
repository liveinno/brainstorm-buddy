namespace BrainstormBuddy.Voice.Audio;

/// <summary>
/// Гейт подавления основного STT-контура (MainLoop/WorkerLoop) на время
/// голосовой сессии Omni. Две независимые дедупликации по wall-clock окну
/// самого чанка — а не по моменту, когда воркер до него дошёл:
///
///  - Микрофон: речь юзера уже идёт в сессию голосовым пайплайном и
///    зеркалится на оверлей один раз (см. App.Voice). Любой mic-чанк,
///    захваченный, пока голосовой захват работал, — дубль: STT/журнал/LLM
///    его пропускать нельзя.
///  - Loopback: голос Omni звучит в динамиках, а значит и в системном
///    loopback-захвате основного контура — иначе Omni «слышит сама себя»
///    второй раз через STT. Чанки, перекрывающие интервал воспроизведения
///    Omni + защитный хвост (тот же смысл, что у <see cref="VoiceLoopbackGate.TailMs"/>),
///    подавляются; стороннюю речь (реплики собеседника/встречи) основной
///    контур продолжает вести — подавляется ТОЛЬКО выход Omni, а не весь
///    loopback-канал сессии.
///
/// Уведомления несут токен владельца (голосовой аудио-пайплайн / гейт
/// воспроизведения): при пересекающихся teardown/start событиях хвосты
/// интервалов приписываются правильному владельцу и не склеиваются ошибочно.
/// Закрытые интервалы хранятся ограниченно (<see cref="RetentionMs"/>) —
/// чанки старше уже обработаны или вытеснены из bounded-очереди.
///
/// Временная шкала — любая монотонная (app передаёт Environment.TickCount64;
/// тесты — явные мс-таймстемпы). Нулевое окно (start == end) — не «пустое
/// множество», а мгновенный зонд точки T (так помечаются BTX-инъекции и
/// деградировавшие окна AudioBuffer): точка покрывается интервалом по
/// включительным границам «сейчас»/стартовой и по VoiceLoopbackGate-семантике
/// закрытого конца (T == end+tail уже вне хвоста). Невалидные окна чанков
/// (конец &lt; начала) пропускаются как «неизвестные»: гейт никогда не глушит
/// то, что не умеет привязать ко времени (нет скрытого молчания).
/// </summary>
public sealed class VoiceSessionIngestionGate
{
    /// <summary>Сколько держать закрытые интервалы после их конца (bounded-очередь
    /// чанков на 64 шт + задержки STT; запас с избытком).</summary>
    public const int RetentionMs = 30 * 60 * 1000;

    private readonly object _sync = new();
    // Открытые интервалы: токен владельца → момент старта. Токен нужен, чтобы
    // close-переход приписался своему интервалу при перекрывающихся пайплайнах
    // (старый был disposed, новый уже стартовал).
    private readonly Dictionary<object, long> _openCaptures = new();
    private readonly Dictionary<object, long> _openPlaybacks = new();
    private readonly List<(long Start, long End)> _closedCaptures = new();
    private readonly List<(long Start, long End)> _closedPlaybacks = new();

    /// <summary>Диагностика: есть ли хотя бы один открытый интервал захвата.</summary>
    public bool CaptureInProgress { get { lock (_sync) return _openCaptures.Count > 0; } }

    /// <summary>Диагностика: есть ли хотя бы один открытый интервал воспроизведения Omni.</summary>
    public bool PlaybackInProgress { get { lock (_sync) return _openPlaybacks.Count > 0; } }

    /// <summary>Голосовой захват встал/остановился. active=true открывает интервал
    /// для token (повтор под тем же токеном идемпотентен — стартовый момент не сдвигается);
    /// active=false закрывает его концом nowTicks. false для неизвестного токена
    /// игнорируется.</summary>
    public void NotifyCaptureActive(object token, bool active, long nowTicks)
        => Notify(_openCaptures, _closedCaptures, token, active, nowTicks);

    /// <summary>Omni начала/закончила говорить (переходы выхода voice-стороны).
    /// Семантика токена — как у <see cref="NotifyCaptureActive"/>.</summary>
    public void NotifyOutputPlaying(object token, bool playing, long nowTicks)
        => Notify(_openPlaybacks, _closedPlaybacks, token, playing, nowTicks);

    /// <summary>
    /// Можно ли отдавать чанк основного контура (окно [windowStart, windowEnd)
    /// в той же монотонной шкале, что у Notify*) в STT/журнал/LLM.
    /// source=<see cref="VoiceAudioSource.Microphone"/>: false, если окно пересекается с
    /// любым интервалом работы голосового захвата.
    /// source=<see cref="VoiceAudioSource.SystemLoopback"/>: false, если окно пересекается с
    /// интервалом воспроизведения Omni, расширенным вперёд на tailMs (хвост
    /// покрывает дренаж буферов/отражения после «тишины» Omni — как
    /// <see cref="VoiceLoopbackGate.TailMs"/>).
    /// Невалидное окно (конец &lt; начала) — true, см. комментарий класса.
    /// Нулевое окно — мгновенный зонд, см. <see cref="Overlaps"/>.
    /// </summary>
    public bool ShouldIngestMainChunk(VoiceAudioSource source, long windowStart, long windowEnd, int tailMs, long nowTicks)
    {
        if (windowEnd < windowStart) return true;
        lock (_sync)
        {
            if (source == VoiceAudioSource.Microphone)
                return !Overlaps(_openCaptures, _closedCaptures, windowStart, windowEnd, 0, nowTicks);
            if (source == VoiceAudioSource.SystemLoopback)
                return !Overlaps(_openPlaybacks, _closedPlaybacks, windowStart, windowEnd, tailMs < 0 ? 0 : tailMs, nowTicks);
            return true;
        }
    }

    private void Notify(Dictionary<object, long> open, List<(long Start, long End)> closed,
        object token, bool active, long nowTicks)
    {
        lock (_sync)
        {
            if (active)
            {
                // Повторный true тем же токеном идемпотентен: старт не сдвигается.
                open.TryAdd(token, nowTicks);
            }
            else if (open.Remove(token, out var start))
            {
                if (nowTicks < start) nowTicks = start; // шкала пошла назад — не выворачиваем интервал
                closed.Add((start, nowTicks));
                Prune(closed, nowTicks);
            }
        }
    }

    // Пересечение: открытые интервалы считаем бегущими до nowTicks.
    // Полуоткрытые [Start,End): касание границ пересечением не считается —
    // тот же смысл границ, что у окон AudioBuffer/SpeechEnd.
    //
    // Нулевое окно (windowEnd == windowStart) — мгновение T: инъекции BTX и
    // вырожденные окна AudioBuffer (end==start) сюда попадают. Строгое
    // «start < windowEnd» для них никогда не срабатывает (пустое множество),
    // а «T < nowTicks» пропускает свежий чанк, когда воркер сэмплирует тот же
    // такт TickCount64 (~15,6мс квант), что и постановщик (наблюдалось на
    // приёмке: инъекты долетали до STT/журнала/LLM при открытом захвате).
    // Точка покрывается: открытый интервал — start <= T <= nowTicks (интервал
    // бежит прямо сейчас, момент «сейчас» внутри него; T > now — «будущее»,
    // не подавляем); закрытый — start <= T < end+tail (тот же полуоткрытый
    // хвост, что у VoiceLoopbackGate: elapsed >= tail кадр уже свободен).
    // Закрытый интервал, схлопнутый в точку откатом шкалы на close (end ==
    // start), при tail==0 не покрывает ни одной точки полуоткрытой проверкой —
    // но переход open→close на такте start состоялся, поэтому своё мгновение
    // T == start он покрывает отдельным условием.
    private static bool Overlaps(Dictionary<object, long> open, List<(long Start, long End)> closed,
        long windowStart, long windowEnd, int tailMs, long nowTicks)
    {
        if (windowEnd == windowStart)
        {
            foreach (var start in open.Values)
            {
                if (start <= windowStart && windowStart <= nowTicks)
                    return true;
            }
            foreach (var (start, end) in closed)
            {
                // T == start: для обычного интервала уже внутри start <= T <
                // end+tail; для схлопнутого в точку (end == start, откат шкалы)
                // это единственная покрытая точка — иначе зонд ровно в такт
                // перехода ушёл бы в STT.
                if (start <= windowStart && (windowStart < end + tailMs || windowStart == start))
                    return true;
            }
            return false;
        }
        foreach (var start in open.Values)
        {
            if (windowStart < nowTicks + tailMs && start < windowEnd)
                return true;
        }
        foreach (var (start, end) in closed)
        {
            if (windowStart < end + tailMs && start < windowEnd)
                return true;
        }
        return false;
    }

    private static void Prune(List<(long Start, long End)> intervals, long nowTicks)
    {
        var cutoff = nowTicks - RetentionMs;
        var keep = 0;
        for (var i = 0; i < intervals.Count; i++)
        {
            // Непротухшие закрытые остаются, порядок (по добавлению) сохраняем.
            if (intervals[i].End >= cutoff)
                intervals[keep++] = intervals[i];
        }
        if (keep < intervals.Count)
            intervals.RemoveRange(keep, intervals.Count - keep);
    }
}
