using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using BrainstormBuddy.Transcription;

namespace BrainstormBuddy.Controls;

public sealed class ThreadWorkBadge : System.Windows.Controls.ContentControl
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status),
        typeof(ThreadWorkStatus), typeof(ThreadWorkBadge), new PropertyMetadata(ThreadWorkStatus.Idle, (o, _) => ((ThreadWorkBadge)o).Refresh()));
    public ThreadWorkStatus Status { get => (ThreadWorkStatus)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
    private readonly RotateTransform _turn = new();
    private readonly Path _glyph = new() { Stretch = Stretch.Uniform, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, RenderTransformOrigin = new System.Windows.Point(.5, .5) };
    private static readonly Geometry Glass = Shape("M2,1 H12 M3,1 C3,5 5,6 7,7 C9,8 11,10 11,13 M11,1 C11,5 9,6 7,7 C5,8 3,10 3,13 M2,13 H12");
    private static readonly Geometry Tick = Shape("M1,7 L5,11 L13,2");
    private static readonly Geometry Stop = Shape("M7,1 L7,8 M7,11 L7,12");
    private static Geometry Shape(string data) { var g = Geometry.Parse(data); g.Freeze(); return g; }
    public ThreadWorkBadge()
    {
        Width = Height = 13; Margin = new Thickness(0, 0, 6, 0); VerticalAlignment = VerticalAlignment.Center;
        _glyph.RenderTransform = _turn; Content = _glyph; Focusable = false;
        Loaded += (_, _) => Refresh(); Unloaded += (_, _) => _turn.BeginAnimation(RotateTransform.AngleProperty, null);
        Refresh();
    }
    private void Refresh()
    {
        Visibility = Status == ThreadWorkStatus.Idle ? Visibility.Collapsed : Visibility.Visible;
        _turn.BeginAnimation(RotateTransform.AngleProperty, null);
        _glyph.Data = Status == ThreadWorkStatus.Running ? Glass : Status == ThreadWorkStatus.Completed ? Tick : Stop;
        _glyph.SetResourceReference(ShapeStroke, Status == ThreadWorkStatus.Interrupted ? "WarnBrush" : "AccentBrush");
        ToolTip = Status switch { ThreadWorkStatus.Running => UiText.Tr("Задача выполняется", "Working"), ThreadWorkStatus.Completed => UiText.Tr("Новый результат", "New result"), ThreadWorkStatus.Interrupted => UiText.Tr("Задача прервана", "Task interrupted"), _ => null };
        if (Status == ThreadWorkStatus.Running && IsLoaded && SystemParameters.ClientAreaAnimation)
        {
            var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(2.5), RepeatBehavior = RepeatBehavior.Forever };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromPercent(0)));
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromPercent(.65)));
            anim.KeyFrames.Add(new SplineDoubleKeyFrame(180, KeyTime.FromPercent(1), new KeySpline(.4, 0, .2, 1)));
            _turn.BeginAnimation(RotateTransform.AngleProperty, anim);
        }
    }
    private static readonly DependencyProperty ShapeStroke = System.Windows.Shapes.Shape.StrokeProperty;
}
