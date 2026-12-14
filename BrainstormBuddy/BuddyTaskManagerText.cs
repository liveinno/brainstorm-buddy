using System.Globalization;
using BrainstormBuddy.Voice;
using BrainstormBuddy.Voice.Tts;

namespace BrainstormBuddy;

internal sealed class BuddyTaskManagerText(string language)
{
    internal string Language { get; } = language;
    private readonly CultureInfo _culture = CultureInfo.GetCultureInfo(language == "en" ? "en-US" : "ru-RU");

    internal string T(string en, string ru) => Language == "en" ? en : ru;
    internal string F(string en, string ru, params object?[] args) => string.Format(_culture, T(en, ru), args);
    internal string Title => T("Task Manager", "Диспетчер задач");
    internal string Bytes(long? bytes) => bytes switch
    {
        null => "—",
        < 1024 => F("{0:N0} B", "{0:N0} Б", bytes.Value),
        < 1048576 => F("{0:N1} KiB", "{0:N1} КиБ", bytes.Value / 1024d),
        _ => MiB((ulong)bytes.Value),
    };
    internal string Unavailable => T("Unavailable", "Недоступно");
    internal string Cpu(double? percent) => percent is { } value ? F("{0:N1} %", "{0:N1} %", value) : "—";
    internal string MiB(ulong? bytes) => bytes is { } value ? F("{0:N1} MiB", "{0:N1} МиБ", BuddyTaskManagerMetrics.ToMiB(value)) : "—";

    internal string Capture(BuddyTaskManagerAudioActivity audio)
    {
        string state = !audio.CaptureOpen ? T("Capture closed", "Захват закрыт")
            : audio.Muted ? T("Capture open, muted", "Захват открыт, звук отключён")
            : T("Capture open", "Захват открыт");
        return audio.VadSamples is { } count
            ? F("{0} · {1:N0} samples in VAD ({2:N1} KiB of sample data)",
                "{0} · {1:N0} отсчётов в VAD ({2:N1} КиБ данных)",
                state, count, BuddyTaskManagerMetrics.VadSamplePayloadBytes(count) / 1024d)
            : state;
    }

    internal string Stt(BuddyTaskManagerActivity info)
    {
        string engine = info.SttEngine switch
        {
            "native3" => "GigaAM v3",
            "native" => "GigaAM",
            "whisper" => "Whisper",
            "remote" => T("External engine", "Внешний движок"),
            null => T("No engine reported", "Нет данных о движке"),
            var name => name,
        };
        return info.SttQueued is { } queued
            ? F("{0} · {1:N0} queued, {2:N0} in flight", "{0} · {1:N0} в очереди, {2:N0} в обработке", engine, queued, info.SttInFlight)
            : F("{0} · Queue unavailable · {1:N0} in flight", "{0} · Очередь недоступна · {1:N0} в обработке", engine, info.SttInFlight);
    }

    internal string Voice(VoiceTransportState state) => state switch
    {
        VoiceTransportState.Connecting => T("Connecting", "Подключается"),
        VoiceTransportState.Ready => T("Ready", "Готово"),
        VoiceTransportState.Listening => T("Listening", "Слушает"),
        VoiceTransportState.Thinking => T("Processing", "Обрабатывает"),
        VoiceTransportState.Speaking => T("Speaking", "Говорит"),
        VoiceTransportState.Faulted => T("Session error", "Ошибка сессии"),
        _ => T("No active session", "Нет активной сессии"),
    };

    internal string Tts(LocalTtsEngineStatus? status) => status switch
    {
        { IsLoaded: true } loaded => F("Reported loaded: {0} · {1}", "Загружен: {0} · {1}", loaded.DisplayName, loaded.ActiveBackend),
        { Available: false } unavailable => F("Reported unavailable: {0}", "Недоступен: {0}", unavailable.DisplayName),
        _ => T("No loaded engine reported", "Нет данных о загруженном движке"),
    };

    internal string Ocr(BuddyTaskManagerActivity info) => F(
        "{0} · Pending snapshots (including held): {1:N0}", "{0} · Снимков в очереди (включая отложенные): {1:N0}",
        info.OcrWatcherRunning ? T("Watching screen", "Наблюдение за экраном") : T("Watcher stopped", "Наблюдение остановлено"),
        info.PendingOcrSnapshots);

    internal string Chat(BuddyTaskManagerActivity info)
    {
        string state = info.LlmDisabled ? T("Disabled", "Отключён")
            : info.LlmPaused ? T("Paused", "Пауза") : T("Enabled", "Включён");
        return F("{0} · Meeting tokens: {1:N0}", "{0} · Токенов встречи: {1:N0}", state, info.MeetingLlmTokens);
    }

    internal string Mcp(BuddyTaskManagerActivity info) => F(
        "Named pipe: {0} · HTTP: {1}", "Именованный канал: {0} · HTTP: {1}",
        Listening(info.McpPipeRunning), Listening(info.McpHttpRunning));

    private string Listening(bool value) => value ? T("listening", "слушает") : T("not listening", "не слушает");
}
