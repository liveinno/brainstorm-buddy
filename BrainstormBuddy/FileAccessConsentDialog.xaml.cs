using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using BrainstormBuddy.Tools;

namespace BrainstormBuddy;

/// <summary>
/// BB-2.62: локальная карточка согласия на доступ file.*-инструмента к пути
/// вне настроенных корней (BuddyTools.FileRoots / WorkspacePath пространства).
/// Показывает нормализованный целевой путь, операцию и (если возможно) папку,
/// которая будет сохранена при «Всегда». «Разрешить» — разовый доступ к этому
/// пути, «Нет» — отказ (ничего не запоминается), «Всегда» — постоянный корень
/// (host сохраняет <see cref="BuddyFileConsentRequest.SuggestedRoot"/> в
/// FileRoots до выдачи grant'а).
/// Системные/защищённые пути сюда не доходят — их режет FileAccessConsent раньше.
/// </summary>
public partial class FileAccessConsentDialog : Window
{
    /// <summary>Deeplink-цель настройки корней (SettingsCatalog id).</summary>
    public const string FileRootsSettingId = SettingsCatalog.FileRootsSettingId;

    private BuddyFileConsentChoice _choice = BuddyFileConsentChoice.Deny;

    public FileAccessConsentDialog(BuddyFileConsentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        InitializeComponent();

        var opName = T("L_FileConsent_Op_" + request.Operation, request.Operation.ToString());
        var opFmt = T("L_FileConsent_OpFmt",
            "Brainstorm Buddy wants to perform \"{0}\" — {1}:");
        OperationText.Text = string.Format(opFmt, request.ToolId, opName);
        PathText.Text = request.Path;

        if (!string.IsNullOrWhiteSpace(request.SuggestedRoot))
        {
            AlwaysText.Text = string.Format(
                T("L_FileConsent_AlwaysFmt",
                    "Always allows future access to this folder: {0}"),
                request.SuggestedRoot);
        }
        else
        {
            // Постоянное правило для этого пути невозможно (корень тома /
            // профиль пользователя) — кнопку «Всегда» не показываем.
            AlwaysText.Visibility = Visibility.Collapsed;
            AlwaysBtn.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Выбранный ответ; Deny — при закрытии крестиком/Esc.</summary>
    public BuddyFileConsentChoice Choice => _choice;

    /// <summary>Модальный показ; вернуть выбранный вариант (Deny по умолчанию).</summary>
    public BuddyFileConsentChoice ShowConsentDialog()
    {
        ShowDialog();
        return _choice;
    }

    /// <summary>
    /// Host-шов: открывает карточку на UI-потоке. Любой сбой/отсутствие окон —
    /// Deny (вызов вне диалогового контекста никогда не повышает доступ).
    /// </summary>
    public static Task<BuddyFileConsentChoice> ShowOnUiAsync(
        BuddyFileConsentRequest request, Window? owner, Dispatcher dispatcher, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(dispatcher);
        return dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested) return BuddyFileConsentChoice.Deny;
            if (owner == null || !owner.IsLoaded || !owner.IsVisible) return BuddyFileConsentChoice.Deny;
            var dlg = new FileAccessConsentDialog(request);
            dlg.Owner = owner;
            using var registration = ct.Register(() => dispatcher.BeginInvoke(new Action(() =>
            {
                if (dlg.IsVisible) dlg.Close();
            })));
            return ct.IsCancellationRequested ? BuddyFileConsentChoice.Deny : dlg.ShowConsentDialog();
        }).Task;
    }

    private void OnAllow(object sender, RoutedEventArgs e)
    {
        _choice = BuddyFileConsentChoice.AllowOnce;
        DialogResult = true;
    }

    private void OnDeny(object sender, RoutedEventArgs e)
    {
        _choice = BuddyFileConsentChoice.Deny;
        DialogResult = false;
    }

    private void OnAlways(object sender, RoutedEventArgs e)
    {
        _choice = BuddyFileConsentChoice.AlwaysForFolder;
        DialogResult = true;
    }

    private void OnSettingsLink(object sender, RoutedEventArgs e)
    {
        _choice = BuddyFileConsentChoice.Deny;
        DialogResult = false;
        try { App.Current.OpenSettingsAndHighlight(FileRootsSettingId); }
        catch (Exception ex) { App.Current.Logger?.Warn($"Consent settings link failed: {ex.Message}", "UI"); }
    }

    private static string T(string key, string fallback) =>
        System.Windows.Application.Current.TryFindResource(key) as string ?? fallback;
}
