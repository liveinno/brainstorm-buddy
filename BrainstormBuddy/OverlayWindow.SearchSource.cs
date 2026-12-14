using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using BrainstormBuddy.WebSearch;

namespace BrainstormBuddy;

public partial class OverlayWindow
{
    private BuddySearchChoice _searchChoice = new();

    private static string SearchChoiceName(BuddySearchSource source, XmlStockSearchKind? kind)
    {
        var provider = source switch
        {
            BuddySearchSource.Free => UiText.Tr("Бесплатно", "Free"),
            BuddySearchSource.Google => "Google",
            BuddySearchSource.YandexLive => UiText.Tr("Яндекс Live", "Yandex Live"),
            BuddySearchSource.YandexProxy => "XML Proxy",
            BuddySearchSource.Browser => UiText.Tr("Мой браузер", "My browser"),
            BuddySearchSource.Wordstat => "Wordstat",
            _ => UiText.Tr("Авто", "Auto"),
        };
        var type = kind switch
        {
            XmlStockSearchKind.Web => UiText.Tr("Сайты", "Sites"),
            XmlStockSearchKind.News => UiText.Tr("Новости", "News"),
            XmlStockSearchKind.Images => UiText.Tr("Картинки", "Images"),
            XmlStockSearchKind.Video => UiText.Tr("Видео", "Video"),
            _ => null,
        };
        return type == null ? provider : $"{provider} · {type}";
    }

    private void LoadSearchSourceChip(object sender, RoutedEventArgs args) => RefreshSearchSourceChip();

    private void RefreshSearchSourceChip()
    {
        var label = SearchChoiceName(_searchChoice.Source, _searchChoice.Kind);
        SearchSourceChip.Content = label + " ▾";
        SearchSourceChip.ToolTip = UiText.Tr(
            "Выберите источник и тип поиска для следующего сообщения. При отправке выбор сбросится на «Авто».",
            "Choose a search source and result type for the next message. The picker resets to Auto on send.");
        AutomationProperties.SetName(SearchSourceChip, label);
    }

    private BuddySearchChoice TakeSearchChoice()
    {
        var choice = _searchChoice;
        _searchChoice = new();
        RefreshSearchSourceChip();
        return choice;
    }

    private void OpenSearchSourceMenu(object sender, RoutedEventArgs args)
    {
        RefreshSearchSourceChip();
        var menu = new ContextMenu
        {
            PlacementTarget = SearchSourceChip,
            Placement = PlacementMode.Top,
            FontSize = 13,
        };
        menu.SetResourceReference(FontFamilyProperty, "UiFontFamily");
        AutomationProperties.SetAutomationId(menu, "SearchSourceMenu");
        AutomationProperties.SetName(menu, UiText.Tr("Источник поиска", "Search source"));

        void AddChoice(string automationId, BuddySearchSource source, XmlStockSearchKind? kind = null)
        {
            var label = SearchChoiceName(source, kind);
            var selected = _searchChoice.Source == source && _searchChoice.Kind == kind;
            var item = new MenuItem
            {
                Header = selected ? $"✓ {label}" : label,
                Padding = new Thickness(10, 4, 10, 4),
            };
            AutomationProperties.SetAutomationId(item, automationId);
            AutomationProperties.SetName(item, label);
            if (selected)
            {
                item.SetResourceReference(BackgroundProperty, "SelectedRowBrush");
                AutomationProperties.SetItemStatus(item, UiText.Tr("Выбрано", "Selected"));
            }
            item.Click += (_, _) =>
            {
                _searchChoice = new(source, kind);
                RefreshSearchSourceChip();
            };
            menu.Items.Add(item);
        }

        AddChoice("SearchSourceAuto", BuddySearchSource.Auto);
        AddChoice("SearchSourceFree", BuddySearchSource.Free);
        AddChoice("SearchSourceBrowser", BuddySearchSource.Browser);
        menu.Items.Add(new Separator());

        AddChoice("SearchSourceGoogleWeb", BuddySearchSource.Google, XmlStockSearchKind.Web);
        AddChoice("SearchSourceGoogleNews", BuddySearchSource.Google, XmlStockSearchKind.News);
        AddChoice("SearchSourceGoogleImages", BuddySearchSource.Google, XmlStockSearchKind.Images);
        AddChoice("SearchSourceGoogleVideo", BuddySearchSource.Google, XmlStockSearchKind.Video);
        menu.Items.Add(new Separator());

        AddChoice("SearchSourceYandexLiveWeb", BuddySearchSource.YandexLive, XmlStockSearchKind.Web);
        AddChoice("SearchSourceYandexLiveImages", BuddySearchSource.YandexLive, XmlStockSearchKind.Images);
        AddChoice("SearchSourceYandexLiveVideo", BuddySearchSource.YandexLive, XmlStockSearchKind.Video);
        AddChoice("SearchSourceYandexProxy", BuddySearchSource.YandexProxy);
        AddChoice("SearchSourceWordstat", BuddySearchSource.Wordstat);

        menu.IsOpen = true;
    }
}
