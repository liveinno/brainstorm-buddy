using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FontFamily = System.Windows.Media.FontFamily;
using FlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;

namespace BrainstormBuddy.Controls;

/// <summary>
/// Фразы-слова для частиц Omni: короткое слово или двухстрочная фраза
/// (русская/английская, любые символы — глифы берутся из системного шрифта
/// через <see cref="FormattedText"/>, никакие слова не зашиты в коде).
/// Текст растрируется в альфа-маску один раз на смену фразы и детерминированно
/// просеивается в точечное облако <see cref="VoiceToolShape"/> — в кадре рендер
/// работает по массивам, без аллокаций и без форматирования текста.
/// Точки слоя несут Pulse-модуляцию яркости; геометрия всегда ограничена
/// <see cref="MaxDots"/> и единичным мировым радиусом (читается и на 140px pet).
/// </summary>
internal static class VoiceTextShapes
{
    /// <summary>Потолок точек слоя слов (резерв в буфере рендера).</summary>
    public const int MaxDots = 2600;

    /// <summary>Предел знакоместа на строку: больше — слово всё равно переносится.</summary>
    private const int LineCapChars = 34;

    /// <summary>
    /// Строит точечное облако фразы (максимум две строки; хвост обрезается
    /// маркером «…»). Пустой/пробельный текст → <see langword="null"/>.
    /// X нормирован к ~[-0.83..0.83], Y к ~[-0.39..0.39], Z — лёгкий рельеф ±0.04.
    /// </summary>
    public static VoiceToolShape? Build(string? phrase)
    {
        var lines = Normalize(phrase);
        if (lines.Count == 0) return null;

        const double fontSize = 64.0;
        var typeface = new Typeface(
            new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var fts = new List<FormattedText>(lines.Count);
        double wMax = 0, hTotal = 0;
        foreach (var line in lines)
        {
            var ft = new FormattedText(
                line, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, fontSize, Brushes.White, 1.0);
            fts.Add(ft);
            wMax = Math.Max(wMax, ft.Width);
            hTotal += ft.Height * 1.14;
        }

        int pw = Math.Clamp((int)Math.Ceiling(wMax) + 4, 16, 2048);
        int ph = Math.Clamp((int)Math.Ceiling(hTotal) + 4, 16, 512);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            double y = 2.0;
            foreach (var ft in fts)
            {
                dc.DrawText(ft, new Point(2.0, y));
                y += ft.Height * 1.14;
            }
        }
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);

        var buf = new byte[pw * ph * 4];
        rtb.CopyPixels(buf, pw * 4, 0);

        // Просев в точки: шаг сетки подбирается под бюджет MaxDots — густой
        // текст даёт чуть более редкое облако, но никогда не теряет границу.
        int step = 3;
        for (;;)
        {
            int est = CountCovered(buf, pw, ph, step);
            if (est <= MaxDots - 64 || step >= 8) break;
            step++;
        }

        var xs = new List<float>(MaxDots);
        var ys = new List<float>(MaxDots);
        var edges = new List<bool>(MaxDots);
        float cx = pw * 0.5f, cy = ph * 0.5f;
        for (int yy = 0; yy < ph; yy += step)
        {
            int row = yy * pw * 4;
            for (int xx = 0; xx < pw; xx += step)
            {
                if (buf[row + xx * 4 + 3] < 90) continue;
                bool edge =
                    xx - step < 0 || xx + step >= pw || yy - step < 0 || yy + step >= ph ||
                    buf[row + (xx - step) * 4 + 3] < 90 ||
                    buf[row + (xx + step) * 4 + 3] < 90 ||
                    buf[row - step * pw * 4 + xx * 4 + 3] < 90 ||
                    buf[row + step * pw * 4 + xx * 4 + 3] < 90;
                xs.Add(xx - cx);
                ys.Add(yy - cy);
                edges.Add(edge);
            }
        }
        if (xs.Count == 0) return null;

        // Децимация до MaxDots равномерным шагом (детерминированно).
        int total = xs.Count;
        int[] keep = new int[Math.Min(total, MaxDots - 48)];
        double stride = total / (double)keep.Length;
        for (int i = 0; i < keep.Length; i++) keep[i] = (int)(i * stride);

        // Мировой масштаб: ширина ≤ 1.66, высота ≤ 0.78 — фраза вписана в
        // сцену рендера при любом размере окна (pet 140px читается).
        float scX = 1.66f / Math.Max(1f, wMax == 0 ? pw : (float)wMax);
        float scY = 0.78f / Math.Max(1f, (float)hTotal);
        float sc = Math.Min(scX, scY);

        var s = new VoiceToolShape { Count = keep.Length + 40 };
        s.X = new float[s.Count]; s.Y = new float[s.Count]; s.Z = new float[s.Count];
        s.Nx = new float[s.Count]; s.Ny = new float[s.Count]; s.Nz = new float[s.Count];
        s.X2 = new float[s.Count]; s.Y2 = new float[s.Count]; s.Z2 = new float[s.Count];
        s.Phase = new float[s.Count]; s.Aux = new float[s.Count];
        s.Fade = new float[s.Count]; s.Size = new float[s.Count];
        s.Tone = new byte[s.Count]; s.Anim = new ShapeAnim[s.Count];

        for (int i = 0; i < keep.Length; i++)
        {
            int k = keep[i];
            bool edge = edges[k];
            float h1 = Frac(MathF.Abs(MathF.Sin(k * 127.1f + 311.7f) * 43758.5453f));
            float h2 = Frac(MathF.Abs(MathF.Sin(k * 269.5f + 183.3f) * 28001.8384f));
            s.X[i] = xs[k] * sc;
            s.Y[i] = ys[k] * sc;
            s.Z[i] = (h1 - 0.5f) * 0.08f;
            s.Nx[i] = 0f; s.Ny[i] = 0f; s.Nz[i] = 1f;
            s.Phase[i] = h2;
            s.Aux[i] = 0.8f + h1 * 1.4f;
            s.Fade[i] = 1f;
            s.Size[i] = edge ? 1.02f : 0.92f;
            s.Tone[i] = edge ? (byte)1 : (byte)0;
            // Стабильная читаемость: 72% точек неподвижны, остальные тихо
            // дышат по яркости — слово живое, но не «пляшет».
            s.Anim[i] = h2 < 0.28f ? ShapeAnim.Pulse : ShapeAnim.Static;
        }
        // Тихие искры-всполохи вокруг текста (акцентный тон): ореол читаемости.
        for (int i = keep.Length; i < s.Count; i++)
        {
            int k = i - keep.Length;
            float h1 = Frac(MathF.Abs(MathF.Sin(k * 371.9f + 97.3f) * 43758.5453f));
            float h2 = Frac(MathF.Abs(MathF.Sin(k * 157.7f + 41.9f) * 28001.8384f));
            float h3 = Frac(MathF.Abs(MathF.Sin(k * 89.3f + 233.1f) * 15436.1123f));
            s.X[i] = (h1 - 0.5f) * 1.8f;
            s.Y[i] = (h2 - 0.5f) * 1.0f;
            s.Z[i] = 0.10f + h3 * 0.10f;
            s.Nx[i] = 0f; s.Ny[i] = 0f; s.Nz[i] = 1f;
            s.Phase[i] = h3;
            s.Aux[i] = 1.2f + h1 * 2.2f;
            s.Fade[i] = 0.55f;
            s.Size[i] = 0.9f;
            s.Tone[i] = 2;
            s.Anim[i] = ShapeAnim.Pulse;
        }
        Debug.Assert(s.Count <= MaxDots, $"text {s.Count}");
        return s;
    }

    private static int CountCovered(byte[] buf, int pw, int ph, int step)
    {
        int n = 0;
        for (int yy = 0; yy < ph; yy += step)
        {
            int row = yy * pw * 4;
            for (int xx = 0; xx < pw; xx += step)
                if (buf[row + xx * 4 + 3] >= 90) n++;
        }
        return n;
    }

    /// <summary>
    /// Фраза занимает не более двух строк. Сохраняем явный перенос; длинную строку переносим
    /// по словам на границе <see cref="LineCapChars"/> знакомест; не влезший
    /// остаток заменяется на «…» в конце второй строки.
    /// </summary>
    private static List<string> Normalize(string? phrase)
    {
        var result = new List<string>(2);
        if (string.IsNullOrWhiteSpace(phrase)) return result;

        var cur = new StringBuilder(LineCapChars);
        bool truncated = false;
        foreach (var line in phrase.Trim().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var word in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (cur.Length > 0 && cur.Length + 1 + word.Length > LineCapChars)
                {
                    result.Add(cur.ToString());
                    cur.Clear();
                }
                if (result.Count == 2) { truncated = true; break; }
                if (cur.Length > 0) cur.Append(' ');
                if (word.Length > LineCapChars) cur.Append(word.AsSpan(0, LineCapChars - 1)).Append('…');
                else cur.Append(word);
            }
            if (truncated) break;
            if (cur.Length > 0)
            {
                result.Add(cur.ToString());
                cur.Clear();
            }
        }

        if (truncated && result.Count > 0)
        {
            string last = result[^1];
            if (last.EndsWith('…')) return result;
            if (last.Length >= LineCapChars - 1)
                result[^1] = last[..(LineCapChars - 1)] + "…";
            else
                result[^1] = last + " …";
        }
        return result;
    }

    private static float Frac(float v) => v - MathF.Floor(v);
}
