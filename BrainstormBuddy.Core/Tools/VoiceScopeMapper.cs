using BrainstormBuddy.Voice;

namespace BrainstormBuddy.Tools;

/// <summary>
/// Отображение декларативного <see cref="VoiceDelegationScope"/> голосовой
/// делегации на структурный <see cref="BuddyToolScope"/> единого gate.
/// Неизвестное значение → Full (исторический full_auto был дефолтом Voice).
/// </summary>
public static class VoiceScopeMapper
{
    /// <summary>
    /// Группы, не подлежащие сужению делегированным scope: веб, браузер и
    /// десктоп — актуаторные инструменты задачи (открыть/прочитать страницу,
    /// проверить факт, посмотреть/подействовать на окно), а не источники
    /// контекста. Их выкидывание из scope выдавало OUT_OF_SCOPE на
    /// browser_extension_status/web_fetch прямо после того, как Omni только
    /// что работала с браузером (кейс 2026-11-26): делегация шла в узком
    /// scope «current_meeting» и теряла браузерный набор. BB-082: desktop-*
    /// добавлены по той же причине — контроль/наблюдение десктопа это
    /// актуатор задачи, а не память встречи. Политика (AskEach/Deny) и
    /// тумблеры (DesktopControlEnabled) над scope применяются независимо —
    /// включение сюда не превращается в «всегда разрешено».
    /// </summary>
    private static readonly BuddyToolGroup[] AlwaysIncluded =
    {
        BuddyToolGroup.Browser,
        BuddyToolGroup.Web,
        BuddyToolGroup.DesktopObservation,
        BuddyToolGroup.DesktopControl,
    };

    public static BuddyToolScope Map(VoiceDelegationScope scope) => scope switch
    {
        VoiceDelegationScope.CurrentMeeting => ScopeOf(
            BuddyToolGroup.MemoryMeetings,
            BuddyToolGroup.BuddyWindow),

        // Текущая встреча + история памяти + документы встречи.
        VoiceDelegationScope.MemoryAndPastMeetings => ScopeOf(
            BuddyToolGroup.MemoryMeetings,
            BuddyToolGroup.BuddyWindow,
            BuddyToolGroup.Documents),

        VoiceDelegationScope.Attachments => ScopeOf(
            BuddyToolGroup.MemoryMeetings,
            BuddyToolGroup.BuddyWindow,
            BuddyToolGroup.Documents),

        VoiceDelegationScope.Mcp => ScopeOf(
            BuddyToolGroup.MemoryMeetings,
            BuddyToolGroup.BuddyWindow,
            BuddyToolGroup.Documents,
            BuddyToolGroup.Mcp),

        VoiceDelegationScope.FullAuto => BuddyToolScope.Full,
        _ => BuddyToolScope.Full,
    };

    private static BuddyToolScope ScopeOf(params BuddyToolGroup[] contextGroups) =>
        new(new HashSet<BuddyToolGroup>(contextGroups.Concat(AlwaysIncluded)));
}
