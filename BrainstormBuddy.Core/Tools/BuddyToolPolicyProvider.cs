using BrainstormBuddy.Config;

namespace BrainstormBuddy.Tools;

/// <summary>
/// Разрешение политики из <see cref="BuddyToolsConfig"/>: actor-specific tool →
/// shared tool → actor-specific group → shared group → базовый режим актора.
/// Inherit пропускает уровень. Delegation — пересечение Voice и MainLlm
/// (Deny > AskEach > AllowAll). Неизвестный actor/режим → Deny.
/// </summary>
public sealed class ConfigBuddyToolPolicyProvider : IBuddyToolPolicyProvider, IBuddyToolPolicyVersioned, IBuddyToolPolicyExplainer
{
    private readonly Func<BuddyToolsConfig?> _getConfig;

    /// <param name="getConfig">Живой доступ к секции (читается на каждый вызов — policy меняется на лету).</param>
    public ConfigBuddyToolPolicyProvider(Func<BuddyToolsConfig?> getConfig)
    {
        _getConfig = getConfig ?? throw new ArgumentNullException(nameof(getConfig));
    }

    public bool AllowExternalDataShortcuts => _getConfig()?.AllowExternalDataShortcuts == true;
    public bool AllowAllMainChatTools => _getConfig()?.AllowAllMainChatTools == true;

    /// <summary>Стабильная строка-«версия» текущего снимка политик (для ResumeToken).</summary>
    public string PolicyVersion
    {
        get
        {
            var cfg = _getConfig();
            if (cfg == null) return "none";
            var g = string.Join(",", cfg.GroupOverrides.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
            var t = string.Join(",", cfg.ToolOverrides.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
            return $"{cfg.VoicePolicy}|{cfg.MainLlmPolicy}|{cfg.MemoryToolsPolicy}|g:{g}|t:{t}|external:{cfg.AllowExternalDataShortcuts}|chat:{cfg.AllowAllMainChatTools}";
        }
    }

    public BuddyPolicyDecision Resolve(BuddyToolOrigin origin, BuddyToolDescriptor tool)
        => Explain(origin, tool).Decision;

    /// <summary>Эффективное решение + источник правила (матрица та же, что у Resolve).</summary>
    public BuddyPolicyExplanation Explain(BuddyToolOrigin origin, BuddyToolDescriptor tool)
    {
        var cfg = _getConfig();
        if (cfg == null || origin == null || tool == null)
            return new BuddyPolicyExplanation(
                BuddyPolicyDecision.Deny, BuddyPolicyMode.Deny, BuddyPolicySource.SafeDefault);

        // Делегированный вызов: пересечение Voice и MainLlm. Deny сильнее всего,
        // затем AskEach; равные — AllowAll. Источник показываем выигравшей стороны.
        if (origin.Actor == BuddyToolActor.Delegation)
        {
            var voice = ExplainForActor(cfg, BuddyToolActor.Voice, tool);
            var main = ExplainForActor(cfg, BuddyToolActor.MainLlm, tool);
            var winner = (int)voice.Decision >= (int)main.Decision ? voice : main;
            return winner with { SourceKey = $"delegation:{winner.SourceKey ?? winner.Source.ToString()}" };
        }

        var rule = ExplainForActor(cfg, origin.Actor, tool);
        return cfg.AllowAllMainChatTools && origin is { Actor: BuddyToolActor.MainLlm, IsInteractiveMainChat: true } &&
            rule.Decision == BuddyPolicyDecision.Ask
            ? new(BuddyPolicyDecision.Allow, BuddyPolicyMode.AllowAll, BuddyPolicySource.MainChatConsent)
            : rule;
    }

    private static BuddyPolicyExplanation ExplainForActor(
        BuddyToolsConfig cfg, BuddyToolActor actor, BuddyToolDescriptor tool)
    {
        var actorPrefix = actor switch
        {
            BuddyToolActor.Voice => "Voice:",
            BuddyToolActor.MainLlm or BuddyToolActor.BackgroundJob or BuddyToolActor.Mcp => "MainLlm:",
            _ => null
        };
        if (actorPrefix == null)
            return new BuddyPolicyExplanation(
                BuddyPolicyDecision.Deny, BuddyPolicyMode.Deny, BuddyPolicySource.UnknownActor);

        // Новые tool-вызовы памяти/встреч — отдельная политика MemoryToolsPolicy
        // для ЛЮБОГО актора (спека BB-079); legacy-контур Main LLM
        // (ProcessMemoryDirectivesAsync, [[MEMORY_*]], автосохранение) сюда не
        // приходит и этой политикой не управляется.
        var memoryScoped = tool.Group == BuddyToolGroup.MemoryMeetings;
        var (raw, source, sourceKey) = memoryScoped
            ? (cfg.MemoryToolsPolicy, BuddyPolicySource.MemoryToolsPolicy, (string?)null)
            : actor switch
            {
                BuddyToolActor.Voice => (cfg.VoicePolicy, BuddyPolicySource.ActorPolicy, (string?)"VoicePolicy"),
                BuddyToolActor.MainLlm => (cfg.MainLlmPolicy, BuddyPolicySource.ActorPolicy, (string?)"MainLlmPolicy"),
                BuddyToolActor.BackgroundJob => (cfg.MainLlmPolicy, BuddyPolicySource.ActorPolicy, (string?)"MainLlmPolicy"),
                BuddyToolActor.Mcp => (cfg.MainLlmPolicy, BuddyPolicySource.ActorPolicy, (string?)"MainLlmPolicy"),
                _ => ((string?)null, BuddyPolicySource.UnknownActor, (string?)null)
            };

        var mode = raw != null
            ? ParseBaseMode(raw, ref source)
            : BuddyPolicyMode.Deny; // актор без политики → Deny

        if (TryGetOverride(cfg.ToolOverrides, tool.StableId, actorPrefix,
                BuddyPolicySource.ToolOverride, out var rule) ||
            TryGetOverride(cfg.GroupOverrides, tool.Group.ToString(), actorPrefix,
                BuddyPolicySource.GroupOverride, out rule))
            (mode, source, sourceKey) = rule;

        var decision = mode switch
        {
            BuddyPolicyMode.AllowAll => BuddyPolicyDecision.Allow,
            BuddyPolicyMode.AskEach => BuddyPolicyDecision.Ask,
            _ => BuddyPolicyDecision.Deny
        };
        return new BuddyPolicyExplanation(decision, mode, source, sourceKey);
    }

    private static bool TryGetOverride(
        Dictionary<string, string> overrides, string key, string actorPrefix, BuddyPolicySource source,
        out (BuddyPolicyMode Mode, BuddyPolicySource Source, string? Key) rule)
    {
        rule = default;
        if (overrides.Count == 0) return false;

        var sourceKey = actorPrefix + key;
        if (!overrides.TryGetValue(sourceKey, out var raw) ||
            raw?.Trim() is "Inherit" or "inherit")
        {
            sourceKey = key;
            if (!overrides.TryGetValue(sourceKey, out raw)) return false;
        }

        var mode = ParseModeExplained(raw, ref source);
        if (mode == BuddyPolicyMode.Inherit) return false;
        rule = (mode, source, sourceKey);
        return true;
    }

    /// <summary>Базовый режим актора: "Inherit" здесь невалиден (наследовать нечего)
    /// → Deny + InvalidValue; EffectiveMode никогда не возвращает Inherit.</summary>
    private static BuddyPolicyMode ParseBaseMode(string? mode, ref BuddyPolicySource source)
    {
        var parsed = ParseModeExplained(mode, ref source);
        if (parsed == BuddyPolicyMode.Inherit)
        {
            source = BuddyPolicySource.InvalidValue;
            return BuddyPolicyMode.Deny;
        }
        return parsed;
    }

    /// <summary>Парсинг с пометкой источника: невалидная строка → Deny + InvalidValue.</summary>
    private static BuddyPolicyMode ParseModeExplained(string? mode, ref BuddyPolicySource source)
        => mode?.Trim() switch
        {
            "AllowAll" => BuddyPolicyMode.AllowAll,
            "AskEach" => BuddyPolicyMode.AskEach,
            "Deny" => BuddyPolicyMode.Deny,
            "Inherit" or "inherit" => BuddyPolicyMode.Inherit,
            // Неизвестное/пустое — консервативно AskEach? Нет: спека требует
            // «невалидная политика → отказ». Но дефолт новых конфигов AskEach;
            // неизвестная строка — это повреждённая правка → Deny безопаснее.
            _ => DenyMarked(ref source)
        };

    private static BuddyPolicyMode DenyMarked(ref BuddyPolicySource source)
    {
        source = BuddyPolicySource.InvalidValue;
        return BuddyPolicyMode.Deny;
    }
}
