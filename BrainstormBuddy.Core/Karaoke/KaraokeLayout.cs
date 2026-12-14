using BrainstormBuddy.Config;

namespace BrainstormBuddy.Karaoke;

/// <summary>Karaoke geometry in device-independent units relative to the primary work area.</summary>
public readonly struct KaraokeLayout
{
    private enum Edge { Bottom, Top, Left, Right }

    private readonly Edge _edge;
    private readonly double _workHeight;
    private readonly double _edgeMargin;

    private KaraokeLayout(Edge edge, double workHeight, double edgeMargin, bool fixedHeight,
        double left, double width, double heightLimit, double paddingX, double paddingY)
    {
        _edge = edge;
        _workHeight = workHeight;
        _edgeMargin = edgeMargin;
        IsFixedHeight = fixedHeight;
        Left = left;
        Width = width;
        HeightLimit = heightLimit;
        PaddingX = paddingX;
        PaddingY = paddingY;
    }

    public bool IsFixedHeight { get; }
    public double Left { get; }
    public double Width { get; }
    private double HeightLimit { get; }
    public double PaddingX { get; }
    public double PaddingY { get; }

    public static KaraokeLayout Fit(KaraokeConfig config, double workWidth, double workHeight)
    {
        var edge = config.Position?.Trim().ToUpperInvariant() switch
        {
            "TOP" => Edge.Top,
            "LEFT" => Edge.Left,
            "RIGHT" => Edge.Right,
            _ => Edge.Bottom
        };
        bool side = edge is Edge.Left or Edge.Right;
        // Preserve the chosen edge inset when possible; on a cramped work area don't
        // let an oversized inset use more space than the band itself could occupy.
        double margin = Math.Min(Math.Clamp(config.MarginPx, 0, 200), (side ? workWidth : workHeight) / 2);
        double width = Math.Min(workWidth * Math.Clamp(config.WidthPct, 20, 100) / 100, workWidth - (side ? margin : 0));
        double left = edge switch
        {
            Edge.Left => margin,
            Edge.Right => workWidth - margin - width,
            _ => (workWidth - width) / 2
        };

        double font = Math.Clamp(config.FontSize, 12, 64);
        double pad = Math.Clamp(config.InnerPadding, 0, 80);
        int pct = Math.Clamp(config.HeightPct, 0, 100);
        double idealHeight = pct > 0 ? workHeight * pct / 100
            : side ? workHeight * 0.7
            : font * 1.38 * Math.Clamp(config.MaxLines, 1, 4) + 2 * pad;
        double heightLimit = Math.Min(idealHeight, workHeight - (side ? 0 : margin));

        // Leave room for text even if a profile uses large padding on a small display.
        double paddingX = Math.Min(pad, width / 4);
        double paddingY = Math.Min(pad, Math.Max(0, (heightLimit - Math.Round(font * 1.4) - font * 0.2) / 2));
        return new KaraokeLayout(edge, workHeight, margin, pct > 0, left, width, heightLimit, paddingX, paddingY);
    }

    public double Height(bool hasContent, double contentHeight)
        => !hasContent ? 0 : IsFixedHeight ? HeightLimit : Math.Min(HeightLimit, contentHeight + 2 * PaddingY);

    public double Top(double height) => _edge switch
    {
        Edge.Top => _edgeMargin,
        Edge.Left or Edge.Right => (_workHeight - height) / 2,
        _ => _workHeight - _edgeMargin - height
    };
}
