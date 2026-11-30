using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Core.Security;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// Инструменты сейфа паролей (BB-086). Жёсткий контракт утечек:
///  - vault_list отдаёт модели ТОЛЬКО метаданные (alias/domain/login/label/kind) —
///    секрета там нет физически (VaultEntryMeta не хранит его).
///  - vault_autofill ведёт секрет по цепочке SecretVault → vault_fill → страница.
///    Модель получает лишь статус (filled | 2fa_required | domain_mismatch |
///    form_not_found | unavailable) — ни один символ секрета не возвращается
///    и не логируется; проверка домена — в C# ДО выдачи секрета и повторно
///    в контексте страницы исполнителем vault_fill.
/// </summary>
public sealed class VaultListTool : BuddyToolBase
{
    private readonly Func<SecretVault?> _getVault;

    public VaultListTool(Func<SecretVault?> getVault) : base(
        "vault.list", "vault_list",
        "List saved password vault entries — metadata only (alias, domain, login, label, kind). NEVER returns secrets; use vault_autofill to fill a login form on the matching domain.",
        BuddyToolGroup.Browser, BuddyToolRisk.Low,
        Schema(new JsonObject()))
        => _getVault = getVault;

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
    {
        var vault = _getVault();
        return Task.FromResult(vault == null
            ? BuddyToolAvailability.Unavailable("password vault is not configured")
            : BuddyToolAvailability.Ok);
    }

    public override Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var vault = _getVault();
        if (vault == null)
            return Task.FromResult(UnavailableResult("password vault is not configured"));
        var entries = new JsonArray();
        foreach (var m in vault.ListMeta())
        {
            entries.Add(new JsonObject
            {
                ["alias"] = m.Alias,
                ["domain"] = m.Domain,
                ["login"] = m.Login,
                ["label"] = m.Label,
                ["kind"] = m.Kind,
                // notes сознательно не отдаём модели — владелец может держать там
                // подсказки-комментарии; UI показывает, LLM не видит.
            });
        }
        return Task.FromResult(BuddyToolResult.Success(new JsonObject
        {
            ["ok"] = true,
            ["count"] = entries.Count,
            ["entries"] = entries,
        }));
    }
}

/// <summary>
/// vault_autofill(alias, tab?, submit?): слепое заполнение логин-формы.
/// Порядок: URL активной вкладки (snapshot) → строгая проверка домена в C#
/// (SecretVault.DomainMatches: точный хост или поддомен eTLD+1, http только
/// для явно http-записей) → vault_fill в исполнителе, который повторно
/// сверяет location.hostname, ищет login/password-поля, заполняет их
/// (input/change события для React/Vue/SPA) и детектит 2FA/OTP-поле.
/// Любое расхождение домена — ответ domain_mismatch БЕЗ передачи секрета.
/// </summary>
public sealed class VaultAutofillTool : BrowserToolBase
{
    private readonly Func<SecretVault?> _getVault;

    public VaultAutofillTool(IBrowserRelayClient? relay, Func<SecretVault?> getVault) : base(
        relay, "vault.autofill", "vault_autofill",
        "Fill the login form on the CURRENT browser tab with a saved vault entry: finds the entry by alias, verifies the page domain matches the entry domain, fills login+password and reports status. The secret is NEVER revealed to the model — only a status is returned: filled | 2fa_required | domain_mismatch | form_not_found | unavailable.",
        BuddyToolRisk.High,
        Schema(new JsonObject
        {
            ["alias"] = Prop("string", "Vault entry alias (see vault_list)."),
            ["tab"] = Prop("string", "Optional tab id (default current)."),
            ["submit"] = Prop("boolean", "Also submit the form after filling (default false)."),
        }, "alias"),
        requiresConfirmation: true)
        => _getVault = getVault;

    public override async Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
    {
        if (_getVault() == null)
            return BuddyToolAvailability.Unavailable("password vault is not configured");
        return await base.CheckAvailabilityAsync(context, ct).ConfigureAwait(false);
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var alias = GetString(arguments, "alias");
        if (string.IsNullOrWhiteSpace(alias))
            return InvalidArgs("alias is required");
        var vault = _getVault();
        if (vault == null)
            return UnavailableResult("password vault is not configured");
        if (Relay == null)
            return UnavailableResult("browser backend is not configured");

        try
        {
            // 1) URL вкладки из браузерного бэкенда (snapshot отдаёт location.href).
            var snap = await Relay.SendAsync("snapshot", new JsonObject
            {
                ["tab"] = GetString(arguments, "tab"),
            }, ct).ConfigureAwait(false);
            if (snap?["ok"]?.GetValue<bool>() != true)
                return Fail("browser-backend-error",
                    (string?)snap?["error"] ?? "browser backend snapshot failed");
            var pageUrl = (string?)snap["url"];

            // 2) Строгая проверка домена в C# — секрет существует в памяти
            //    только если страница на ожидаемом домене.
            var resolved = vault.TryResolveForDomain(alias.Trim(), pageUrl);
            switch (resolved.Status)
            {
                case VaultResolveStatus.NotFound:
                    return BuddyToolResult.Success(new JsonObject
                    {
                        ["ok"] = false,
                        ["status"] = "not_found",
                        ["alias"] = alias.Trim(),
                    });
                case VaultResolveStatus.DomainMismatch:
                    return BuddyToolResult.Success(new JsonObject
                    {
                        ["ok"] = false,
                        ["status"] = "domain_mismatch",
                        ["expected_domain"] = resolved.ExpectedDomain,
                        ["actual_domain"] = resolved.ActualHost,
                    });
                case VaultResolveStatus.Unavailable:
                    return BuddyToolResult.Success(new JsonObject
                    {
                        ["ok"] = false,
                        ["status"] = "unavailable",
                        ["reason"] = "secret cannot be decrypted on this account",
                    });
            }

            // 3) Секрет уходит только в браузерную команду; ответ — статус без него.
            var fill = await Relay.SendAsync("vault_fill", new JsonObject
            {
                ["tab"] = GetString(arguments, "tab"),
                ["expectedHost"] = HostOf(resolved.ExpectedDomain),
                ["login"] = LoginOf(vault, alias.Trim()),
                ["password"] = resolved.Secret,
                ["submit"] = GetBool(arguments, "submit", false),
            }, ct).ConfigureAwait(false);

            if (fill?["ok"]?.GetValue<bool>() != true)
            {
                var status = (string?)fill?["status"];
                var output = new JsonObject
                {
                    ["ok"] = false,
                    ["status"] = string.IsNullOrEmpty(status) ? "unavailable" : status,
                };
                if (fill?["expected_domain"] is JsonValue ed) output["expected_domain"] = ed.DeepClone();
                if (fill?["actual_domain"] is JsonValue ad) output["actual_domain"] = ad.DeepClone();
                var err = (string?)fill?["error"];
                if (!string.IsNullOrEmpty(err)) output["error"] = err;
                return BuddyToolResult.Success(output);
            }
            var result = new JsonObject
            {
                ["ok"] = true,
                ["status"] = (string?)fill["status"] ?? "filled",
                ["alias"] = alias.Trim(),
                ["domain"] = resolved.ExpectedDomain,
            };
            if (fill["submitted"]?.GetValue<bool>() == true)
                result["submitted"] = true;
            // Скруббер на всякий случай убирает отражённые секрет-поля, если
            // исполнитель когда-либо их вернёт — в модель они не уйдут.
            BrowserToolBase.ScrubSecrets(result);
            return BuddyToolResult.Success(result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("vault-autofill-failed", ex.Message);
        }
    }

    /// <summary>Хост ожидаемого домена записи для повторной проверки на странице.</summary>
    private static string? HostOf(string? expectedDomain)
    {
        if (string.IsNullOrEmpty(expectedDomain)) return null;
        return SecretVault.TryNormalizeDomain(expectedDomain, out _, out var host, out _)
            ? host : null;
    }

    /// <summary>Логин записи — часть формы, не секрет; идёт в страницу вместе с паролем.</summary>
    private static string? LoginOf(SecretVault vault, string alias)
    {
        foreach (var m in vault.ListMeta())
            if (string.Equals(m.Alias, alias, StringComparison.Ordinal))
                return m.Login;
        return null;
    }
}
