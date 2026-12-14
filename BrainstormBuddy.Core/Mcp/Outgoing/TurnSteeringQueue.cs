using BrainstormBuddy.Config;

namespace BrainstormBuddy.Core.Mcp.Outgoing;

/// <summary>
/// Очередь подмешиваемых реплик (steering) одного работающего turn'а: владелец
/// треда кладёт сюда финальные реплики микрофона и текст «secret»-поля, пока
/// tool-loop ещё работает; цикл сливает накопленное ОДНИМ user-сообщением перед
/// следующим запросом к модели и на границе последнего ответа. Потокобезопасно:
/// добавляют STT/UI-потоки, читает фоновый цикл. Одна очередь = один активный
/// тред/запрос; на отмене и смене треда очередь просто закрывается — недоставленный
/// остаток принадлежит мёртвому turn'у и выбрасывается, в новый не перетекает.
/// </summary>
public sealed class TurnSteeringQueue
{
    /// <summary>Жёсткий верх очереди: залипание STT/спам не раздувает контекст —
    /// отклонённая реплика идёт обычным путём вызывающего (свой вопрос/ответ).</summary>
    public const int Capacity = 16;

    private readonly object _gate = new();
    private readonly Queue<string> _items = new();
    private bool _closed;

    /// <summary>true после <see cref="Close"/> — дальнейший intake отклоняется.</summary>
    public bool IsClosed { get { lock (_gate) return _closed; } }

    /// <summary>Недоставленных реплик в очереди.</summary>
    public int PendingCount { get { lock (_gate) return _items.Count; } }

    /// <summary>Принять реплику; метка канала уже включена в текст
    /// («[Микрофон] …», «[secret] …»). false — очередь закрыта/переполнена или
    /// текст пустой: вызывающий идёт обычным путём.</summary>
    public bool TryEnqueue(string labeledText)
    {
        if (string.IsNullOrWhiteSpace(labeledText)) return false;
        lock (_gate)
        {
            if (_closed || _items.Count >= Capacity) return false;
            _items.Enqueue(labeledText.Trim());
            return true;
        }
    }

    /// <summary>Снять всё накопленное одним блоком (FIFO); пусто → пустой список.</summary>
    public List<string> Drain()
    {
        lock (_gate)
        {
            if (_items.Count == 0) return new List<string>();
            var all = new List<string>(_items);
            _items.Clear();
            return all;
        }
    }

    /// <summary>Commit the final reply only if no clarification raced it.</summary>
    internal bool TrySealIfEmpty()
    {
        lock (_gate)
        {
            if (_items.Count > 0) return false;
            _closed = true;
            return true;
        }
    }

    /// <summary>Закрыть очередь: turn завершён/отменён, тред сменился. Возвращает
    /// недоставленный остаток — вызывающий решает, как его направить обычным
    /// путём (принятое уточнение не теряется молча, в новый тред не перетекает —
    /// маршрут его выбирает вызывающий).</summary>
    public List<string> Close()
    {
        lock (_gate)
        {
            _closed = true;
            var rest = new List<string>(_items);
            _items.Clear();
            return rest;
        }
    }

    /// <summary>Формат блока реплик для user-сообщения модели: строки уже несут
    /// метки канала — модель различает голос юзера и текст из поля ввода.</summary>
    public static string FormatForModel(IReadOnlyList<string> items) =>
        UiText.Tr(
            "Реплики пользователя, пришедшие, пока ты работал, — учти их в ответе и продолжай задачу:",
            "Owner input that arrived while you were working — account for it in your reply and continue the task:")
        + "\n" + string.Join('\n', items);
}
