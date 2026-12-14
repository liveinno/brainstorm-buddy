using System;
using System.Windows;
using System.Windows.Input;

namespace BrainstormBuddy;

/// <summary>Стадии сжатия треда для прогресс-индикатора оверлея.
/// App.Spaces → ApplyThreadCompaction; Idle — индикатор скрыт.</summary>
public enum OverlayThreadCompactionStage
{
    Idle,
    Reading,
    Summarizing,
    CreatingThread,
    Done,
    Failed,
    Cancelled,
}

public partial class OverlayWindow
{
    /// <summary>Запрос отмены сжатия: кнопка прогресс-UI или двойной клик
    /// по кнопке «Сжать» во время прогона.</summary>
    public event Action? ThreadCompactionCancelRequested;

    private bool _compactionUiWired;
    private bool _compactionRunning;

    /// <summary>True, когда сжатие треда идёт прямо сейчас (для XAML-биндингов
    /// и проверки двойного клика).</summary>
    public bool IsThreadCompactionRunning => _compactionRunning;

    /// <summary>Ход сжатия треда: стадия + необязательная деталь (текст ошибки).
    /// Вызывается с любого потока. Прогресс-элементы берутся по имени и
    /// опциональны: пока XAML их не имеет, работает fallback — смена ToolTip
    /// кнопки «Сжать» + вспышки статуса на финальных стадиях.</summary>
    public void ApplyThreadCompaction(OverlayThreadCompactionStage stage, string? detail)
    {
        RunOnUi(() =>
        {
            EnsureCompactionWiring();

            _compactionRunning = stage is OverlayThreadCompactionStage.Reading
                or OverlayThreadCompactionStage.Summarizing
                or OverlayThreadCompactionStage.CreatingThread;

            var bar = FindName("ThreadCompactionBar") as FrameworkElement;
            var text = FindName("ThreadCompactionText") as System.Windows.Controls.TextBlock;
            var cancelBtn = FindName("ThreadCompactionCancelBtn") as FrameworkElement;

            if (bar != null)
                bar.Visibility = stage == OverlayThreadCompactionStage.Idle
                    ? Visibility.Collapsed : Visibility.Visible;
            if (cancelBtn != null)
                cancelBtn.Visibility = _compactionRunning
                    ? Visibility.Visible : Visibility.Collapsed;

            var label = StageLabel(stage, detail);
            if (text != null) text.Text = label;
            CompactThreadButton.ToolTip = label;

            // Финальные стадии дублируем вспышкой — исход виден и без progress-UI.
            switch (stage)
            {
                case OverlayThreadCompactionStage.Done:
                    FlashStatus(UiText.Tr("Тред сжат в новый чистый тред.",
                        "Thread compacted into a clean thread."));
                    break;
                case OverlayThreadCompactionStage.Failed:
                    FlashStatus(UiText.Tr("Сжатие треда не удалось.",
                        "Thread compaction failed.") + (string.IsNullOrWhiteSpace(detail) ? "" : $" — {detail}"));
                    break;
                case OverlayThreadCompactionStage.Cancelled:
                    break; // App уже показывает тост отмены
            }
        });
    }

    /// <summary>Клик кнопки отмены в прогресс-UI (подключается из XAML родителем:
    /// Click="OnThreadCompactionCancelClick").</summary>
    private void OnThreadCompactionCancelClick(object sender, RoutedEventArgs e)
        => ThreadCompactionCancelRequested?.Invoke();

    /// <summary>Двойной клик по «Сжать» во время прогона — отмена.</summary>
    private void OnCompactButtonMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && _compactionRunning)
        {
            e.Handled = true;
            ThreadCompactionCancelRequested?.Invoke();
        }
    }

    private void EnsureCompactionWiring()
    {
        if (_compactionUiWired) return;
        _compactionUiWired = true;
        CompactThreadButton.PreviewMouseLeftButtonDown += OnCompactButtonMouseDown;
    }

    private static string StageLabel(OverlayThreadCompactionStage stage, string? detail) => stage switch
    {
        OverlayThreadCompactionStage.Reading =>
            UiText.Tr("Сжатие треда: читаю контекст…", "Compacting: reading context…"),
        OverlayThreadCompactionStage.Summarizing =>
            UiText.Tr("Сжатие треда: LLM-выжимка… (двойной клик — отмена)",
                      "Compacting: summarizing… (double-click to cancel)"),
        OverlayThreadCompactionStage.CreatingThread =>
            UiText.Tr("Сжатие треда: открываю чистый тред…", "Compacting: opening clean thread…"),
        OverlayThreadCompactionStage.Done =>
            UiText.Tr("Тред сжат.", "Thread compacted."),
        OverlayThreadCompactionStage.Failed =>
            UiText.Tr("Сжатие треда не удалось.", "Thread compaction failed.")
                + (string.IsNullOrWhiteSpace(detail) ? "" : $" — {detail}"),
        OverlayThreadCompactionStage.Cancelled =>
            UiText.Tr("Сжатие отменено.", "Compaction cancelled."),
        _ => UiText.Tr("Сжать в чистый тред", "Compact into a clean thread"),
    };
}
