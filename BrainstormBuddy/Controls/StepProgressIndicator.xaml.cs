using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace BrainstormBuddy.Controls;

/// <summary>
/// Живой индикатор многошагового tool-loop («Запрос к LLM 3/12»): пульсирующий
/// орб + бегущий shimmer по метке + «дышащие» точки + сегментный прогресс N/Total.
/// Показывать только на время активного запроса — анимации запускаются, когда
/// контрол виден, и останавливаются при скрытии (без фоновых тиков).
/// Аллокаций на тик нет: Storyboard на патементных свойствах, сегменты
/// создаются один раз под Total и перекрашиваются при смене шага.
/// </summary>
public partial class StepProgressIndicator : System.Windows.Controls.UserControl
{
    private Storyboard? _pulse;
    private int _segmentsBuilt;
    private double _segmentWidth = 14;
    private double _segmentHeight = 4;
    private double _segmentGap = 3;

    public StepProgressIndicator()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => SyncAnimation();
    }

    // ------- Публичный API -------

    /// <summary>Метка этапа («Запрос к LLM»). Пустая строка скрывает текст.</summary>
    public string StageLabelText
    {
        get => (string)GetValue(StageLabelTextProperty);
        set => SetValue(StageLabelTextProperty, value);
    }
    public static readonly DependencyProperty StageLabelTextProperty =
        DependencyProperty.Register(nameof(StageLabelText), typeof(string), typeof(StepProgressIndicator),
            new PropertyMetadata(string.Empty, (d, e) => ((StepProgressIndicator)d).StageLabel.Text = (string)e.NewValue));

    /// <summary>Текущий заполненный шаг (0…Total).</summary>
    public int Step
    {
        get => (int)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }
    public static readonly DependencyProperty StepProperty =
        DependencyProperty.Register(nameof(Step), typeof(int), typeof(StepProgressIndicator),
            new PropertyMetadata(0, (d, e) => ((StepProgressIndicator)d).RefreshSegments(animate: true)));

    /// <summary>Всего шагов (показывает «N/Total» и число делений).</summary>
    public int Total
    {
        get => (int)GetValue(TotalProperty);
        set => SetValue(TotalProperty, value);
    }
    public static readonly DependencyProperty TotalProperty =
        DependencyProperty.Register(nameof(Total), typeof(int), typeof(StepProgressIndicator),
            new PropertyMetadata(0, (d, e) => ((StepProgressIndicator)d).RefreshSegments(animate: false)));

    /// <summary>Показывать сегментную полосу под строкой (False — компактный
    /// вариант для статус-строки/футера: только метка, точки и счётчик).</summary>
    public bool ShowSegments
    {
        get => (bool)GetValue(ShowSegmentsProperty);
        set => SetValue(ShowSegmentsProperty, value);
    }
    public static readonly DependencyProperty ShowSegmentsProperty =
        DependencyProperty.Register(nameof(ShowSegments), typeof(bool), typeof(StepProgressIndicator),
            new PropertyMetadata(true, (d, e) => ((StepProgressIndicator)d).RefreshSegments(animate: false)));

    /// <summary>Краткая установка этапа: метка + N/Total одним вызовом.</summary>
    public void SetStage(string label, int step, int total)
    {
        SetCurrentValue(StageLabelTextProperty, label);
        SetCurrentValue(TotalProperty, total);
        SetCurrentValue(StepProperty, step);
        RefreshSegments(animate: false);
    }

    /// <summary>Геометрия делений под компактный вариант.</summary>
    public void SetSegmentSize(double width, double height, double gap)
    {
        _segmentWidth = width;
        _segmentHeight = height;
        _segmentGap = gap;
        _segmentsBuilt = 0; // перестроить при следующем Refresh
        RefreshSegments(animate: false);
    }

    // ------- Внутреннее -------

    private void SyncAnimation()
    {
        if (!IsVisible)
        {
            _pulse?.Stop(this);
            return;
        }
        _pulse ??= (Storyboard)Resources["PulseStoryboard"];
        _pulse.Begin(this, isControllable: true);
    }

    private void RefreshSegments(bool animate)
    {
        var total = Total;
        StepCounter.Text = total > 0 ? $"{Math.Min(Step, total)}/{total}" : string.Empty;
        SegmentsPanel.Visibility = ShowSegments && total > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (total <= 0 || !ShowSegments) return;

        if (_segmentsBuilt != total)
        {
            _segmentsBuilt = total;
            SegmentsPanel.Children.Clear();
            for (var i = 0; i < total; i++)
            {
                var seg = new Border
                {
                    Width = _segmentWidth,
                    Height = _segmentHeight,
                    CornerRadius = new CornerRadius(_segmentHeight / 2),
                    Margin = new Thickness(i == 0 ? 0 : _segmentGap, 0, 0, 0),
                    Opacity = 1,
                };
                // DynamicResource на темные кисти — живое переключение тем.
                seg.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
                SegmentsPanel.Children.Add(seg);
            }
        }

        var step = Math.Min(Math.Max(Step, 0), total);
        for (var i = 0; i < SegmentsPanel.Children.Count; i++)
        {
            var seg = (Border)SegmentsPanel.Children[i];
            if (i < step)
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
