using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace BrainstormBuddy.Controls;

/// <summary>Фаза ответа со счётчиком и сегментной полосой, если задан предел шагов.</summary>
public partial class StepProgressIndicator : System.Windows.Controls.UserControl
{
    private const int MaxSegments = 24;
    private Storyboard? _pulse;

    public StepProgressIndicator()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => SyncAnimation();
    }

    // ------- Публичный API -------

    /// <summary>Название фазы без счётчика.</summary>
    public string StageLabelText
    {
        get => (string)GetValue(StageLabelTextProperty);
        set => SetValue(StageLabelTextProperty, value);
    }
    public static readonly DependencyProperty StageLabelTextProperty =
        DependencyProperty.Register(nameof(StageLabelText), typeof(string), typeof(StepProgressIndicator),
            new PropertyMetadata(string.Empty, (d, e) => ((StepProgressIndicator)d).UpdateLabel((string)e.NewValue)));

    /// <summary>Текущий заполненный шаг (0…Total).</summary>
    public int Step
    {
        get => (int)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }
    public static readonly DependencyProperty StepProperty =
        DependencyProperty.Register(nameof(Step), typeof(int), typeof(StepProgressIndicator),
            new PropertyMetadata(0, (d, e) => ((StepProgressIndicator)d).RefreshSegments(animate: true)));

    /// <summary>Предел шагов. Ноль означает, что счётчик и полоса скрыты.</summary>
    public int Total
    {
        get => (int)GetValue(TotalProperty);
        set => SetValue(TotalProperty, value);
    }
    public static readonly DependencyProperty TotalProperty =
        DependencyProperty.Register(nameof(Total), typeof(int), typeof(StepProgressIndicator),
            new PropertyMetadata(0, (d, e) => ((StepProgressIndicator)d).RefreshSegments(animate: false)));

    public double GenerationRate
    {
        get => (double)GetValue(GenerationRateProperty);
        set => SetValue(GenerationRateProperty, value);
    }
    public static readonly DependencyProperty GenerationRateProperty =
        DependencyProperty.Register(nameof(GenerationRate), typeof(double), typeof(StepProgressIndicator),
            new PropertyMetadata(0d, (d, e) => ((StepProgressIndicator)d).UpdateRate((double)e.NewValue)));

    private void UpdateRate(double rate)
    {
        // Ui.ShowLiveTokenRate (2.77.0): общий тумблер живого «≈ N ток/с» —
        // выключает и метку индикатора, и RateText в шапке ответа.
        var show = rate > 0 && BrainstormBuddy.OverlayWindow.ShowLiveTokenRate;
        RateLabel.Text = show ? UiText.Tr($"≈ {rate:N0} ток/с", $"≈ {rate:N0} tok/s") : string.Empty;
        RateLabel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateAutomationName();
    }

    private void UpdateLabel(string label)
    {
        StageLabel.Text = label;
        UpdateAutomationName();
    }

    private void UpdateAutomationName()
    {
        var label = StageLabel.Text;
        if (StepCounter.Visibility == Visibility.Visible) label += " " + StepCounter.Text;
        if (RateLabel.Visibility == Visibility.Visible) label += " · " + RateLabel.Text;
        AutomationProperties.SetName(this, label);
    }

    private void SyncAnimation()
    {
        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            _pulse?.Stop(this);
            return;
        }
        _pulse ??= (Storyboard)Resources["PulseStoryboard"];
        _pulse.Begin(this, isControllable: true);
    }

    private void RefreshSegments(bool animate)
    {
        var total = Math.Max(0, Total);
        var step = Math.Clamp(Step, 0, total);
        StepCounter.Text = total > 0 ? $"{step}/{total}" : string.Empty;
        StepCounter.Visibility = SegmentsBar.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAutomationName();
        if (total == 0) return;

        // Малые пределы: деление на шаг. Большие пределы: деления показывают долю N/M.
        var count = Math.Min(total, MaxSegments);
        if (SegmentsPanel.Children.Count != count)
        {
            SegmentsPanel.Children.Clear();
            for (var i = 0; i < count; i++)
            {
                var seg = new Border
                {
                    Width = 12,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
                };
                // DynamicResource на темные кисти — живое переключение тем.
                seg.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
                SegmentsPanel.Children.Add(seg);
            }
        }

        // При N > 0 видно хотя бы одно деление; полная полоса — только при N == M.
        var filled = step == 0 ? 0 : Math.Max(1, (int)((long)step * count / total));
        for (var i = 0; i < SegmentsPanel.Children.Count; i++)
        {
            var seg = (Border)SegmentsPanel.Children[i];
            if (i < filled)
            {
                if (!ReferenceEquals(seg.Tag, "on"))
                {
                    seg.Tag = "on";
                    seg.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                    if (animate)
                    {
                        // Плавное «включение» деления — один проход, не цикл.
                        seg.BeginAnimation(OpacityProperty,
                            new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(260))
                            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                    }
                }
            }
            else if (ReferenceEquals(seg.Tag, "on"))
            {
                seg.Tag = null;
                seg.BeginAnimation(OpacityProperty, null);
                seg.Opacity = 1;
                seg.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
            }
        }
    }
}
