using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using BrainstormBuddy.Config;
using BrainstormBuddy.WebSearch;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace BrainstormBuddy;

/// <summary>Host-owned actions. Only a confirmed test or explicit balance refresh may use the network.</summary>
public sealed class XmlStockSettingsCallbacks
{
    /// <summary>Local, side-effect-free preview against saved settings, credentials and the shared ledger.</summary>
    public Func<XmlStockProbeRequest, XmlStockProbePreparation>? PrepareProbe { get; init; }

    /// <summary>Revalidate the exact plan against the shared ledger before one send, then return a safe status. Never retry.</summary>
    public Func<XmlStockProbePlan, CancellationToken, Task<XmlStockProbeResult>>? RunProbeAsync { get; init; }

    /// <summary>Thread-safe, local snapshot. Called from a background thread while the panel is visible.</summary>
    public Func<XmlStockQuota?>? ReadUsage { get; init; }

    /// <summary>Only supply a documented free, read-only provider operation. Unavailable is null, not zero.</summary>
    public Func<CancellationToken, Task<XmlStockBalance?>>? ReadBalanceAsync { get; init; }
}

public partial class SettingsWindow
{
    private static readonly XmlStockService[] XmlStockServices = Enum.GetValues<XmlStockService>();
    // Provider IDs from XMLStock's geotargets-google.csv and geotargets-yandex.csv, not shared between providers.
    private static readonly (string Label, int Google, int? Yandex)[] XmlStockRegions =
    [
        ("L_Web_RegionMoscow", 1011969, 213), ("L_Web_RegionPetersburg", 1012040, 2),
        ("L_Web_RegionKazan", 1012054, 43), ("L_Web_RegionYekaterinburg", 1012052, 54),
        ("L_Web_RegionNovosibirsk", 1011984, 65), ("L_Web_RegionLondon", 1006886, null),
        ("L_Web_RegionNewYork", 1023191, null), ("L_Web_RegionRussia", 2643, 225),
        ("L_Web_RegionUs", 2840, 84), ("L_Web_RegionUk", 2826, 102), ("L_Web_RegionGermany", 2276, 96)
    ];
    private static readonly (string Value, string Label)[] XmlStockLanguages =
    [
        ("en", "L_Web_LangEn"), ("ru", "L_Web_LangRu"), ("de", "L_Web_LangDe"), ("fr", "L_Web_LangFr"),
        ("es", "L_Web_LangEs"), ("uk", "L_Web_LangUk"), ("be", "L_Web_LangBe"), ("id", "L_Web_LangId"),
        ("kk", "L_Web_LangKk"), ("tt", "L_Web_LangTt"), ("tr", "L_Web_LangTr")
    ];

    private readonly Dictionary<XmlStockService, string> _xmlStockScopes = new();
    private readonly Dictionary<XmlStockService, string> _xmlStockVerified = new();
    private XmlStockCredentialStore _xmlStockCredentials = null!;
    private XmlStockSettingsCallbacks _xmlStockCallbacks = new();
    private XmlStockProbePlan? _xmlStockPlan;
    private XmlStockProbeStatus? _xmlStockProbeBlock;
    private CancellationTokenSource? _xmlStockProbeCancellation;
    private CancellationTokenSource? _xmlStockBalanceCancellation;
    private XmlStockBalance? _xmlStockBalance;
    private XmlStockQuota? _xmlStockUsage;
    private bool _xmlStockReadingUsage;
    private int _xmlStockUsageRevision;
    private bool _xmlStockInitialized;
    private bool _xmlStockConnectionsLoaded;

    public void ConfigureXmlStock(XmlStockCredentialStore credentials, XmlStockSettingsCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(callbacks);
        _xmlStockCredentials = credentials;
        _xmlStockCallbacks = callbacks;
        _xmlStockBalance = null;
        _xmlStockUsage = null;
        _xmlStockUsageRevision++;
        CancelXmlStockActions();
        RenderXmlStockBalance();
        RenderXmlStockUsage();
        if (XmlStockPanel.IsVisible)
        {
            RefreshXmlStockConnections();
            _ = RefreshXmlStockUsageAsync();
        }
        UpdateXmlStockActions();
    }

    private void InitializeXmlStockSettings()
    {
        _xmlStockCredentials = new XmlStockCredentialStore(() => App.Current.AppDataDir);
        PopulateXmlStockFilters();
        XmlStockCredentialServiceCombo.SelectedIndex = 0;
        XmlStockProbeServiceCombo.SelectedIndex = 0;
        XmlStockRateKindCombo.SelectedIndex = 0;
        XmlStockRateValidityCombo.SelectedIndex = 1;
        _xmlStockInitialized = true;
        LoadXmlStockDraft();
        RenderXmlStockConnections();
        RenderXmlStockBalance();
        RenderXmlStockUsage();
        UpdateXmlStockActions();

        var usageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        usageTimer.Tick += (_, _) => _ = RefreshXmlStockUsageAsync();
        XmlStockPanel.IsVisibleChanged += (_, _) =>
        {
            if (XmlStockPanel.IsVisible)
            {
                RefreshXmlStockConnections();
                RenderXmlStockRate();
                _ = RefreshXmlStockUsageAsync();
                usageTimer.Start();
            }
            else
            {
                usageTimer.Stop();
                ClearXmlStockCredentialInputs();
                CancelXmlStockActions();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                LoadXmlStockDraft();
                XmlStockPriceBox.Clear();
                XmlStockCredentialStatusText.Text = string.Empty;
                XmlStockConfigStatusText.Text = string.Empty;
                XmlStockRateStatusText.Text = string.Empty;
                XmlStockProbeStatusText.Text = string.Empty;
            }
        };
        XmlStockConnectionExpander.Collapsed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, XmlStockConnectionExpander)) ClearXmlStockCredentialInputs();
        };
        XmlStockManualConnectionExpander.Collapsed += (_, _) =>
        {
            XmlStockUserBox.Clear();
            XmlStockKeyBox.Clear();
        };
        XmlStockProbeExpander.Collapsed += (_, e) => { if (ReferenceEquals(e.Source, XmlStockProbeExpander)) RefreshXmlStockProbePreview(); };
        LanguageCombo.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, LanguageCombo)) return;
            RenderXmlStockConnections();
            RenderXmlStockRate();
            RenderXmlStockUsage();
            RenderXmlStockBalance();
            RenderXmlStockProbePlan();
            OnXmlStockModeChanged(this, e);
        };
        Closed += (_, _) => { usageTimer.Stop(); CancelXmlStockActions(); };
    }

    private void PopulateXmlStockFilters()
    {
        AddXmlStockOption(XmlStockGoogleRegionCombo, null, "L_Web_DefaultFilter");
        AddXmlStockOption(XmlStockLiveRegionCombo, null, "L_Web_DefaultFilter");
        AddXmlStockOption(XmlStockProxyRegionCombo, null, "L_Web_DefaultFilter");
        foreach (var (label, google, yandex) in XmlStockRegions)
        {
            AddXmlStockOption(XmlStockGoogleRegionCombo, google, label);
            if (yandex == null) continue;
            AddXmlStockOption(XmlStockLiveRegionCombo, yandex, label);
            AddXmlStockOption(XmlStockProxyRegionCombo, yandex, label);
        }
        AddXmlStockOption(XmlStockGoogleLanguageCombo, null, "L_Web_DefaultFilter");
        AddXmlStockOption(XmlStockLiveLanguageCombo, null, "L_Web_DefaultFilter");
        foreach (var (value, label) in XmlStockLanguages)
        {
            if (value is "en" or "ru" or "de" or "fr" or "es" or "uk") AddXmlStockOption(XmlStockGoogleLanguageCombo, value, label);
            if (value != "es") AddXmlStockOption(XmlStockLiveLanguageCombo, value, label);
        }
        AddXmlStockOption(XmlStockImageCountryCombo, null, "L_Web_DefaultFilter");
        AddXmlStockOption(XmlStockImageCountryCombo, "ru", "L_Web_RegionRussia");
        AddXmlStockOption(XmlStockImageCountryCombo, "us", "L_Web_RegionUs");
        AddXmlStockOption(XmlStockImageCountryCombo, "gb", "L_Web_RegionUk");
        AddXmlStockOption(XmlStockImageCountryCombo, "de", "L_Web_RegionGermany");
    }

    private static void AddXmlStockOption(ComboBox combo, object? value, string label)
    {
        var item = new ComboBoxItem { Tag = value };
        item.SetResourceReference(ContentControl.ContentProperty, label);
        combo.Items.Add(item);
    }

    private void SelectXmlStockFilter(ComboBox combo, object? value)
    {
        if (value == null) { combo.SelectedIndex = 0; return; }
        combo.SelectedValue = value;
        // Preserve a valid saved region/country that isn't in the compact list of named places.
        if (combo.SelectedIndex >= 0) return;
        var item = new ComboBoxItem { Tag = value, Content = XmlStockText("L_Web_SavedFilterFmt", value) };
        combo.Items.Add(item);
        combo.SelectedItem = item;
    }

    private static object? XmlStockSelection(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag;

    private void LoadXmlStockDraft()
    {
        var settings = _vm.Config.XmlStock;
        var filters = settings.Filters;
        XmlStockModeCombo.SelectedValue = _xmlStockConnectionsLoaded && _xmlStockScopes.Count == 0 ? XmlStockMode.Off : settings.Mode;
        if (settings.PreferredSource == null) XmlStockSourceCombo.SelectedIndex = 0;
        else XmlStockSourceCombo.SelectedValue = settings.PreferredSource;
        XmlStockFallbackCheck.IsChecked = settings.UseFreeFallback;
        XmlStockGoogleAiCheck.IsChecked = settings.AllowGoogleAiOverview;
        XmlStockTurboCheck.IsChecked = settings.AllowYandexLiveTurbo;
        XmlStockTaskRequestsBox.Text = settings.Budget.TaskRequests.ToString(XmlStockCulture);
        XmlStockDayRequestsBox.Text = settings.Budget.DayRequests.ToString(XmlStockCulture);
        XmlStockMonthRequestsBox.Text = settings.Budget.MonthRequests.ToString(XmlStockCulture);
        XmlStockDayRublesBox.Text = FormatXmlStockRubles(settings.Budget.DayRubles);
        XmlStockMonthRublesBox.Text = FormatXmlStockRubles(settings.Budget.MonthRubles);
        SelectXmlStockFilter(XmlStockGoogleRegionCombo, filters.GoogleRegionId);
        SelectXmlStockFilter(XmlStockLiveRegionCombo, filters.YandexLiveRegionId);
        SelectXmlStockFilter(XmlStockProxyRegionCombo, filters.YandexProxyRegionId);
        SelectXmlStockFilter(XmlStockGoogleLanguageCombo, filters.GoogleLanguage);
        SelectXmlStockFilter(XmlStockLiveLanguageCombo, filters.YandexLiveLanguage);
        SelectXmlStockFilter(XmlStockImageCountryCombo, filters.GoogleImageCountry);
        SelectXmlStockFilter(XmlStockDeviceCombo, filters.Device);
        XmlStockPeriodCombo.SelectedValue = filters.Period;
        XmlStockSafeSearchCheck.IsChecked = filters.SafeSearch;
    }

    private bool TryReadXmlStockDraft(out XmlStockSettings candidate)
    {
        candidate = _vm.Config.XmlStock;
        if (!TryXmlStockCount(XmlStockTaskRequestsBox, out var task) || !TryXmlStockCount(XmlStockDayRequestsBox, out var day)
            || !TryXmlStockCount(XmlStockMonthRequestsBox, out var month) || !TryXmlStockBudget(XmlStockDayRublesBox, out var dayRubles)
            || !TryXmlStockBudget(XmlStockMonthRublesBox, out var monthRubles)) return false;

        candidate = candidate with
        {
            Mode = XmlStockSelection(XmlStockModeCombo) is XmlStockMode mode ? mode : XmlStockMode.Off,
            PreferredSource = XmlStockSelection(XmlStockSourceCombo) as XmlStockService?,
            UseFreeFallback = XmlStockFallbackCheck.IsChecked == true,
            AllowGoogleAiOverview = XmlStockGoogleAiCheck.IsChecked == true,
            AllowYandexLiveTurbo = XmlStockTurboCheck.IsChecked == true,
            Budget = new XmlStockBudgetLimits(task, day, month, dayRubles, monthRubles),
            Filters = new XmlStockSearchDefaults
            {
                GoogleRegionId = XmlStockSelection(XmlStockGoogleRegionCombo) as int?,
                YandexLiveRegionId = XmlStockSelection(XmlStockLiveRegionCombo) as int?,
                YandexProxyRegionId = XmlStockSelection(XmlStockProxyRegionCombo) as int?,
                GoogleLanguage = XmlStockSelection(XmlStockGoogleLanguageCombo) as string,
                YandexLiveLanguage = XmlStockSelection(XmlStockLiveLanguageCombo) as string,
                GoogleImageCountry = XmlStockSelection(XmlStockImageCountryCombo) as string,
                Device = XmlStockSelection(XmlStockDeviceCombo) as XmlStockDevice?,
                Period = XmlStockSelection(XmlStockPeriodCombo) is XmlStockSearchPeriod period ? period : XmlStockSearchPeriod.Any,
                SafeSearch = XmlStockSafeSearchCheck.IsChecked == true
            }
        };
        return true;
    }

    private bool ConfirmXmlStockConsents(XmlStockSettings candidate)
    {
        var saved = _vm.Config.XmlStock;
        var limits = candidate.Budget;
        var previous = saved.Budget;
        if (candidate.Mode == XmlStockMode.Automatic && (saved.Mode != XmlStockMode.Automatic ||
            limits.TaskRequests > previous.TaskRequests || limits.DayRequests > previous.DayRequests ||
            limits.MonthRequests > previous.MonthRequests || limits.DayRubles > previous.DayRubles || limits.MonthRubles > previous.MonthRubles))
        {
            if (!ConfirmXmlStockAction(XmlStockText("L_Web_AutoConfirmFmt", limits.TaskRequests, limits.DayRequests,
                    FormatXmlStockRubles(limits.DayRubles), limits.MonthRequests, FormatXmlStockRubles(limits.MonthRubles)),
                    XmlStockText("L_Save"))) return false;
        }
        return (!candidate.AllowGoogleAiOverview || saved.AllowGoogleAiOverview || ConfirmXmlStockAddOn(candidate, XmlStockRateKind.GoogleAiOverview))
            && (!candidate.AllowYandexLiveTurbo || saved.AllowYandexLiveTurbo || ConfirmXmlStockAddOn(candidate, XmlStockRateKind.YandexLiveTurbo));
    }

    private bool ConfirmXmlStockAddOn(XmlStockSettings candidate, XmlStockRateKind kind)
    {
        var name = XmlStockRateName(kind);
        var now = DateTimeOffset.UtcNow;
        if (candidate.GetActivePriceCeiling(kind, now) is not { } price)
        {
            var msg = XmlStockText("L_Web_AddOnNoRateFmt", name);
            XmlStockConfigStatusText.Text = msg;
            ShowSaveStatus(SaveFlash, msg, "ErrorBrush", autoHide: false);
            HighlightSection("web.prices");
            return false;
        }
        var accept = XmlStockText(kind == XmlStockRateKind.GoogleAiOverview ? "L_Web_AllowAi" : "L_Web_AllowTurbo");
        return ConfirmXmlStockAction(
            XmlStockText("L_Web_AddOnConfirmFmt", name, FormatXmlStockRubles(price.BaseRubles + price.SurchargeRubles)), accept);
    }

    private bool ConfirmXmlStockAction(string message, string acceptText, string? caption = null) =>
        AppMessageBox.Confirm(this, message, caption ?? XmlStockText("L_Web_Title"), acceptText,
            automationId: "XMLStockConsentDialog", automationPrefix: "XmlStockConsent");

    private bool TryXmlStockCount(TextBox editor, out int value)
    {
        if (int.TryParse(editor.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value)) return true;
        ShowXmlStockBudgetError(editor, "L_Web_InvalidCount");
        return false;
    }

    private bool TryXmlStockBudget(TextBox editor, out decimal value)
    {
        if (TryParseXmlStockRubles(editor.Text, out value)) return true;
        ShowXmlStockBudgetError(editor, "L_Web_InvalidMoney");
        return false;
    }

    private void ShowXmlStockBudgetError(TextBox editor, string key)
    {
        var message = XmlStockText(key);
        XmlStockConfigStatusText.Text = message;
        ShowSaveStatus(SaveFlash, message, "ErrorBrush", autoHide: false);
        HighlightSection(editor.Name);
    }

    private static bool TryParseXmlStockRubles(string text, out decimal value)
    {
        var input = text.Trim().Replace(',', '.'); // Decimal point only; never interpret a separator as digit grouping.
        var point = input.IndexOf('.');
        if (point >= 0 && input.AsSpan(point + 1).TrimEnd('0').Length > 6)
        {
            value = 0;
            return false;
        }
        return decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
            && XmlStockBudgetLimits.IsSupportedRubles(value);
    }

    private void OnXmlStockModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_xmlStockInitialized) return;
        var key = XmlStockSelection(XmlStockModeCombo) switch
        {
            XmlStockMode.OnRequest => "L_Web_ModeRequestHint",
            XmlStockMode.Automatic => "L_Web_ModeAutoHint",
            _ => "L_Web_ModeOffHint"
        };
        XmlStockModeHintText.SetResourceReference(TextBlock.TextProperty, key);
    }

    private void XmlStockSettingsSaved()
    {
        RefreshXmlStockProbePreview();
        XmlStockConfigStatusText.Text = string.Empty;
        _xmlStockUsageRevision++;
        if (XmlStockPanel.IsVisible) _ = RefreshXmlStockUsageAsync();
        UpdateXmlStockActions();
    }

    private bool TrySaveOnlyXmlStock(XmlStockSettings settings)
    {
        try
        {
            new ConfigLoader(App.Current.ConfigPath, App.Current.Logger).SaveXmlStockSettings(_vm.Config, settings);
            XmlStockSettingsSaved();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            XmlStockConfigStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_SaveFailed");
            return false;
        }
    }

    private void OnXmlStockStop(object sender, RoutedEventArgs e)
    {
        CancelXmlStockActions();
        var settings = _vm.Config.XmlStock with { Mode = XmlStockMode.Off };
        bool persisted = TrySaveOnlyXmlStock(settings);
        if (!persisted) _vm.Config.XmlStock = settings; // Stop this session even if the file is not writable.
        XmlStockModeCombo.SelectedValue = XmlStockMode.Off;
        XmlStockConfigStatusText.SetResourceReference(TextBlock.TextProperty,
            persisted ? "L_Web_Stopped" : "L_Web_StoppedSessionOnly");
        UpdateXmlStockActions();
    }

    private void OnXmlStockPersonalUrlSave(object sender, RoutedEventArgs e)
    {
        var url = XmlStockPersonalUrlBox.Password;
        ClearXmlStockCredentialInputs();
        if (!XmlStockCredentials.TryImportUrl(url, out var service, out var credentials))
        {
            XmlStockCredentialStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_InvalidUrl");
            return;
        }
        SaveXmlStockCredential(service, credentials);
    }

    private void OnXmlStockPairSave(object sender, RoutedEventArgs e)
    {
        var user = XmlStockUserBox.Password.Trim();
        var key = XmlStockKeyBox.Password.Trim();
        ClearXmlStockCredentialInputs();
        if (XmlStockSelection(XmlStockCredentialServiceCombo) is not XmlStockService service ||
            !XmlStockCredentials.TryCreate(user, key, out var credentials))
        {
            XmlStockCredentialStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_InvalidPair");
            return;
        }
        SaveXmlStockCredential(service, credentials);
    }

    private void SaveXmlStockCredential(XmlStockService service, XmlStockCredentials credentials)
    {
        RefreshXmlStockConnections();
        var name = XmlStockServiceName(service);
        if (_xmlStockCredentials.Matches(service, credentials))
        {
            XmlStockProbeServiceCombo.SelectedValue = service;
            ShowXmlStockCredentialSaved(service, XmlStockText("L_Web_CredentialSavedFmt", name));
            return;
        }
        var first = _xmlStockScopes.Count == 0;
        if (_xmlStockScopes.ContainsKey(service) &&
            !ConfirmXmlStockAction(XmlStockText("L_Web_CredentialReplaceFmt", name), XmlStockText("L_Web_SaveKey"))) return;
        CancelXmlStockActions();
        // A price confirmed against a previous account does not authorize charges on a replacement key.
        var saved = _vm.Config.XmlStock;
        var withoutOldConsent = ForgetXmlStockServicePrices(saved, service);
        // A profile imported without its Windows credentials must not re-arm saved automatic spending.
        if (first && withoutOldConsent.Mode != XmlStockMode.Off)
            withoutOldConsent = withoutOldConsent with { Mode = XmlStockMode.Off };
        if (!ReferenceEquals(saved, withoutOldConsent) && !TrySaveOnlyXmlStock(withoutOldConsent))
        {
            XmlStockCredentialStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_SaveFailed");
            return;
        }
        try { _xmlStockCredentials.Save(service, credentials); }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or PlatformNotSupportedException)
        {
            XmlStockCredentialStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_CredentialFailed");
            return;
        }
        ResetXmlStockServiceDraft(service);
        _xmlStockBalance = null;
        RenderXmlStockBalance();
        _xmlStockVerified.Remove(service);
        RefreshXmlStockConnections();
        XmlStockCredentialServiceCombo.SelectedValue = service;
        XmlStockProbeServiceCombo.SelectedValue = service;
        var status = XmlStockText("L_Web_CredentialSavedFmt", name);
        if (first)
        {
            bool modeSaved = TrySaveOnlyXmlStock(_vm.Config.XmlStock with { Mode = XmlStockMode.OnRequest });
            XmlStockModeCombo.SelectedValue = _vm.Config.XmlStock.Mode;
            status = modeSaved ? XmlStockText("L_Web_CredentialFirstFmt", name)
                : $"{status} {XmlStockText("L_Web_CredentialSavedModeErrorFmt", name)}";
        }
        ShowXmlStockCredentialSaved(service, status);
        RenderXmlStockRate();
    }

    private void ShowXmlStockCredentialSaved(XmlStockService service, string message)
    {
        var action = new Hyperlink(new Run(XmlStockText("L_Web_Probe")));
        action.SetResourceReference(TextElement.ForegroundProperty, "MarkdownLinkBrush");
        AutomationProperties.SetAutomationId(action, "XmlStockOpenProbeLink");
        action.Click += (_, _) =>
        {
            if (XmlStockProbeServiceCombo.IsEnabled) XmlStockProbeServiceCombo.SelectedValue = service;
            XmlStockProbeExpander.IsExpanded = true;
            XmlStockProbeExpander.BringIntoView();
            XmlStockConfirmProbeBtn.Focus();
        };
        AnnounceXmlStockStatus(XmlStockCredentialStatusText, message, action);
    }

    private void OnXmlStockCredentialRemove(object sender, RoutedEventArgs e)
    {
        ClearXmlStockCredentialInputs();
        if (XmlStockSelection(XmlStockCredentialServiceCombo) is not XmlStockService service) return;
        var name = XmlStockServiceName(service);
        if (!ConfirmXmlStockAction(XmlStockText("L_Web_RemoveConfirmFmt", name), XmlStockText("L_Web_RemoveKey"))) return;
        CancelXmlStockActions();
        try { _xmlStockCredentials.Remove(service); }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or PlatformNotSupportedException)
        {
            XmlStockCredentialStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_CredentialFailed");
            return;
        }
        _xmlStockVerified.Remove(service);
        RefreshXmlStockConnections();
        var saved = _vm.Config.XmlStock;
        var updated = ForgetXmlStockServicePrices(saved, service);
        if (_xmlStockScopes.Count == 0) updated = updated with { Mode = XmlStockMode.Off };
        if (!ReferenceEquals(saved, updated) && !TrySaveOnlyXmlStock(updated)) _vm.Config.XmlStock = updated;
        ResetXmlStockServiceDraft(service);
        _xmlStockBalance = null;
        RenderXmlStockBalance();
        AnnounceXmlStockStatus(XmlStockCredentialStatusText, XmlStockText("L_Web_CredentialRemovedFmt", name));
        RenderXmlStockRate();
    }

    private static XmlStockSettings ForgetXmlStockServicePrices(XmlStockSettings settings, XmlStockService service)
    {
        foreach (var operation in Enum.GetValues<XmlStockRateKind>())
            if (XmlStockRateService(operation) == service && settings.GetConfirmedRate(operation) != null)
                settings = settings.WithConfirmedRate(operation, null);
        return service switch
        {
            XmlStockService.Google when settings.AllowGoogleAiOverview => settings with { AllowGoogleAiOverview = false },
            XmlStockService.YandexLive when settings.AllowYandexLiveTurbo => settings with { AllowYandexLiveTurbo = false },
            _ => settings
        };
    }

    private void ResetXmlStockServiceDraft(XmlStockService service)
    {
        if (service == XmlStockService.Google) XmlStockGoogleAiCheck.IsChecked = false;
        else if (service == XmlStockService.YandexLive) XmlStockTurboCheck.IsChecked = false;
        if (XmlStockSelection(XmlStockRateKindCombo) is XmlStockRateKind kind && XmlStockRateService(kind) == service)
            XmlStockPriceBox.Clear();
    }

    private void OnXmlStockCredentialServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_xmlStockInitialized) return;
        XmlStockUserBox.Clear();
        XmlStockKeyBox.Clear();
        XmlStockCredentialStatusText.Text = string.Empty;
        UpdateXmlStockActions();
    }

    private void RefreshXmlStockConnections()
    {
        bool wasConnected = _xmlStockScopes.Count > 0;
        _xmlStockScopes.Clear();
        foreach (var service in XmlStockServices)
            if (_xmlStockCredentials.GetAccountScope(service) is { } scope) _xmlStockScopes[service] = scope;
        _xmlStockConnectionsLoaded = true;
        if (_xmlStockScopes.Count == 0) XmlStockModeCombo.SelectedValue = XmlStockMode.Off;
        else if (!wasConnected) XmlStockModeCombo.SelectedValue = _vm.Config.XmlStock.Mode;
        RenderXmlStockConnections();
        UpdateXmlStockActions();
        RefreshXmlStockProbePreview();
    }

    private void RenderXmlStockConnections()
    {
        if (_xmlStockScopes.Count == 0)
        {
            XmlStockConnectionSummary.SetResourceReference(TextBlock.TextProperty, "L_Web_NoCredentials");
            return;
        }
        var names = new List<string>(_xmlStockScopes.Count);
        foreach (var (service, scope) in _xmlStockScopes)
            names.Add(XmlStockText(
                _xmlStockVerified.TryGetValue(service, out var mark) && mark == scope
                    ? "L_Web_ConnVerifiedFmt" : "L_Web_ConnUnverifiedFmt", XmlStockServiceName(service)));
        XmlStockConnectionSummary.Text = string.Join(", ", names);
    }

    private void ClearXmlStockCredentialInputs()
    {
        XmlStockPersonalUrlBox.Clear();
        XmlStockUserBox.Clear();
        XmlStockKeyBox.Clear();
    }

    private void OnXmlStockTariffs(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://xmlstock.com/?do=tariffs") { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception)
        {
            XmlStockCredentialStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_TariffsFailed");
        }
    }

    private void OnXmlStockRateKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_xmlStockInitialized) return;
        XmlStockPriceBox.Clear();
        XmlStockRateStatusText.Text = string.Empty;
        RenderXmlStockRate();
    }

    private void OnXmlStockRateSave(object sender, RoutedEventArgs e)
    {
        if (XmlStockSelection(XmlStockRateKindCombo) is not XmlStockRateKind kind) return;
        var service = XmlStockRateService(kind);
        if (!_xmlStockCredentials.Has(service))
        {
            XmlStockRateStatusText.Text = XmlStockText("L_Web_ProbeMissingFmt", XmlStockServiceName(service));
            return;
        }
        if (!TryParseXmlStockRubles(XmlStockPriceBox.Text, out var max) || max <= 0)
        {
            XmlStockRateStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_RateInvalid");
            XmlStockPriceBox.Focus();
            return;
        }
        if (XmlStockSelection(XmlStockRateValidityCombo) is not string validity ||
            !int.TryParse(validity, NumberStyles.None, CultureInfo.InvariantCulture, out var days)) return;
        var now = DateTimeOffset.UtcNow;
        var until = now.AddDays(days);
        if (!ConfirmXmlStockAction(XmlStockText("L_Web_RateConfirmFmt", FormatXmlStockRubles(max), XmlStockRateName(kind), until.ToLocalTime()),
                XmlStockText("L_Web_SaveRate"))) return;
        var candidate = _vm.Config.XmlStock.WithConfirmedRate(kind, new XmlStockConfirmedRate(max, now, until));
        if (!TrySaveOnlyXmlStock(candidate))
        {
            XmlStockRateStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_SaveFailed");
            return;
        }
        XmlStockPriceBox.Clear();
        XmlStockRateStatusText.SetResourceReference(TextBlock.TextProperty, "L_Web_RateSaved");
        RenderXmlStockRate();
    }

    private void OnXmlStockRateRemove(object sender, RoutedEventArgs e)
    {
        if (XmlStockSelection(XmlStockRateKindCombo) is not XmlStockRateKind kind) return;
        bool saved = TrySaveOnlyXmlStock(_vm.Config.XmlStock.WithConfirmedRate(kind, null));
        XmlStockRateStatusText.SetResourceReference(TextBlock.TextProperty, saved ? "L_Web_RateRemoved" : "L_Web_SaveFailed");
        if (saved) XmlStockPriceBox.Clear();
        RenderXmlStockRate();
    }

    private void RenderXmlStockRate()
    {
        var kind = XmlStockSelection(XmlStockRateKindCombo) as XmlStockRateKind?;
        var rate = kind is { } operation ? _vm.Config.XmlStock.GetConfirmedRate(operation) : null;
        XmlStockRemoveRateBtn.IsEnabled = rate != null;
        if (rate == null)
        {
            var published = kind is { } standard ? XmlStockSettings.GetPublishedBasePrice(standard) : null;
            if (published != null && _vm.Config.XmlStock.GetActivePriceCeiling(kind!.Value, DateTimeOffset.UtcNow) != null)
                XmlStockSavedRateText.Text = XmlStockText("L_Web_RatePublishedFmt", FormatXmlStockRubles(published.BaseRubles), published.ValidUntil.ToLocalTime());
            else
                XmlStockSavedRateText.SetResourceReference(TextBlock.TextProperty, "L_Web_RateUnset");
            return;
        }
        var text = XmlStockText("L_Web_RateFmt", FormatXmlStockRubles(rate.MaxRublesPerRequest), rate.ConfirmedAt.ToLocalTime(), rate.ValidUntil.ToLocalTime());
        var now = DateTimeOffset.UtcNow;
        if (now < rate.ConfirmedAt || now >= rate.ValidUntil) text += " " + XmlStockText("L_Web_RateExpired");
        XmlStockSavedRateText.Text = text;
    }

    private void OnXmlStockProbeServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_xmlStockInitialized) return;
        XmlStockProbeStatusText.Text = string.Empty;
        RefreshXmlStockProbePreview();
    }

    private void OnXmlStockProbeExpanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, XmlStockProbeExpander)) return;
        RefreshXmlStockProbePreview();
    }

    /// <summary>Local preview: the exact plan (service, query, max price) or the blocking reason is
    /// always visible before the single confirm click. Never sends anything.</summary>
    private void RefreshXmlStockProbePreview()
    {
        if (_xmlStockProbeCancellation != null) { UpdateXmlStockActions(); return; }
        XmlStockProbePlan? plan = null;
        XmlStockProbeStatus? block = null;
        if (_xmlStockCallbacks.PrepareProbe is { } prepare
            && XmlStockSelection(XmlStockProbeServiceCombo) is XmlStockService service)
        {
            var request = new XmlStockProbeRequest(service, service == XmlStockService.Wordstat
                ? "погода москва" : "C# string site:learn.microsoft.com");
            try
            {
                var preview = prepare(request);
                if (preview.Plan is { } p && p.Request == request && p.MaximumRubles > 0
                    && XmlStockBudgetLimits.IsSupportedRubles(p.MaximumRubles)
                    && p.AccountScope == _xmlStockCredentials.GetAccountScope(service))
                    plan = p;
                else
                    block = preview.Plan == null ? preview.Status : XmlStockProbeStatus.PlanChanged;
            }
            catch (Exception) { block = XmlStockProbeStatus.Unavailable; }
        }
        if (plan == _xmlStockPlan && block == _xmlStockProbeBlock) { UpdateXmlStockActions(); return; }
        _xmlStockPlan = plan;
        _xmlStockProbeBlock = block;
        RenderXmlStockProbePlan();
        UpdateXmlStockActions();
    }

    private async void OnXmlStockConfirmProbe(object sender, RoutedEventArgs e)
    {
        if (_xmlStockPlan is not { } plan || _xmlStockProbeCancellation != null || _xmlStockCallbacks.RunProbeAsync is not { } run) return;
        _xmlStockPlan = null; // Consume first, before any callback or await. Never repeat/retry this confirm.
        var service = plan.Request.Service;
        if (_xmlStockCredentials.GetAccountScope(service) is not { } scope || plan.AccountScope != scope)
        {
            ShowXmlStockProbeResult(service, new(XmlStockProbeStatus.PlanChanged));
            RefreshXmlStockProbePreview(); // Show the conditions that actually apply now.
            return;
        }
        using var cts = new CancellationTokenSource();
        _xmlStockProbeCancellation = cts;
        UpdateXmlStockActions();
        AnnounceXmlStockStatus(XmlStockProbeStatusText, XmlStockText("L_Web_ProbeRunningFmt", XmlStockProbeServiceName(service)));
        try
        {
            var result = await run(plan, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (result.Status == XmlStockProbeStatus.Success && result.Results > 0) _xmlStockVerified[service] = scope;
            if (result.Status == XmlStockProbeStatus.Unauthorized) _xmlStockVerified.Remove(service);
            RefreshXmlStockConnections();
            ShowXmlStockProbeResult(service, result);
        }
        catch (Exception) // A callback can fail after dispatch; do not guess the charge or surface the raw error.
        {
            if (!cts.IsCancellationRequested) ShowXmlStockProbeResult(service, new(XmlStockProbeStatus.Uncertain));
        }
        finally
        {
            _xmlStockProbeCancellation = null;
            _xmlStockUsageRevision++;
            RefreshXmlStockProbePreview();
        }
    }

    private void RenderXmlStockProbePlan()
    {
        XmlStockProbePlanText.Text = _xmlStockPlan is { } plan
            ? XmlStockText("L_Web_ProbePlanFmt", XmlStockProbeServiceName(plan.Request.Service),
                plan.Request.Query, FormatXmlStockRubles(plan.MaximumRubles))
            : _xmlStockProbeBlock is { } block
                ? XmlStockText(XmlStockProbeStatusKey(block), XmlStockProbeServiceName(
                    XmlStockSelection(XmlStockProbeServiceCombo) is XmlStockService s ? s : XmlStockService.Google), 0)
                : string.Empty;
    }

    private void ShowXmlStockProbeResult(XmlStockService service, XmlStockProbeResult result)
    {
        var name = XmlStockProbeServiceName(service);
        var brush = result.Status switch
        {
            XmlStockProbeStatus.Success when result.Results > 0 => "SuccessBrush",
            XmlStockProbeStatus.Success or XmlStockProbeStatus.NoResults or XmlStockProbeStatus.Pending
                or XmlStockProbeStatus.Uncertain => "WarnBrush",
            XmlStockProbeStatus.Unavailable => "TextMutedBrush",
            _ => "ErrorBrush"
        };
        XmlStockProbeStatusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
        var text = XmlStockText(result.Status == XmlStockProbeStatus.Success && result.Results == 0
            ? "L_Web_ProbeNoResultsFmt" : XmlStockProbeStatusKey(result.Status), name, result.Results);
        if (result.EstimatedRubles is { } amount) text += " " + XmlStockText("L_Web_ProbeEstimateFmt", FormatXmlStockRubles(amount));
        AnnounceXmlStockStatus(XmlStockProbeStatusText, text);
    }

    private static string XmlStockProbeStatusKey(XmlStockProbeStatus status) => status switch
    {
        XmlStockProbeStatus.Success => "L_Web_ProbeSuccessFmt",
        XmlStockProbeStatus.NoResults => "L_Web_ProbeNoResultsFmt",
        XmlStockProbeStatus.Pending => "L_Web_ProbePendingFmt",
        XmlStockProbeStatus.Unauthorized => "L_Web_ProbeUnauthorizedFmt",
        XmlStockProbeStatus.MissingCredentials => "L_Web_ProbeMissingFmt",
        XmlStockProbeStatus.PriceUnavailable => "L_Web_ProbeNoPriceFmt",
        XmlStockProbeStatus.BudgetExhausted => "L_Web_ProbeBudget",
        XmlStockProbeStatus.Disabled => "L_Web_ProbeDisabled",
        XmlStockProbeStatus.PolicyDenied => "L_Web_ProbePolicy",
        XmlStockProbeStatus.Unsupported => "L_Web_ProbeUnsupported",
        XmlStockProbeStatus.Rejected => "L_Web_ProbeRejectedFmt",
        XmlStockProbeStatus.ProxyUnresolved => "L_Web_ProbeProxyUnresolved",
        XmlStockProbeStatus.Uncertain => "L_Web_ProbeUncertain",
        XmlStockProbeStatus.PlanChanged => "L_Web_ProbePlanChanged",
        _ => "L_Web_ProbeUnavailable"
    };

    private async Task RefreshXmlStockUsageAsync()
    {
        if (_xmlStockReadingUsage || _xmlStockCallbacks.ReadUsage is not { } read) return;
        _xmlStockReadingUsage = true;
        var revision = _xmlStockUsageRevision;
        try
        {
            var usage = await Task.Run(read);
            if (revision != _xmlStockUsageRevision) return;
            _xmlStockUsage = usage;
            RenderXmlStockUsage();
        }
        catch (Exception)
        {
            _xmlStockUsage = null;
            RenderXmlStockUsage();
        }
        finally { _xmlStockReadingUsage = false; }
    }

    private void RenderXmlStockUsage()
    {
        if (_xmlStockUsage is not { } quota)
        {
            XmlStockUsageDayText.SetResourceReference(TextBlock.TextProperty, "L_Web_UsageUnknown");
            XmlStockUsageMonthText.Text = string.Empty;
            XmlStockUsageZoneText.Text = string.Empty;
            return;
        }
        XmlStockUsageDayText.Text = FormatXmlStockUsage("L_Web_UsageDayFmt", quota.Day);
        XmlStockUsageMonthText.Text = FormatXmlStockUsage("L_Web_UsageMonthFmt", quota.Month);
        var text = XmlStockText("L_Web_UsageZoneFmt", quota.DayKey, quota.MonthKey, quota.TimeZoneId,
            FormatXmlStockRubles(quota.Day.UnknownRubles), FormatXmlStockRubles(quota.Month.UnknownRubles));
        var limits = _vm.Config.XmlStock.Budget;
        bool exhausted = limits.TaskRequests == 0 || quota.Day.RequestsRemaining == 0 || quota.Month.RequestsRemaining == 0
            || quota.Day.RublesRemaining == 0 || quota.Month.RublesRemaining == 0;
        bool near = quota.Day.NearLimit || quota.Month.NearLimit;
        if (exhausted || near) text += "\n" + XmlStockText(exhausted ? "L_Web_UsageExhausted" : "L_Web_UsageNear");
        XmlStockUsageZoneText.Text = text;
        XmlStockUsageZoneText.SetResourceReference(TextBlock.ForegroundProperty, exhausted || near ? "WarnBrush" : "TextMutedBrush");
    }

    private string FormatXmlStockUsage(string key, XmlStockPeriodQuota quota) => XmlStockText(key, quota.Attempts, quota.AttemptLimit,
        FormatXmlStockRubles(quota.CommittedRubles), FormatXmlStockRubles(quota.RubleLimit), quota.RequestsRemaining, FormatXmlStockRubles(quota.RublesRemaining));

    private async void OnXmlStockBalanceRefresh(object sender, RoutedEventArgs e)
    {
        if (_xmlStockCallbacks.ReadBalanceAsync is not { } read || _xmlStockBalanceCancellation != null) return;
        using var cts = new CancellationTokenSource();
        _xmlStockBalanceCancellation = cts;
        UpdateXmlStockActions();
        XmlStockBalanceText.SetResourceReference(TextBlock.TextProperty, "L_Web_BalanceLoading");
        try
        {
            var readBalance = await read(cts.Token);
            if (!cts.IsCancellationRequested) _xmlStockBalance = readBalance;
        }
        catch (Exception) { if (!cts.IsCancellationRequested) _xmlStockBalance = null; }
        finally
        {
            _xmlStockBalanceCancellation = null;
            RenderXmlStockBalance();
            UpdateXmlStockActions();
        }
    }

    private void RenderXmlStockBalance()
    {
        if (_xmlStockBalance is { } balance)
            XmlStockBalanceText.Text = XmlStockText("L_Web_BalanceFmt", FormatXmlStockRubles(balance.Rubles), balance.AsOf.ToLocalTime());
        else
            XmlStockBalanceText.SetResourceReference(TextBlock.TextProperty, "L_Web_BalanceUnknown");
    }

    private void UpdateXmlStockActions()
    {
        XmlStockModeCombo.IsEnabled = _xmlStockScopes.Count > 0;
        XmlStockStopBtn.IsEnabled = _vm.Config.XmlStock.Mode != XmlStockMode.Off;
        var selected = XmlStockSelection(XmlStockCredentialServiceCombo);
        XmlStockSavePairBtn.IsEnabled = selected is XmlStockService;
        XmlStockRemoveKeyBtn.IsEnabled = selected is XmlStockService service && _xmlStockScopes.ContainsKey(service);
        bool running = _xmlStockProbeCancellation != null;
        XmlStockProbeServiceCombo.IsEnabled = !running;
        XmlStockConfirmProbeBtn.IsEnabled = !running && _xmlStockPlan != null && _xmlStockCallbacks.RunProbeAsync != null;
        XmlStockBalanceBtn.Visibility = _xmlStockCallbacks.ReadBalanceAsync == null ? Visibility.Collapsed : Visibility.Visible;
        XmlStockBalanceBtn.IsEnabled = _xmlStockBalanceCancellation == null;
    }

    private void CancelXmlStockActions()
    {
        _xmlStockPlan = null;
        if (_xmlStockProbeCancellation is { } probe)
        {
            probe.Cancel();
            XmlStockProbeStatusText.Text = string.Empty;
        }
        _xmlStockBalanceCancellation?.Cancel();
        RefreshXmlStockProbePreview();
    }

    private static void AnnounceXmlStockStatus(TextBlock control, string message, Hyperlink? action = null)
    {
        control.Text = message;
        if (action != null)
        {
            control.Inlines.Add(new Run(" "));
            control.Inlines.Add(action);
        }
        UIElementAutomationPeer.FromElement(control)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private CultureInfo XmlStockCulture => CultureInfo.GetCultureInfo(_vm.Config.Ui.Language == "ru" ? "ru-RU" : "en-US");
    private string FormatXmlStockRubles(decimal amount) => amount.ToString("0.######", XmlStockCulture);
    private string XmlStockText(string key, params object[] args) => args.Length == 0 ? (string)FindResource(key)
        : string.Format(XmlStockCulture, (string)FindResource(key), args);

    private string XmlStockServiceName(XmlStockService service) => XmlStockText(service switch
    {
        XmlStockService.Google => "L_Web_Google",
        XmlStockService.YandexLive => "L_Web_Live",
        XmlStockService.YandexProxy => "L_Web_Proxy",
        XmlStockService.Wordstat => "L_Web_Wordstat",
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    });

    private string XmlStockProbeServiceName(XmlStockService service) => service == XmlStockService.Wordstat
        ? XmlStockText("L_Web_WordstatWords") : XmlStockServiceName(service);

    private string XmlStockRateName(XmlStockRateKind kind) => XmlStockText(kind switch
    {
        XmlStockRateKind.Google => "L_Web_Google",
        XmlStockRateKind.YandexLive => "L_Web_Live",
        XmlStockRateKind.YandexProxy => "L_Web_Proxy",
        XmlStockRateKind.GoogleAiOverview => "L_Web_GoogleAi",
        XmlStockRateKind.YandexLiveTurbo => "L_Web_LiveTurbo",
        XmlStockRateKind.WordstatWords => "L_Web_WordstatWords",
        XmlStockRateKind.WordstatHistory => "L_Web_WordstatHistory",
        XmlStockRateKind.WordstatRegions => "L_Web_WordstatRegions",
        XmlStockRateKind.WordstatRegionsTree => "L_Web_WordstatRegionsTree",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    });

    private static XmlStockService XmlStockRateService(XmlStockRateKind rate) => rate switch
    {
        XmlStockRateKind.Google or XmlStockRateKind.GoogleAiOverview => XmlStockService.Google,
        XmlStockRateKind.YandexLive or XmlStockRateKind.YandexLiveTurbo => XmlStockService.YandexLive,
        XmlStockRateKind.YandexProxy => XmlStockService.YandexProxy,
        XmlStockRateKind.WordstatWords or XmlStockRateKind.WordstatHistory or XmlStockRateKind.WordstatRegions or XmlStockRateKind.WordstatRegionsTree => XmlStockService.Wordstat,
        _ => throw new ArgumentOutOfRangeException(nameof(rate))
    };
}
