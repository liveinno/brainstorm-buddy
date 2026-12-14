using System;
using System.Diagnostics;

namespace BrainstormBuddy;

/// <summary>Открытие ссылок из markdown-текста. Общий помощник для окон
/// (история встреч, «Спросить память», транскрибация файлов, оверлей):
/// открываем http/https/mailto и внутренние ссылки настроек только по явному
/// клику пользователя. Внутренние ссылки не передаём оболочке ОС.</summary>
internal static class MarkdownLinkOpener
{
    public static void Open(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return;
        if (uri.AbsoluteUri is Config.InstalledUserGuide.RussianLink or Config.InstalledUserGuide.EnglishLink)
        {
            var path = Config.InstalledUserGuide.Resolve(Native.StealthModeService.InstallationDirectory, uri.AbsoluteUri);
            if (path != null)
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); return; }
                catch (System.ComponentModel.Win32Exception) { /* No PDF viewer or file removed. */ }
            }
            App.Current.Notifier.ShowWarning(Native.StealthModeService.DisplayName, App.Current.T("L_GuideOpenFailed"));
            return;
        }
        if (uri.Scheme == "buddy" && uri.Host == "settings")
        {
            var setting = SettingsCatalog.Resolve(Uri.UnescapeDataString(uri.AbsolutePath.Trim('/')));
            if (setting != null)
                App.Current.OpenSettingsAndHighlight(setting.Id);
            return;
        }
        if (uri.Scheme is not ("http" or "https" or "mailto")) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { /* браузер или почтовый клиент не запустился — молча */ }
    }
}
