using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Orientation = System.Windows.Controls.Orientation;
using Rectangle = System.Windows.Shapes.Rectangle;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;

namespace BrainstormBuddy.Controls;

/// <summary>Выбор модели, провайдера и уровня рассуждений для следующих сообщений текущего чата.</summary>
public partial class ChatModelPicker : System.Windows.Controls.UserControl
{
    private ContextMenu? _menu;
    // Списки из явного поиска моделей у ещё не настроенных локальных провайдеров.
    private readonly Dictionary<(string Id, string Endpoint), IReadOnlyList<string>> _discovered = new();
    private bool _fetching;
    private const int MaxMenuModels = 30;

    public ChatModelPicker()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    private static ApiConfig? Api => App.Current?.Config?.Api;

    // ── Чип ────────────────────────────────────────────────────────────────

    /// <summary>Перечитать чип из конфига (вызывается и снаружи — ApplyUiConfig
    /// оверлея при сохранении настроек).</summary>
    public void Refresh()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(Refresh); return; }
        var api = Api;
        if (api == null) { PickerText.Text = "—"; return; }
        var profile = LlmProviderRegistry.Resolve(api);
        var model = api.ChatModel ?? "";
        var provider = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name;
        PickerText.Text = $"{model} ({provider})";

        var effortTag = ChatProviderSwitcher.SupportsEffort(profile, model)
            ? ChatProviderSwitcher.EffortTagForUi(api, profile)
            : null;
        RenderEffortGlyph(EffortGlyph, effortTag);

        var effortText = effortTag == null
            ? UiText.Tr("reasoning не поддерживается", "reasoning not supported")
            : string.Format("{0}: {1}", UiText.Tr("Глубина рассуждений", "Reasoning effort"),
                EffortDisplayName(effortTag, profile));
        var tip = string.Format("{0} ({1})\n{2}\n{3}", model, provider, effortText,
            UiText.Tr("Сменить модель/провайдера для следующих ответов",
                      "Switch model/provider for future turns"));
        PickerButton.ToolTip = tip;
        AutomationProperties.SetName(PickerButton, tip.Replace('\n', ' '));
    }

    private void OnPickerClick(object sender, RoutedEventArgs e)
    {
        if (Api == null) return;
        Palette.IsOpen = true;
    }

    private sealed record ModelChoice(string Name, LlmProviderProfile Provider, bool Recent = false)
    {
        public string Label => $"{Name} ({Provider.Name})";
        /// <summary>Маркер MRU-строки в списке («недавние»).</summary>
        public string RecentMarker => Recent ? "◷" : "";
    }

    private ModelChoice[] _choices = [];

    private async void OnPaletteOpened(object sender, EventArgs e)
    {
        if (Api is not { } api) return;
        ChatProviderSwitcher.StashCurrent(api);
        var hint = UiText.Tr("Поиск по модели или провайдеру", "Search models or providers");
        PaletteHeading.Text = UiText.Tr("Модель чата", "Chat model");
        AutomationProperties.SetName(ModelSearch, hint);
        SearchHint.Text = hint;
        EmptyResults.Text = UiText.Tr("Совпадений нет", "No matches");
        SourcesButton.Content = UiText.Tr("Провайдеры", "Providers");
        var profile = LlmProviderRegistry.Resolve(api);
        EffortButton.Visibility = ChatProviderSwitcher.SupportsEffort(profile, api.ChatModel) ? Visibility.Visible : Visibility.Collapsed;
        EffortButton.Content = EffortDisplayName(ChatProviderSwitcher.EffortTagForUi(api, profile), profile) + " ▾";
        EffortButton.ToolTip = UiText.Tr("Глубина рассуждений", "Reasoning effort");
        ModelSearch.Clear();
        PopulateChoices(api);
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() => { if (Palette.IsOpen) ModelSearch.Focus(); }));
        var profiles = ProfilesForPicker(api).Where(p =>
            !LocalModelDiscovery.IsLocalEndpoint(p.BaseUrl) && !string.IsNullOrWhiteSpace(p.BaseUrl) &&
            ChatProviderSwitcher.FindState(api, p.Id) is { } s && s.CatalogModels is not { Count: > 0 } &&
            !string.IsNullOrEmpty(s.ApiKey) && ChatProviderSwitcher.SameEndpoint(s.Endpoint, p.BaseUrl)).ToArray();
        await Task.WhenAll(profiles.Select(p => LoadCloudCatalogAsync(api, p)));
    }

    private readonly HashSet<string> _loadingCatalogs = new(StringComparer.OrdinalIgnoreCase);

    private async Task LoadCloudCatalogAsync(ApiConfig api, LlmProviderProfile provider)
    {
        if (!_loadingCatalogs.Add(provider.Id)) return;
        try
        {
            var key = ChatProviderSwitcher.DiscoveryKey(api, provider);
            var result = await ProviderModelLister.FetchAsync(provider, key, timeout: TimeSpan.FromSeconds(8));
            if (!result.Ok || !ReferenceEquals(api, Api) || key != ChatProviderSwitcher.DiscoveryKey(api, provider)) return;
            var state = ChatProviderSwitcher.FindState(api, provider.Id);
            if (state == null || !ChatProviderSwitcher.SameEndpoint(state.Endpoint, provider.BaseUrl)) return;
            state.CatalogModels = result.Models.ToList();
            if (Palette.IsOpen) PopulateChoices(api);
        }
        finally { _loadingCatalogs.Remove(provider.Id); }
    }

    private static IEnumerable<LlmProviderProfile> ProfilesForPicker(ApiConfig api)
    {
        var active = ChatProviderSwitcher.EffectiveProviderId(api);
        foreach (var profile in LlmProviderRegistry.All(api.CustomProviders))
        {
            var endpoint = profile.Id == active ? ChatProviderSwitcher.EffectiveBaseUrl(api) : profile.BaseUrl;
            if (string.IsNullOrWhiteSpace(endpoint)) endpoint = ChatProviderSwitcher.FindState(api, profile.Id)?.Endpoint;
            if (!string.IsNullOrWhiteSpace(endpoint) && !ChatProviderSwitcher.SameEndpoint(profile.BaseUrl, endpoint))
            {
                var configured = profile.Clone();
                configured.BaseUrl = endpoint;
                yield return configured;
            }
            else yield return profile;
        }
    }

    private void PopulateChoices(ApiConfig api)
    {
        var active = ChatProviderSwitcher.EffectiveProviderId(api);
        var catalog = ProfilesForPicker(api)
            .Where(p => p.Id == active || ChatProviderSwitcher.FindState(api, p.Id) != null || !p.IsBuiltIn && !string.IsNullOrWhiteSpace(p.BaseUrl))
            .OrderByDescending(p => p.Id == active)
            .ThenByDescending(p => ChatProviderSwitcher.FindState(api, p.Id) != null)
            .SelectMany(p => ModelsForMenu(api, p, p.Id == active).OrderByDescending(m => p.Id == active && m == api.ChatModel)
                .Select(m => new ModelChoice(m, p))).ToList();
        // MRU сверху: до 5 уникальных пар провайдер/модель; каталог ниже —
        // без дублей (пара из MRU повторно в каталоге не показывается).
        var recent = ChatProviderSwitcher.RecentModels(api)
            .Select(e => new ModelChoice(e.Model, ResolveRecentProfile(api, e.ProviderId), Recent: true))
            .ToList();
        _choices = recent
            .Concat(catalog.Where(c => !ChatProviderSwitcher.IsRecentPair(api, c.Provider.Id, c.Name)))
            .ToArray();
        FilterChoices();
    }

    /// <summary>Профиль для MRU-записи: живой профиль реестра/custom, иначе
    /// сконфигурированный клон (переопределённый BaseUrl), иначе плейсхолдер —
    /// строка всё равно остаётся выбираемой (SwitchTo восстановит state).</summary>
    private static LlmProviderProfile ResolveRecentProfile(ApiConfig api, string providerId)
        => ProfilesForPicker(api).FirstOrDefault(p =>
               string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase))
           ?? new LlmProviderProfile { Id = providerId, Name = providerId };

    private void OnQueryChanged(object sender, TextChangedEventArgs e) => FilterChoices();

    private void FilterChoices()
    {
        var terms = ModelSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = terms.Length == 0 ? _choices : _choices.Where(m => terms.All(t =>
            m.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || m.Provider.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
            m.Provider.Id.Contains(t, StringComparison.OrdinalIgnoreCase))).ToArray();
        var previous = ModelList.SelectedItem as ModelChoice;
        ModelList.ItemsSource = matches;
        var selected = matches.FirstOrDefault(m => previous != null && previous.Provider.Id == m.Provider.Id && previous.Name == m.Name) ?? matches.FirstOrDefault();
        ModelList.SelectedItem = selected;
        if (selected != null) ModelList.ScrollIntoView(selected);
        SearchHint.Visibility = ModelSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentHeader.Text = UiText.Tr("Недавние", "Recent");
        RecentHeader.Visibility = terms.Length == 0 && matches.Any(m => m.Recent) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnModelSelected(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModelChoice choice }) CommitChoice(choice.Provider.Id, choice.Name);
    }

    private void CommitChoice(string id, string? model)
    {
        Palette.IsOpen = false;
        SelectProviderModel(id, model);
    }

    private void OnPaletteKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape) Palette.IsOpen = false;
        else if (!ModelSearch.IsKeyboardFocusWithin) return;
        else if (e.Key == System.Windows.Input.Key.Enter && ModelList.SelectedItem is ModelChoice choice) CommitChoice(choice.Provider.Id, choice.Name);
        else if (ModelList.Items.Count > 0 && e.Key is System.Windows.Input.Key.Up or System.Windows.Input.Key.Down)
        {
            ModelList.SelectedIndex = Math.Clamp(ModelList.SelectedIndex + (e.Key == System.Windows.Input.Key.Down ? 1 : -1), 0, ModelList.Items.Count - 1);
            ModelList.ScrollIntoView(ModelList.SelectedItem);
        }
        else return;
        e.Handled = true;
    }

    private void OnSourcesClick(object sender, RoutedEventArgs e)
    {
        _menu ??= CreateMenu();
        _menu.IsOpen = true;
    }

    private void OnEffortClick(object sender, RoutedEventArgs e)
    {
        if (Api is not { } api) return;
        var profile = LlmProviderRegistry.Resolve(api);
        var menu = new ContextMenu { PlacementTarget = EffortButton, Placement = PlacementMode.Top };
        menu.SetResourceReference(Control.FontFamilyProperty, "UiFontFamily");
        foreach (var tag in EffortMenuTags(profile)) menu.Items.Add(BuildEffortItem(profile, tag, ChatProviderSwitcher.EffortTagForUi(api, profile)));
        menu.IsOpen = true;
    }

    private ContextMenu CreateMenu()
    {
        var menu = new ContextMenu { PlacementTarget = SourcesButton, Placement = PlacementMode.Top, MaxWidth = 380, FontSize = 14 };
        menu.SetResourceReference(Control.FontFamilyProperty, "UiFontFamily");
        AutomationProperties.SetAutomationId(menu, "ModelPickerMenu");
        menu.SetResourceReference(Control.BackgroundProperty, "PanelBrush");
        menu.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        menu.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        menu.Opened += (_, _) => RebuildMenu();
        return menu;
    }

    // ── Меню ────────────────────────────────────────────────────────────────

    private void RebuildMenu()
    {
        var api = Api;
        if (api == null || _menu == null) return;
        ChatProviderSwitcher.EnsureSeeded(api);
        var activeId = ChatProviderSwitcher.EffectiveProviderId(api);
        _menu.Items.Clear();

        foreach (var p in ProfilesForPicker(api))
        {
            bool active = string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase);
            // Псевдо-профиль «custom» без адреса (заглушка редактора) не показываем,
            // если он не активен прямо сейчас.
            if (!active && string.IsNullOrWhiteSpace(p.BaseUrl)) continue;
            _menu.Items.Add(BuildProviderItem(api, p, active));
        }

    }

    private MenuItem BuildProviderItem(ApiConfig api, LlmProviderProfile p, bool active)
    {
        var item = new MenuItem { Header = p.Name, IsCheckable = true, IsChecked = active };
        AutomationProperties.SetName(item, p.Name);
        // Клик по заголовку провайдера = переключение с фолбэком модели
        // (сохранённая → пресет → дефолт), подменю открывается при наведении.
        item.Click += (_, e) => { if (e.OriginalSource == item) CommitChoice(p.Id, null); };
        FillModelItems(item, api, p, active);
        return item;
    }

    private void FillModelItems(MenuItem providerItem, ApiConfig api, LlmProviderProfile p, bool active)
    {
        providerItem.Items.Clear();
        var models = ModelsForMenu(api, p, active);
        foreach (var m in models.Take(MaxMenuModels))
        {
            var captured = m;
            var mi = new MenuItem
            {
                Header = m,
                IsCheckable = true,
                IsChecked = active && string.Equals(m, api.ChatModel, StringComparison.Ordinal)
            };
            AutomationProperties.SetName(mi, $"{p.Name} · {m}");
            mi.Click += (_, e) => { e.Handled = true; CommitChoice(p.Id, captured); };
            providerItem.Items.Add(mi);
        }
        if (models.Count > MaxMenuModels)
        {
            providerItem.Items.Add(new MenuItem
            {
                Header = string.Format("… {0}", models.Count - MaxMenuModels),
                IsEnabled = false
            });
        }
        // Пользователь сам обновляет каталог выбранного источника; локальные серверы не опрашиваются при открытии меню.
        if (LocalModelDiscovery.IsLocalEndpoint(p.BaseUrl) || active || ChatProviderSwitcher.FindState(api, p.Id) != null)
        {
            providerItem.Items.Add(new Separator());
            var fetch = new MenuItem
            {
                Header = UiText.Tr("Обновить список моделей", "Refresh model list"),
                StaysOpenOnClick = true
            };
            AutomationProperties.SetName(fetch, $"{p.Name} · refresh models");
            fetch.Click += async (_, e) => { e.Handled = true; await FetchModelsAsync(providerItem, fetch, api, p, active); };
            providerItem.Items.Add(fetch);
        }
        if (providerItem.Items.Count == 0)
        {
            providerItem.Items.Add(new MenuItem
            {
                Header = UiText.Tr("модель задаётся в настройках", "model is set in settings"),
                IsEnabled = false
            });
        }
    }

    private List<string> ModelsForMenu(ApiConfig api, LlmProviderProfile p, bool active)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? m)
        {
            if (!string.IsNullOrWhiteSpace(m) && seen.Add(m)) list.Add(m);
        }
        foreach (var m in p.ModelPresets) Add(m);
        var state = ChatProviderSwitcher.FindState(api, p.Id);
        if (active) Add(api.ChatModel);
        if (state != null && ChatProviderSwitcher.SameEndpoint(state.Endpoint, p.BaseUrl))
        {
            Add(state.ChatModel);
            if (state.CatalogModels != null) foreach (var m in state.CatalogModels) Add(m);
        }
        var key = ChatProviderSwitcher.NormalizeEndpoint(p.BaseUrl);
        if (!string.IsNullOrEmpty(key) && _discovered.TryGetValue((p.Id, key), out var found))
            foreach (var m in found) Add(m);
        return list;
    }

    // ── Действия ────────────────────────────────────────────────────────────

    /// <summary>Переключение провайдера/модели на лету: stash текущего → restore
    /// выбранного → сохранить → применить к живым транспортам (на будущие запросы).</summary>
    private void SelectProviderModel(string providerId, string? model)
    {
        var app = App.Current;
        var api = Api;
        if (api == null) return;
        try
        {
            ChatProviderSwitcher.SwitchTo(api, providerId, model);
            app.SaveConfigSafe();
            app.Orchestrator?.UpdateProvider(api);
            app.Logger.Info($"ModelPicker: switched → {providerId}/{model ?? "default"} ({api.ChatModel})", "UI");
        }
        catch (Exception ex)
        {
            app.Logger.Error("ModelPicker: switch failed", ex, "UI");
        }
        Refresh();
        // Клик по заголовку провайдера с подменю не закрывает меню — переставить галочки.
        if (_menu?.IsOpen == true) RebuildMenu();
    }

    private void SelectEffort(LlmProviderProfile profile, string tag)
    {
        var app = App.Current;
        var api = Api;
        if (api == null) return;
        try
        {
            ChatProviderSwitcher.SetEffort(api, profile, tag);
            app.SaveConfigSafe();
            app.Orchestrator?.UpdateProvider(api);
            app.Logger.Info($"ModelPicker: effort → {tag} ({profile.Id})", "UI");
        }
        catch (Exception ex)
        {
            app.Logger.Error("ModelPicker: effort change failed", ex, "UI");
        }
        Refresh();
        Palette.IsOpen = false;
        if (_menu?.IsOpen == true) RebuildMenu(); // переставить галочки
    }

    private async Task FetchModelsAsync(MenuItem providerItem, MenuItem fetchItem,
        ApiConfig api, LlmProviderProfile p, bool active)
    {
        if (_fetching) return;
        _fetching = true;
        fetchItem.Header = UiText.Tr("Загрузка…", "Loading…");
        try
        {
            var key = ChatProviderSwitcher.DiscoveryKey(api, p);
            var res = LocalModelDiscovery.IsLocalEndpoint(p.BaseUrl)
                ? await LocalModelDiscovery.FetchAsync(p, key)
                : await ProviderModelLister.FetchAsync(p, key, timeout: TimeSpan.FromSeconds(8));
            if (res.Ok)
            {
                var state = ChatProviderSwitcher.FindState(api, p.Id);
                if (state != null && ChatProviderSwitcher.SameEndpoint(state.Endpoint, p.BaseUrl))
                {
                    state.CatalogModels = res.Models.ToList();
                    App.Current.SaveConfigSafe();
                }
                else _discovered[(p.Id, ChatProviderSwitcher.NormalizeEndpoint(p.BaseUrl))] = res.Models;
                FillModelItems(providerItem, api, p, active);
                PopulateChoices(api);
            }
            else
            {
                fetchItem.Header = UiText.Tr("Не удалось получить список", "Failed to fetch models");
                fetchItem.ToolTip = res.Error;
            }
        }
        catch (Exception ex)
        {
            fetchItem.Header = UiText.Tr("Не удалось получить список", "Failed to fetch models");
            fetchItem.ToolTip = ex.Message;
        }
        finally { _fetching = false; }
    }

    // ── Reasoning effort ────────────────────────────────────────────────────

    /// <summary>Пункты меню: «по профилю», «выкл», затем уровни, реально
    /// принимаемые backend'ом провайдера (EffortOptionsFor).</summary>
    private static IEnumerable<string> EffortMenuTags(LlmProviderProfile profile)
    {
        yield return "inherit";
        yield return "off";
        foreach (var level in ChatProviderSwitcher.EffortOptionsFor(profile)) yield return level;
    }

    private MenuItem BuildEffortItem(LlmProviderProfile profile, string tag, string currentTag)
    {
        var glyph = BuildEffortGlyph(tag, 14);
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(glyph);
        header.Children.Add(new TextBlock
        {
            Text = EffortDisplayName(tag, profile),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            IsChecked = string.Equals(tag, currentTag, StringComparison.Ordinal)
        };
        AutomationProperties.SetName(item, EffortDisplayName(tag, profile));
        item.Click += (_, _) => SelectEffort(profile, tag);
        return item;
    }

    /// <summary>Полное локализованное название уровня effort (в меню и тултипе —
    /// на цвет/иконку смысл не заводим).</summary>
    private string EffortDisplayName(string tag, LlmProviderProfile? profile)
    {
        var name = tag switch
        {
            "inherit" => UiText.Tr("По умолчанию", "Default"),
            "off" => UiText.Tr("Выключено", "Off"),
            "minimal" => UiText.Tr("Минимальная", "Minimal"),
            "low" => UiText.Tr("Низкая", "Low"),
            "medium" => UiText.Tr("Средняя", "Medium"),
            "high" => UiText.Tr("Высокая", "High"),
            "xhigh" => UiText.Tr("Очень высокая", "Extra high"),
            "max" => UiText.Tr("Максимальная", "Max"),
            var other => other
        };
        // У built-in «по умолчанию» = значение профиля — показываем его в скобках.
        if (tag == "inherit" && profile is { IsBuiltIn: true }
            && !string.IsNullOrEmpty(profile.ReasoningEffort))
            name += $" ({profile.ReasoningEffort})";
        return name;
    }

    // ── Векторный глиф effort ───────────────────────────────────────────────

    private void RenderEffortGlyph(Canvas target, string? tag)
    {
        target.Children.Clear();
        if (tag == null) { target.Visibility = Visibility.Collapsed; return; }
        target.Visibility = Visibility.Visible;
        foreach (var el in EffortGlyphElements(tag)) target.Children.Add(el);
    }

    private FrameworkElement BuildEffortGlyph(string tag, double size)
    {
        var c = new Canvas { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        foreach (var el in EffortGlyphElements(tag, size)) c.Children.Add(el);
        return c;
    }

    /// <summary>
    /// Формы индикатора: auto/inherit — тонкое кольцо с точкой; off — один
    /// нейтральный штрих; minimal — 1 короткий штрих; low/medium/high — 1/2/3
    /// штриха; ТОЛЬКО явные значения max/xhigh — векторный огонь (не «последний
    /// уровень набора»). Кисти — тематические DynamicResource.
    /// </summary>
    private IEnumerable<UIElement> EffortGlyphElements(string tag, double size = 16)
    {
        double k = size / 16.0;
        switch (tag)
        {
            case "inherit": // тонкое кольцо с точкой — «по умолчанию»
            {
                var ring = new Ellipse
                {
                    Width = 11 * k, Height = 11 * k,
                    Stroke = FindBrush("TextMutedBrush"), StrokeThickness = 1.4 * k
                };
                Canvas.SetLeft(ring, 2.5 * k); Canvas.SetTop(ring, 2.5 * k);
                yield return ring;
                var dot = new Ellipse { Width = 3 * k, Height = 3 * k, Fill = FindBrush("TextMutedBrush") };
                Canvas.SetLeft(dot, 6.5 * k); Canvas.SetTop(dot, 6.5 * k);
                yield return dot;
                yield break;
            }
            case "off": // один нейтральный штрих — reasoning выключен
            {
                var bar = new Rectangle
                {
                    Width = 2.6 * k, Height = 8 * k, RadiusX = 1.3 * k, RadiusY = 1.3 * k,
                    Fill = FindBrush("TextDimBrush")
                };
                Canvas.SetLeft(bar, 6.7 * k); Canvas.SetTop(bar, 4 * k);
                yield return bar;
                yield break;
            }
            case "minimal": // один КОРОТКИЙ штрих (ниже low)
            {
                var bar = new Rectangle
                {
                    Width = 3 * k, Height = 4 * k, RadiusX = 1.4 * k, RadiusY = 1.4 * k,
                    Fill = FindBrush("AccentSoftBrush")
                };
                Canvas.SetLeft(bar, 6.5 * k); Canvas.SetTop(bar, 10.5 * k);
                yield return bar;
                yield break;
            }
            case "low": case "medium": case "high": // 1/2/3 штриха
            {
                int count = tag == "low" ? 1 : tag == "medium" ? 2 : 3;
                double[] xs = { 1.4 * k, 6.4 * k, 11.4 * k };
                double[] hs = { 6 * k, 9.5 * k, 13 * k };
                for (int i = 0; i < count; i++)
                {
                    var bar = new Rectangle
                    {
                        Width = 3 * k, Height = hs[i], RadiusX = 1.4 * k, RadiusY = 1.4 * k,
                        Fill = FindBrush("AccentSoftBrush")
                    };
                    Canvas.SetLeft(bar, xs[i]);
                    Canvas.SetTop(bar, 14.6 * k - hs[i]);
                    yield return bar;
                }
                yield break;
            }
            case "max": case "xhigh": // выразительный двухслойный огонёк — только для явных max/xhigh
            {
                var outerFill = new LinearGradientBrush(
                    Color.FromRgb(0xFF, 0x9E, 0x2C),
                    Color.FromRgb(0xFF, 0x45, 0x1A),
                    new System.Windows.Point(0.5, 0),
                    new System.Windows.Point(0.5, 1));
                outerFill.Freeze();
                var innerFill = new LinearGradientBrush(
                    Color.FromRgb(0xFF, 0xF5, 0xB8),
                    Color.FromRgb(0xFF, 0xC1, 0x3B),
                    new System.Windows.Point(0.5, 0),
                    new System.Windows.Point(0.5, 1));
                innerFill.Freeze();
                var flame = new System.Windows.Shapes.Path
                {
                    Fill = outerFill,
                    Data = Geometry.Parse(
                        "M12.2,2.1 C12.4,5.4 10.1,7.0 9.6,8.8 C9.2,10.2 10.2,11.2 11.4,10.8 C12.8,10.3 13.7,8.7 13.9,7.1 C15.9,9.0 17.2,11.6 17.0,14.5 C16.7,18.4 13.7,21.2 9.9,21.2 C6.2,21.2 3.3,18.4 3.2,14.7 C3.1,11.1 5.6,8.2 7.6,6.1 C9.5,4.2 11.1,3.2 12.2,2.1 Z"),
                    Stretch = Stretch.Uniform,
                    Width = size,
                    Height = size
                };
                yield return flame;
                var core = new System.Windows.Shapes.Path
                {
                    Fill = innerFill,
                    Data = Geometry.Parse(
                        "M10.4,12.2 C11.4,13.6 12.9,14.8 12.8,16.8 C12.7,18.5 11.4,19.8 9.8,19.8 C8.1,19.8 6.9,18.5 6.9,16.8 C6.9,15.2 8.2,14.0 9.2,13.0 C9.7,12.5 10.1,12.3 10.4,12.2 Z"),
                    Stretch = Stretch.Uniform,
                    Width = size * 0.56,
                    Height = size * 0.56
                };
                Canvas.SetLeft(core, size * 0.22);
                Canvas.SetTop(core, size * 0.40);
                yield return core;
                yield break;
            }
            default: // неизвестный уровень — нейтральная точка
            {
                var dot = new Ellipse { Width = 4 * k, Height = 4 * k, Fill = FindBrush("TextDimBrush") };
                Canvas.SetLeft(dot, 6 * k); Canvas.SetTop(dot, 6 * k);
                yield return dot;
                yield break;
            }
        }
    }

    private Brush FindBrush(string key)
        => (TryFindResource(key) as Brush) ?? Brushes.Gray;
}
