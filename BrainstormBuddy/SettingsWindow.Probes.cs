using System.Windows;
using System.Windows.Controls;
using BrainstormBuddy.Ai;
using BrainstormBuddy.Core.Images;

namespace BrainstormBuddy;

/// <summary>
/// Партиал вкладки «API»: замер скорости LLM и пробник поддержки изображений.
/// По явному клику отправляет тестовый запрос без данных пользователя и истории.
/// Замер и проба берут модель и ключ из текущих полей настроек.
/// </summary>
public partial class SettingsWindow
{
    // ── Замер скорости LLM ────────────────────────────────────────────────

    /// <summary>
    /// «Замерить скорость»: один скрытый детерминированный запрос ~1500 симв.
    /// (без истории чата и без учёта токенов в счётчиках). Показывает токены из
    /// реального usage и скорость вывода: общую (весь запрос) и генерационную
    /// (между первым и последним токеном SSE — доступно только при потоке).
    /// </summary>
    private async void OnLlmSpeedTest(object sender, RoutedEventArgs e)
    {
        if (_vm.ApiClient is not OpenAiClient client)
        {
            LlmSpeedStatusText.Text = UiText.Tr(
                "Замер недоступен: нет LLM-клиента",
                "Speed test unavailable: no LLM client");
            LlmSpeedStatusText.SetResourceReference(ForegroundProperty, "WarnBrush");
            return;
        }
        LlmSpeedTestBtn.IsEnabled = false;
        LlmSpeedStatusText.Text = UiText.Tr(
            "Замеряю: один запрос на выбранную модель…",
            "Measuring: one request to the selected model…");
        LlmSpeedStatusText.SetResourceReference(ForegroundProperty, "TextMutedBrush");
        App.Current.Logger.Info($"Settings: LLM speed probe started, model={_vm.ChatModel}", "UI");
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(
                System.TimeSpan.FromSeconds(150));
            var r = await client.MeasureSpeedAsync(cts.Token);
            LlmSpeedStatusText.Text = FormatLlmSpeedResult(r);
            LlmSpeedStatusText.SetResourceReference(ForegroundProperty,
                r.Ok && r.OutputTokensPerSecond != null ? "AccentBrush"
                : r.Ok ? "WarnBrush" : "ErrorBrush");
            App.Current.Logger.Info(
                $"Settings: LLM speed probe ok={r.Ok} completion={r.CompletionTokens}t " +
                $"elapsed={r.ElapsedSeconds:0.0}s out={r.OutputTokensPerSecond:0.#}t/s " +
                $"gen={r.GenerationTokensPerSecond:0.#}t/s", "UI");
        }
        catch (OperationCanceledException)
        {
            LlmSpeedStatusText.Text = UiText.Tr(
                "Замер прерван по таймауту",
                "Speed test cancelled by timeout");
            LlmSpeedStatusText.SetResourceReference(ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex)
        {
            // Не показываем ex.Message на экране — текст исключения может тащить
            // URL/креды; в лог пишем только тип и безопасный контекст.
            LlmSpeedStatusText.Text = UiText.Tr(
                "Замер не удался — подробности в журнале",
                "Speed test failed — see log for details");
            LlmSpeedStatusText.SetResourceReference(ForegroundProperty, "ErrorBrush");
            App.Current.Logger.Warn($"Settings: LLM speed probe failed ({ex.GetType().Name})", "UI");
        }
        finally { LlmSpeedTestBtn.IsEnabled = true; }
    }

    /// <summary>
    /// Строка результата замера (локализованная). Формулировки скорости явные:
    /// «ток/с» — completion-токены на ВСЁ время запроса (POST → последний байт);
    /// «генерация» — те же токены на окно [первый → последний токен] SSE.
    /// Без usage провайдера скорость не считаем; при ReasoningOnly подписываем,
    /// что в токены входит скрытое рассуждение (это не «видимая» генерация).
    /// </summary>
    private static string FormatLlmSpeedResult(LlmSpeedResult r)
    {
        if (!r.Ok)
        {
            var baseMsg = UiText.Tr("Замер не удался", "Speed test failed");
            // Note из Core — уже безопасный код («HTTP 401», «timeout 120s»,
            // «network: HttpRequestException»), показываем как есть.
            return string.IsNullOrEmpty(r.Note) ? "✗ " + baseMsg : $"✗ {baseMsg}: {r.Note}";
        }
        var parts = new System.Text.StringBuilder();
        parts.Append("✓ ").Append(r.CompletionTokens)
            .Append(UiText.Tr(" ток · ", " tok · "))
            .Append(r.ElapsedSeconds.ToString("0.0")).Append(" s");
        if (r.OutputTokensPerSecond is double tps)
            parts.Append(" · ").Append(tps.ToString("0.#"))
                .Append(UiText.Tr(" ток/с (весь запрос)", " tok/s (whole request)"));
        if (r.GenerationTokensPerSecond is double gps)
        {
            parts.Append(" · ").Append(UiText.Tr("генерация", "generation"))
                .Append(' ').Append(gps.ToString("0.#"))
                .Append(UiText.Tr(" ток/с", " tok/s"));
        }
        if (r.FirstDeltaSeconds is double ttft)
        {
            parts.Append(" · ").Append(UiText.Tr("первый токен", "first token"))
                .Append(' ').Append(ttft.ToString("0.0")).Append(" s");
        }
        if (r.ReasoningOnly)
            parts.Append(UiText.Tr(" · в токены входит скрытое рассуждение",
                                   " · tokens include hidden reasoning"));
        if (!r.UsageReported)
            parts.Append(UiText.Tr(" · usage не сообщён провайдером",
                                   " · usage not reported by provider"));
        else if (!r.Streamed)
            parts.Append(UiText.Tr(" · ответ буфером, генерационная скорость недоступна",
                                   " · buffered response, generation speed unavailable"));
        if (r.FinishReason == "length")
            parts.Append(UiText.Tr(" · ответ урезан лимитом (finish=length)",
                                   " · output cut by limit (finish=length)"));
        else if (!string.IsNullOrEmpty(r.Note))
            parts.Append(" · ").Append(r.Note);
        return parts.ToString();
    }

    // ── Пробник поддержки изображений ─────────────────────────────────────

    private static readonly ImageSupportInfo UnknownImageSupport = new(ImageSupportState.Unknown, ImageSupportSource.None, default, null);
    private ImageCapabilityKey? _imageProbeKey;

    /// <summary>
    /// Кнопка «Проверить изображения»: проба по ТЕКУЩЕМУ конфигу окна (_vm.Config.Api —
    /// тот же объект, что у App.Config, поэтому правки полей видны без «Сохранить»),
    /// запрос и ключ кэша об одной паре endpoint/модель. Статус показывает причину
    /// (info.Note): «пустой ответ», «HTTP 400: MissingSessionID», текст отказа API.
    /// При смене модели во время запроса показываем кэш новой модели.
    /// </summary>
    internal async Task RunImageProbeAsync()
    {
        var caps = App.Current.ImageCapabilities;
        if (caps == null || _imageProbeKey != null) return;
        var api = _vm.Config.Api;
        var key = ImageCapabilityService.KeyFor(api);
        _imageProbeKey = key;
        RefreshImageSupportStatus();
        bool failed = false;
        try
        {
            await caps.ProbeAsync(api, System.Threading.CancellationToken.None);
        }
        catch (Exception ex)
        {
            failed = true;
            App.Current.Logger.Warn($"Settings: image probe failed ({ex.GetType().Name})", "UI");
        }
        finally
        {
            _imageProbeKey = null;
            RefreshImageSupportStatus();
            if (failed && ImageCapabilityService.KeyFor(_vm.Config.Api) == key)
            {
                ImageSupportText.Text = UiText.Tr(
                    "Проверка не удалась — подробности в журнале",
                    "Probe failed — see log for details");
                ImageSupportText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            }
        }
    }

    private void SetImageSupportStatus(ImageSupportInfo info)
    {
        ImageSupportText.Text = FormatImageSupportStatus(info);
        ImageSupportText.SetResourceReference(TextBlock.ForegroundProperty, info.State switch
        {
            ImageSupportState.Supported => "SuccessBrush",
            ImageSupportState.Unsupported => "ErrorBrush",
            _ => "TextMutedBrush",
        });
    }

    /// <summary>
    /// Текст статуса поддержки изображений: состояние + источник (как раньше)
    /// и — главное для диагностики — причина из info.Note, если сервис её дал
    /// (содержимое Note формируется Core из безопасных данных: статус, укороченное
    /// сообщение провайдера без креда, признак finish=length).
    /// </summary>
    internal string FormatImageSupportStatus(ImageSupportInfo info)
    {
        var key = info.State switch
        {
            ImageSupportState.Supported => "L_ImgSupport_Supported",
            ImageSupportState.Unsupported => "L_ImgSupport_Unsupported",
            _ => "L_ImgSupport_Unknown",
        };
        var src = info.Source switch
        {
            ImageSupportSource.ProviderCatalog => "L_ImgSupport_Catalog",
            ImageSupportSource.ExplicitProbe => "L_ImgSupport_Probe",
            ImageSupportSource.ApiRefusal => "L_ImgSupport_Confirmed",
            _ => null,
        };
        var text = src == null
            ? (string)FindResource(key)
            : $"{(string)FindResource(key)} ({(string)FindResource(src)})";
        return string.IsNullOrWhiteSpace(info.Note) ? text : $"{text} — {info.Note}";
    }
}
