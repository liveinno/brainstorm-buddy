using System.Windows;
using BrainstormBuddy.Telegram;

namespace BrainstormBuddy;

/// <summary>
/// Вкладка «Telegram» в настройках: загрузка/сохранение <see cref="TelegramConfig"/>
/// (сами поля — через _vm.Config.Telegram, движок STT — через code-behind комбо),
/// кнопки «Проверить бота»/«Запустить-остановить сейчас» и живая панель статуса
/// (подписка на App.TelegramStatusChanged; событие уже маршаллируется на UI).
/// Токен — PasswordBox с кнопкой показа (переключает на открытый TextBox).
/// </summary>
public partial class SettingsWindow
{
    private bool _telegramSubscribed;

    /// <summary>Вызывается из конструктора окна: заполнить контролы из конфига
    /// и подписаться на живой статус бота (один раз на окно).</summary>
    private void LoadTelegramSettings()
    {
        var cfg = _vm.Config.Telegram ?? new BrainstormBuddy.Config.TelegramConfig();
        TelegramEnabledCheck.IsChecked = cfg.Enabled;
        TelegramAutoStartCheck.IsChecked = cfg.AutoStart;
        TelegramTokenBox.Password = cfg.BotToken ?? "";
        TelegramTokenVisibleBox.Text = cfg.BotToken ?? "";
        TelegramAdminIdsBox.Text = cfg.AdminUserIds ?? "";
        TelegramAssistForwardedCheck.IsChecked = cfg.AssistForwardedVoice;
        TelegramSyncCheck.IsChecked = cfg.SyncWithMainChat;
        SelectComboByTag(TelegramParseModeCombo, cfg.ParseMode ?? "Rich", fallback: 0);
        TelegramAllowMediaSendCheck.IsChecked = cfg.AllowMediaSend;
        PressedIconSwap.Wire(TelegramTokenToggle, "BuddySettings.Icon.Visibility.Default");

        var engine = (cfg.VoiceSttEngine ?? "gigaam").Trim().ToLowerInvariant();
        TelegramVoiceEngineCombo.SelectedIndex = engine switch
        {
            "whisper" => 1,
            "cloud" => 2,
            _ => 0, // gigaam — встроенный дефолт (в т.ч. неизвестные значения)
        };

        if (!_telegramSubscribed)
        {
            App.Current.TelegramStatusChanged += OnTelegramStatusChanged;
            Closed += (_, _) => App.Current.TelegramStatusChanged -= OnTelegramStatusChanged;
            _telegramSubscribed = true;
        }
        UpdateTelegramStatusPanel(App.Current.GetTelegramBotStatus());
    }

    /// <summary>Вызывается из OnSave: контролы → _vm.Config.Telegram (сохранение
    /// на диск и ApplyLiveConfigChanges → рестарт бота делает общий путь OnSave).</summary>
    private void SaveTelegramSettings()
    {
        var cfg = _vm.Config.Telegram;
        cfg.Enabled = TelegramEnabledCheck.IsChecked == true;
        cfg.AutoStart = TelegramAutoStartCheck.IsChecked == true;
        cfg.BotToken = (TelegramTokenBox.Visibility == Visibility.Visible
                ? TelegramTokenBox.Password
                : TelegramTokenVisibleBox.Text)?.Trim() ?? "";
        cfg.AdminUserIds = TelegramAdminIdsBox.Text?.Trim() ?? "";
        cfg.VoiceSttEngine = TelegramVoiceEngineCombo.SelectedIndex switch
        {
            1 => "whisper",
            2 => "cloud",
            _ => "gigaam",
        };
        cfg.AssistForwardedVoice = TelegramAssistForwardedCheck.IsChecked == true;
        cfg.SyncWithMainChat = TelegramSyncCheck.IsChecked == true;
        cfg.ParseMode = ComboTag(TelegramParseModeCombo, "Rich");
        cfg.AllowMediaSend = TelegramAllowMediaSendCheck.IsChecked == true;
    }

    private void OnTelegramTokenToggle(object sender, RoutedEventArgs e)
    {
        var show = TelegramTokenBox.Visibility == Visibility.Visible;
        if (show) TelegramTokenVisibleBox.Text = TelegramTokenBox.Password;
        else TelegramTokenBox.Password = TelegramTokenVisibleBox.Text;
        TelegramTokenBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        TelegramTokenVisibleBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PressedIconSwap.UpdateKey(TelegramTokenToggle,
            show ? "BuddySettings.Icon.VisibilityOff.Default" : "BuddySettings.Icon.Visibility.Default");
        var tipKey = show ? "L_TT_HideKey" : "L_TT_ShowKey";
        TelegramTokenToggle.SetResourceReference(ToolTipProperty, tipKey);
        TelegramTokenToggle.SetResourceReference(
            System.Windows.Automation.AutomationProperties.NameProperty, tipKey);
    }

    /// <summary>«Проверить бота»: getMe по введённому токену (не требует сохранения).</summary>
    private async void OnTelegramCheckBot(object sender, RoutedEventArgs e)
    {
        var token = (TelegramTokenBox.Visibility == Visibility.Visible
            ? TelegramTokenBox.Password : TelegramTokenVisibleBox.Text)?.Trim() ?? "";
        if (string.IsNullOrEmpty(token))
        {
            TelegramCheckResult.Text = UiText.Tr("Введите токен от @BotFather.", "Enter a token from @BotFather.");
            return;
        }
        TelegramCheckBotBtn.IsEnabled = false;
        TelegramCheckResult.Text = UiText.Tr("Проверяю…", "Checking…");
        try
        {
            using var api = new TelegramBotApiClient(token,
                log: (lvl, msg) => App.Current.Logger.Info($"[tg-check:{lvl}] {msg}", "Telegram"));
            var me = await api.GetMeAsync(CancellationToken.None);
            TelegramCheckResult.Text = $"✓ @{me.Username} (id {me.Id}, {me.FirstName})";
        }
        catch (Exception ex)
        {
            TelegramCheckResult.Text = $"✗ {ex.Message}";
        }
        finally
        {
            TelegramCheckBotBtn.IsEnabled = true;
        }
    }

    /// <summary>«Запустить / Остановить сейчас»: ручной тоггл поверх сохранённого конфига.
    /// Для старта Enabled должен быть выставлен (иначе StartOrReload — no-op).</summary>
    private async void OnTelegramToggleNow(object sender, RoutedEventArgs e)
    {
        var st = App.Current.GetTelegramBotStatus();
        TelegramToggleBtn.IsEnabled = false;
        try
        {
            if (st.IsRunning)
                await App.Current.StopTelegramBotAsync();
            else
            {
                if (_vm.Config.Telegram.Enabled != true)
                    TelegramCheckResult.Text = UiText.Tr(
                        "Включите опцию «Включить Telegram-бота» и сохраните настройки.",
                        "Enable the Telegram bot option and save settings first.");
                App.Current.StartOrReloadTelegramBot();
            }
            UpdateTelegramStatusPanel(App.Current.GetTelegramBotStatus());
        }
        finally
        {
            TelegramToggleBtn.IsEnabled = true;
        }
    }

    private void OnTelegramStatusChanged(TelegramBotStatus st) => UpdateTelegramStatusPanel(st);

    private void UpdateTelegramStatusPanel(TelegramBotStatus st)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => UpdateTelegramStatusPanel(st)); return; }
        var running = st.IsRunning;
        TelegramStatusState.Text = UiText.Tr(
            running ? $"Работает ({st.State})" : $"Остановлен ({st.State})",
            running ? $"Running ({st.State})" : $"Stopped ({st.State})");
        TelegramStatusBot.Text = $"@{st.BotUsername ?? "—"}";
        TelegramStatusUpdates.Text = st.ProcessedUpdates.ToString();
        TelegramStatusActivity.Text = st.LastActivityUtc?.ToLocalTime().ToString("HH:mm:ss dd.MM")
            ?? UiText.Tr("—", "—");
        TelegramStatusError.Text = string.IsNullOrEmpty(st.LastError) ? "—" : st.LastError;
        TelegramToggleBtn.Content = st.IsRunning
            ? UiText.Tr("Остановить сейчас", "Stop now")
            : UiText.Tr("Запустить сейчас", "Start now");
    }
}
