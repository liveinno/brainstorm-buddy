using System.Globalization;
using System.Windows;
using BrainstormBuddy.Routines;
using BrainstormBuddy.WebSearch;

namespace BrainstormBuddy;

public partial class SettingsWindow
{
    private void PopulateRoutinePaidSearchEditor(ScheduledRoutine? routine)
    {
        RoutinePaidSearchPanel.Visibility = routine?.Kind == RoutineKind.MorningBrief
            ? Visibility.Collapsed : Visibility.Visible;
        var settings = routine?.PaidSearch ?? RoutinePaidSearchSettings.Default;
        RoutinePaidSearchConsentCheck.IsChecked = settings.Allowed;
        RoutinePaidSearchReuseCacheCheck.IsChecked = settings.ReuseCache;
        // Offer small initial caps only on explicit opt-in. They have no effect while off.
        var suggestCaps = !settings.Allowed && settings.MaxQueriesPerRun == 0 && settings.MaxRublesPerRun == 0;
        RoutinePaidSearchRequestLimitBox.Text = (suggestCaps ? 1 : settings.MaxQueriesPerRun)
            .ToString(CultureInfo.InvariantCulture);
        RoutinePaidSearchRubleLimitBox.Text = FormatRoutineRubles(suggestCaps ? 0.05m : settings.MaxRublesPerRun);
    }

    private bool TryReadRoutinePaidSearchEditor(ScheduledRoutine? existing, out RoutinePaidSearchSettings settings)
    {
        settings = existing?.PaidSearch ?? RoutinePaidSearchSettings.Default;
        if (existing?.Kind == RoutineKind.MorningBrief)
            return true;

        var reuseCache = RoutinePaidSearchReuseCacheCheck.IsChecked == true;
        if (RoutinePaidSearchConsentCheck.IsChecked != true)
        {
            settings = settings with { Allowed = false, ReuseCache = reuseCache };
            return true;
        }
        if (!int.TryParse(RoutinePaidSearchRequestLimitBox.Text.Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var queries))
        {
            RoutineSaveStatusText.Text = App.TT("L_RoutinePaidSearch_ErrQueries",
                "Введите целое неотрицательное число запросов за запуск.");
            RoutinePaidSearchRequestLimitBox.Focus();
            return false;
        }
        // Accept either decimal separator, never a grouping separator.
        var amount = RoutinePaidSearchRubleLimitBox.Text.Trim().Replace(',', '.');
        if (!decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rubles)
            || !XmlStockBudgetLimits.IsSupportedRubles(rubles))
        {
            RoutineSaveStatusText.Text = string.Format(App.TT("L_RoutinePaidSearch_ErrRubles",
                "Введите сумму от 0 до {0} ₽. Допустимо до шести знаков после запятой."),
                FormatRoutineRubles(XmlStockBudgetLimits.MaximumRubles));
            RoutinePaidSearchRubleLimitBox.Focus();
            return false;
        }
        settings = new(true, queries, rubles, reuseCache);
        return true;
    }

    private bool ConfirmRoutinePaidSearch(ScheduledRoutine routine, RoutinePaidSearchSettings settings) =>
        ConfirmXmlStockAction(
            string.Format(App.TT("L_RoutinePaidSearch_Confirm",
                "Разрешить отправлять запросы задания «{0}» в XMLStock? За запуск можно отправить до {1} платных запросов на сумму до {2} ₽ по оценке. Общие лимиты тоже действуют."),
                routine.Name, settings.MaxQueriesPerRun, FormatRoutineRubles(settings.MaxRublesPerRun)),
            App.TT("L_RoutinePaidSearch_Consent", "Разрешить платный поиск для этого задания"),
            App.TT("L_RoutinePaidSearch_Title", "Платный поиск (XMLStock)"));

    private static string FormatRoutineRubles(decimal amount) =>
        amount.ToString("0.######", CultureInfo.CurrentCulture);

    private void ShowRoutineRunDetails(RoutineRun run)
    {
        var detailText = run.Status is RoutineRunResult.Error or RoutineRunResult.Blocked
            && run.ErrorText is { Length: > 0 } error
            ? error
            : string.IsNullOrEmpty(run.OutputText) ? App.TT("L_Routine_NoOutput", "(нет вывода)") : run.OutputText;
        // Мета-строка над выводом: длительность/токены/инструменты/доставка.
        var meta = RoutineRunVm.BuildRunMeta(run);
        RoutineRunOutputBox.Text = meta.Length > 0 ? meta + "\n\n" + detailText : detailText;
        if (run.PaidSearchUsage is not { } usage)
        {
            RoutineRunSearchUsageText.Visibility = run.Status == RoutineRunResult.Running
                ? Visibility.Collapsed : Visibility.Visible;
            RoutineRunSearchUsageText.Text = App.TT("L_RoutinePaidSearch_UsageUnavailable",
                "Платный поиск: нет данных о расходах за этот запуск.");
            return;
        }

        var text = string.Format(App.TT("L_RoutinePaidSearch_Usage",
            "Платный поиск: отправлено запросов — {0} · оценка расходов — {1} ₽ · из кеша — {2}"),
            usage.Attempts, FormatRoutineRubles(usage.EstimatedRubles), usage.CacheHits);
        if (usage.UnknownRubles > 0)
            text += string.Format(App.TT("L_RoutinePaidSearch_UnknownUsage", " · расход не подтверждён, до {0} ₽"),
                FormatRoutineRubles(usage.UnknownRubles));
        RoutineRunSearchUsageText.Text = text;
        RoutineRunSearchUsageText.Visibility = Visibility.Visible;
    }
}
