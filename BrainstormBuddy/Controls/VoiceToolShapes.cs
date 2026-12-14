using System.Diagnostics;

namespace BrainstormBuddy.Controls;

/// <summary>
/// Канал покадровой анимации одной точки фигуры инструмента. Все каналы —
/// чистая функция времени и предвычисленных массивов (0 аллокаций в кадре).
/// Для <see cref="ShapeAnim.Flow"/>/<see cref="ShapeAnim.PingPong"/>/<see cref="ShapeAnim.Spark"/>
/// точка движется между (X,Y,Z) и (X2,Y2,Z2); для <see cref="ShapeAnim.SpinCW"/>/
/// <see cref="ShapeAnim.SpinCCW"/> (X2,Y2) — центр вращения в плоскости XY;
/// для <see cref="ShapeAnim.Orbit"/> точка вращается вокруг оси
/// <see cref="VoiceToolShapes.OrbitAx"/>/Ay/Az со скоростью Aux.
/// </summary>
internal enum ShapeAnim : byte
{
    Static = 0,
    /// <summary>Дыхание яркости/размера (города глобуса, синапсы, блёстки).</summary>
    Pulse = 1,
    /// <summary>Бег по прямой P→P2 с зацикливанием (струйка песка).</summary>
    Flow = 2,
    /// <summary>Плавное движение P↔P2 туда-обратно (сканирующий луч документа).</summary>
    PingPong = 3,
    /// <summary>Искра по дуге между полушариями мозга с вспышкой альфы.</summary>
    Spark = 4,
    /// <summary>Орбита вокруг третьей оси (кольцо и спутники глобуса).</summary>
    Orbit = 5,
    /// <summary>Вращение вокруг (X2,Y2) по часовой (большая шестерня, стрелки часов).</summary>
    SpinCW = 6,
    /// <summary>Вращение вокруг (X2,Y2) против часовой (малая шестерня).</summary>
    SpinCCW = 7,
    /// <summary>Синусоидальный бег P↔P2 туда-обратно по произвольной оси
    /// (подпрыгивающая средняя пластина, стрелка-укол мишени); Aux — скорость рад/с.</summary>
    Slide = 8,
    /// <summary>Циклический пробег P→P2 с затуханием альфы у концов и прыжком
    /// назад (строки терминала, ключ к скважине); Aux — циклов/с, Phase — сдвиг 0..1.</summary>
    FlowPath = 9,
}

/// <summary>
/// Предвычисленное точечное облако одной 3D-фигуры инструмента: позиции,
/// нормали, вторые опорные точки анимации, фазы, скорости, затухание следа,
/// множитель размера, индекс тона (0..2) и канал анимации.
/// </summary>
internal sealed class VoiceToolShape
{
    public int Count;
    public float[] X = [];
    public float[] Y = [];
    public float[] Z = [];
    public float[] Nx = [];
    public float[] Ny = [];
    public float[] Nz = [];
    public float[] X2 = [];
    public float[] Y2 = [];
    public float[] Z2 = [];
    public float[] Phase = [];
    public float[] Aux = [];
    public float[] Fade = [];
    public float[] Size = [];
    public byte[] Tone = [];
    public ShapeAnim[] Anim = [];
}

/// <summary>
/// Процедурные 3D-фигуры инструментов для <see cref="VoiceSphereControl"/>:
/// песочные часы с текущим песком, глобус с орбитой-спутником, мозг с бегущими
/// синапсами, документ со сканирующим лучом, две сцеплённые шестерёнки,
/// бумажный самолётик со следом, пульсирующее сердце, терминал с бегущими
/// строками, часы со стрелками, связка «ключ → скважина», мишень со стрелой
/// и стопка-пластины. Геометрия строится один раз и кэшируется; каждая фигура
/// ≤ <see cref="MaxDots"/> точек.
/// Цвета подбираются на слое рендера через <see cref="GetPalette(VoiceToolVisualKind, bool, Span{float})"/>
/// — по 3 тона (R,G,B) на фигуру для тёмного и светлого фона.
/// </summary>
internal static class VoiceToolShapes
{
    /// <summary>Жёсткий потолок точек одной фигуры (буфер рендера считает на него).</summary>
    public const int MaxDots = 3600;

    // Общая ось орбиты глобуса (нормализована ~(0.423,0.866,0.259)).
    internal const float OrbitAx = 0.423f;
    internal const float OrbitAy = 0.866f;
    internal const float OrbitAz = 0.259f;

    private static readonly VoiceToolShape?[] _cache = new VoiceToolShape?[13];

    /// <summary>Фигура по виду (строится лениво, потом кэш навсегда).</summary>
    public static VoiceToolShape Get(VoiceToolVisualKind kind)
    {
        int idx = (int)kind;
        if (idx <= 0 || idx > 12) idx = (int)VoiceToolVisualKind.Hourglass;
        return _cache[idx] ??= Build(kind);
    }

    /// <summary>
    /// Радиан/с скорость самоспина фигуры (интегрируется контролом).
    /// </summary>
    public static float SpinSpeed(VoiceToolVisualKind kind) => kind switch
    {
        VoiceToolVisualKind.Hourglass => 0.34f,
        VoiceToolVisualKind.Globe => 0.52f,
        VoiceToolVisualKind.Brain => 0.30f,
        VoiceToolVisualKind.Document => 0.10f,
        VoiceToolVisualKind.Gears => 0.26f,
        VoiceToolVisualKind.PaperPlane => 0.38f,
        VoiceToolVisualKind.Heart => 0.22f,
        VoiceToolVisualKind.Terminal => 0.08f,
        VoiceToolVisualKind.Clock => 0.20f,
        VoiceToolVisualKind.KeyLock => 0.30f,
        VoiceToolVisualKind.Target => 0.24f,
        VoiceToolVisualKind.Layers => 0.26f,
        _ => 0.30f,
    };

    /// <summary>Нужен ли отсев задних точек (у объёмных фигур — да, у плоских — нет).</summary>
    public static bool CullBack(VoiceToolVisualKind kind) => kind switch
    {
        VoiceToolVisualKind.Hourglass or VoiceToolVisualKind.Globe
            or VoiceToolVisualKind.Brain or VoiceToolVisualKind.Heart => true,
        _ => false,
    };

    /// <summary>
    /// Палитра фигуры: 3 тона × RGB (9 значений) под тёмный или светлый фон.
    /// Тон 0 — основная масса точек, тон 1 — вторичные элементы, тон 2 — акцент.
    /// Светлый вариант углублен, чтобы читаться на белом фоне.
    /// </summary>
    public static void GetPalette(VoiceToolVisualKind kind, bool darkBackdrop, Span<float> dst)
    {
        float r0, g0, b0, r1, g1, b1, r2, g2, b2;
        switch (kind)
        {
            case VoiceToolVisualKind.Globe:
                if (darkBackdrop)
                {
                    r0 = 40; g0 = 168; b0 = 255;   // океан-лазурь
                    r1 = 70; g1 = 230; b1 = 214;   // меридианы-бирюза
                    r2 = 190; g2 = 250; b2 = 255;  // узлы и спутник
                }
                else
                {
                    r0 = 8; g0 = 88; b0 = 176;
                    r1 = 6; g1 = 122; b1 = 132;
                    r2 = 10; g2 = 170; b2 = 206;
                }
                break;
            case VoiceToolVisualKind.Brain:
                if (darkBackdrop)
                {
                    r0 = 150; g0 = 108; b0 = 255;  // неоново-фиолетовый
                    r1 = 96; g1 = 88; b1 = 224;    // индиго мозжечок
                    r2 = 255; g2 = 150; b2 = 252;  // синапсы-вспышки
                }
                else
                {
                    r0 = 96; g0 = 48; b0 = 188;
                    r1 = 62; g1 = 44; b1 = 150;
                    r2 = 184; g2 = 40; b2 = 170;
                }
                break;
            case VoiceToolVisualKind.Document:
                if (darkBackdrop)
                {
                    r0 = 120; g0 = 235; b0 = 188;  // мятный текст
                    r1 = 40; g1 = 168; b1 = 138;   // рамка страницы
                    r2 = 225; g2 = 255; b2 = 240;  // сканирующий луч
                }
                else
                {
                    r0 = 14; g0 = 128; b0 = 92;
                    r1 = 8; g1 = 96; b1 = 74;
                    r2 = 12; g2 = 178; b2 = 120;
                }
                break;
            case VoiceToolVisualKind.Gears:
                if (darkBackdrop)
                {
                    r0 = 255; g0 = 158; b0 = 74;   // медь большой шестерни
                    r1 = 198; g1 = 204; b1 = 218;  // сталь малой
                    r2 = 255; g2 = 214; b2 = 140;  // искра на зубьях
                }
                else
                {
                    r0 = 178; g0 = 88; b0 = 16;
                    r1 = 96; g1 = 104; b1 = 118;
                    r2 = 208; g2 = 126; b2 = 30;
                }
                break;
            case VoiceToolVisualKind.PaperPlane:
                if (darkBackdrop)
                {
                    r0 = 138; g0 = 198; b0 = 255;  // небесно-синий корпус
                    r1 = 220; g1 = 240; b1 = 255;  // кромки крыльев
                    r2 = 96; g2 = 150; b2 = 255;   // воздушный след
                }
                else
                {
                    r0 = 30; g0 = 96; b0 = 190;
                    r1 = 60; g1 = 120; b1 = 200;
                    r2 = 24; g2 = 70; b2 = 150;
                }
                break;
            case VoiceToolVisualKind.Heart:
                if (darkBackdrop)
                {
                    r0 = 255; g0 = 112; b0 = 152;  // кораллово-розовое
                    r1 = 214; g1 = 58; b1 = 104;   // глубокий край
                    r2 = 255; g2 = 200; b2 = 216;  // жилки-блики
                }
                else
                {
                    r0 = 200; g0 = 44; b0 = 92;
                    r1 = 148; g1 = 22; b1 = 64;
                    r2 = 232; g2 = 84; b2 = 132;
                }
                break;
            case VoiceToolVisualKind.Terminal:
                if (darkBackdrop)
                {
                    r0 = 74; g0 = 226; b0 = 138;   // фосфорно-зелёный текст
                    r1 = 34; g1 = 132; b1 = 88;    // тёмный корпус панели
                    r2 = 196; g2 = 255; b2 = 220;  // курсор и свежая строка
                }
                else
                {
                    r0 = 8; g0 = 118; b0 = 62;
                    r1 = 14; g1 = 78; b1 = 48;
                    r2 = 10; g2 = 156; b2 = 88;
                }
                break;
            case VoiceToolVisualKind.Clock:
                if (darkBackdrop)
                {
                    r0 = 198; g0 = 214; b0 = 238;  // серебряный циферблат
                    r1 = 110; g1 = 150; b1 = 222;  // колокольчики и подставка
                    r2 = 255; g2 = 214; b2 = 96;   // стрелки и метки
                }
                else
                {
                    r0 = 62; g0 = 80; b0 = 112;
                    r1 = 44; g1 = 68; b1 = 130;
                    r2 = 178; g2 = 122; b2 = 18;
                }
                break;
            case VoiceToolVisualKind.KeyLock:
                if (darkBackdrop)
                {
                    r0 = 255; g0 = 198; b0 = 92;   // латунный ключ
                    r1 = 148; g1 = 174; b1 = 210;  // стальная скважина
                    r2 = 255; g2 = 240; b2 = 190;  // искры вокруг входа
                }
                else
                {
                    r0 = 178; g0 = 118; b0 = 16;
                    r1 = 66; g1 = 88; b1 = 122;
                    r2 = 208; g2 = 148; b2 = 34;
                }
                break;
            case VoiceToolVisualKind.Target:
                if (darkBackdrop)
                {
                    r0 = 255; g0 = 128; b0 = 120;  // коралловые кольца
                    r1 = 120; g1 = 178; b1 = 255;  // холодные разделители
                    r2 = 255; g2 = 226; b2 = 120;  // яблочко и стрела
                }
                else
                {
                    r0 = 190; g0 = 48; b0 = 54;
                    r1 = 30; g1 = 96; b1 = 170;
                    r2 = 196; g2 = 140; b2 = 20;
                }
                break;
            case VoiceToolVisualKind.Layers:
                if (darkBackdrop)
                {
                    r0 = 128; g0 = 188; b0 = 255;  // верхняя пластина
                    r1 = 108; g1 = 128; b1 = 235;  // средняя/нижняя
                    r2 = 205; g2 = 226; b2 = 255;  // кромки и пыль
                }
                else
                {
                    r0 = 26; g0 = 92; b0 = 178;
                    r1 = 40; g1 = 56; b1 = 150;
                    r2 = 70; g2 = 120; b2 = 210;
                }
                break;
            default: // Hourglass и любой неизвестный вид — янтарь + холодное стекло.
                if (darkBackdrop)
                {
                    r0 = 168; g0 = 216; b0 = 255;  // стеклянные колбы
                    r1 = 255; g1 = 186; b1 = 84;   // золотой песок
                    r2 = 255; g2 = 236; b2 = 190;  // струйка/искра песка
                }
                else
                {
                    r0 = 64; g0 = 122; b0 = 168;   // стекло углублено
                    r1 = 196; g1 = 128; b1 = 20;   // янтарь на белом: тёмно-медовый
                    r2 = 226; g2 = 160; b2 = 46;
                }
                break;
        }


        dst[0] = r0; dst[1] = g0; dst[2] = b0;
        dst[3] = r1; dst[4] = g1; dst[5] = b1;
        dst[6] = r2; dst[7] = g2; dst[8] = b2;
    }

    // =====================================================================
    //  Построение фигур
    // =====================================================================

    private static VoiceToolShape Build(VoiceToolVisualKind kind) => kind switch
    {
        VoiceToolVisualKind.Globe => BuildGlobe(),
        VoiceToolVisualKind.Brain => BuildBrain(),
        VoiceToolVisualKind.Document => BuildDocument(),
        VoiceToolVisualKind.Gears => BuildGears(),
        VoiceToolVisualKind.PaperPlane => BuildPaperPlane(),
        VoiceToolVisualKind.Heart => BuildHeart(),
        VoiceToolVisualKind.Terminal => BuildTerminal(),
        VoiceToolVisualKind.Clock => BuildClock(),
        VoiceToolVisualKind.KeyLock => BuildKeyLock(),
        VoiceToolVisualKind.Target => BuildTarget(),
        VoiceToolVisualKind.Layers => BuildLayers(),
        _ => BuildHourglass(),
    };

    /// <summary>Накопитель точек фигуры (однократный билд — аллокации допустимы).</summary>
    private sealed class Acc
    {
        public readonly List<float> X = new(MaxDots), Y = new(MaxDots), Z = new(MaxDots);
        public readonly List<float> Nx = new(MaxDots), Ny = new(MaxDots), Nz = new(MaxDots);
        public readonly List<float> X2 = new(MaxDots), Y2 = new(MaxDots), Z2 = new(MaxDots);
        public readonly List<float> Phase = new(MaxDots), Aux = new(MaxDots), Fade = new(MaxDots), Size = new(MaxDots);
        public readonly List<byte> Tone = new(MaxDots);
        public readonly List<ShapeAnim> Anim = new(MaxDots);

        public void Add(float x, float y, float z, float nx, float ny, float nz,
            byte tone, ShapeAnim anim = ShapeAnim.Static, float phase = 0f, float aux = 0f,
            float fade = 1f, float size = 1f, float x2 = 0f, float y2 = 0f, float z2 = 0f)
        {
            X.Add(x); Y.Add(y); Z.Add(z);
            Nx.Add(nx); Ny.Add(ny); Nz.Add(nz);
            X2.Add(x2); Y2.Add(y2); Z2.Add(z2);
            Phase.Add(phase); Aux.Add(aux); Fade.Add(fade); Size.Add(size);
            Tone.Add(tone); Anim.Add(anim);
        }

        public VoiceToolShape Seal() => new()
        {
            Count = X.Count,
            X = X.ToArray(), Y = Y.ToArray(), Z = Z.ToArray(),
            Nx = Nx.ToArray(), Ny = Ny.ToArray(), Nz = Nz.ToArray(),
            X2 = X2.ToArray(), Y2 = Y2.ToArray(), Z2 = Z2.ToArray(),
            Phase = Phase.ToArray(), Aux = Aux.ToArray(), Fade = Fade.ToArray(), Size = Size.ToArray(),
            Tone = Tone.ToArray(), Anim = Anim.ToArray(),
        };
    }

    private static float Frac(float v) => v - MathF.Floor(v);

    /// <summary>Детерминированный псевдослучайный 0..1 (никакого System.Random — воспроизводимость кадров).</summary>
    private static float Hash(int i, int k = 0) => Frac(MathF.Abs(MathF.Sin(i * 127.1f + k * 311.7f) * 43758.5453f));

    /// <summary>Равномерная точка i из n на единичной сфере (Fibonacci).</summary>
    private static void Fib(int i, int n, out float x, out float y, out float z)
    {
        float y0 = 1f - (2f * i + 1f) / n;
        float r = MathF.Sqrt(MathF.Max(0f, 1f - y0 * y0));
        float th = i * 2.3999632f; // золотой угол
        x = MathF.Cos(th) * r; y = y0; z = MathF.Sin(th) * r;
    }

    /// <summary>Нормализованный трёхмерный вектор.</summary>
    private static void Norm(ref float x, ref float y, ref float z)
    {
        float l = MathF.Sqrt(x * x + y * y + z * z);
        if (l < 1e-5f) { x = 0; y = 0; z = 1; return; }
        x /= l; y /= l; z /= l;
    }

    // ---- 1. Песочные часы: две колбы, рама, верхний конус песка, текущая струйка, нижняя горка ----

    private static VoiceToolShape BuildHourglass()
    {
        var a = new Acc();
        const float topY = -0.62f;   // верхняя крышка (мир +Y вниз!)
        const float botY = 0.62f;
        const float neckY = 0.0f;
        const float neckR = 0.075f;
        const float bulbR = 0.42f;
        const float frameR = 0.50f;

        // Рама: 4 стойки + две крышки-кольца и редкий заполнитель дисков.
        for (int p = 0; p < 4; p++)
        {
            float ang = MathF.PI * 0.25f + p * MathF.PI * 0.5f;
            float px = MathF.Cos(ang) * frameR * 0.72f;
            float pz = MathF.Sin(ang) * frameR * 0.72f;
            for (int k = 0; k < 30; k++)
            {
                float yy = topY + (botY - topY) * k / 29f;
                a.Add(px, yy, pz, MathF.Cos(ang), 0f, MathF.Sin(ang), 2, size: 1.1f);
            }
        }
        for (int cap = 0; cap < 2; cap++)
        {
            float cy = cap == 0 ? topY : botY;
            for (int k = 0; k < 150; k++) // внешнее кольцо крышки
            {
                float th = k * (MathF.PI * 2f) / 150f;
                a.Add(MathF.Cos(th) * 0.56f, cy, MathF.Sin(th) * 0.56f,
                    MathF.Cos(th) * 0.4f, cap == 0 ? -0.9f : 0.9f, MathF.Sin(th) * 0.4f, 2);
            }
            for (int k = 0; k < 70; k++) // редкая «сплошность» крышки — спираль
            {
                float u = (k + 0.5f) / 70f;
                float rr = 0.52f * MathF.Sqrt(u);
                float th = k * 2.3999632f;
                a.Add(MathF.Cos(th) * rr, cy, MathF.Sin(th) * rr,
                    0f, cap == 0 ? -1f : 1f, 0f, 2, fade: 0.75f);
            }
        }

        // Колбы: поясами от крышки к горлышку (профиль — четверть эллипса).
        for (int half = 0; half < 2; half++)
        {
            float yOuter = half == 0 ? topY + 0.05f : botY - 0.05f;
            const int rings = 13;
            for (int ri = 0; ri < rings; ri++)
            {
                float u = ri / (float)(rings - 1);            // 0 у крышки → 1 у горлышка
                float yy = yOuter + (neckY + (half == 0 ? -0.03f : 0.03f) - yOuter) * u;
                float rr = neckR + (bulbR - neckR) * MathF.Sqrt(MathF.Max(0f, 1f - u * u));
                int seg = 34;
                for (int s = 0; s < seg; s++)
                {
                    float th = s * (MathF.PI * 2f) / seg + ri * 0.13f;
                    a.Add(MathF.Cos(th) * rr, yy, MathF.Sin(th) * rr,
                        MathF.Cos(th), 0.15f * (half == 0 ? 1f : -1f), MathF.Sin(th), 0, fade: 0.62f);
                }
            }
        }
        // Горлышко — узкое кольцо.
        for (int k = 0; k < 48; k++)
        {
            float th = k * (MathF.PI * 2f) / 48f;
            a.Add(MathF.Cos(th) * neckR, neckY + (k % 2 == 0 ? -0.015f : 0.015f), MathF.Sin(th) * neckR,
                MathF.Cos(th), 0f, MathF.Sin(th), 0, fade: 0.8f);
        }

        // Верхний конус песка: остриём в горлышко, широкая поверхность выше.
        for (int layer = 0; layer < 8; layer++)
        {
            float yy = -0.045f - layer * 0.016f;
            float rr = neckR + (0.30f - neckR) * (layer / 7f);
            int seg = 14 + layer * 4;
            for (int s = 0; s < seg; s++)
            {
                float th = s * (MathF.PI * 2f) / seg + layer * 0.7f;
                a.Add(MathF.Cos(th) * rr, yy, MathF.Sin(th) * rr,
                    MathF.Cos(th) * 0.5f, -0.85f, MathF.Sin(th) * 0.5f, 1);
            }
        }
        for (int k = 0; k < 110; k++) // плоская поверхность верхнего песка
        {
            float u = (k + 0.5f) / 110f;
            float rr = 0.30f * MathF.Sqrt(u);
            float th = k * 2.3999632f;
            a.Add(MathF.Cos(th) * rr, -0.172f + Hash(k, 1) * 0.01f, MathF.Sin(th) * rr,
                0f, -1f, 0f, 1, ShapeAnim.Pulse, Hash(k, 2), 1.2f, 0.9f);
        }

        // Струйка падающего песка: точки стекают из горлышка к горке (Flow P→P2).
        for (int k = 0; k < 110; k++)
        {
            float jx = (Hash(k, 3) - 0.5f) * 0.022f;
            float jz = (Hash(k, 4) - 0.5f) * 0.022f;
            a.Add(jx, -0.03f, jz, 0f, 0f, 1f, 2,
                ShapeAnim.Flow, Hash(k, 5), 1.55f + Hash(k, 6) * 0.8f, 1f, 0.85f,
                jx * 2.4f, 0.46f + Hash(k, 7) * 0.05f, jz * 2.4f);
        }

        // Нижняя горка: конус основание→остриё вверх.
        for (int layer = 0; layer < 11; layer++)
        {
            float u = layer / 10f;
            float yy = 0.57f - u * 0.27f;
            float rr = 0.34f * (1f - u * 0.92f);
            int seg = Math.Max(8, (int)(26 * (1f - u) + 6));
            for (int s = 0; s < seg; s++)
            {
                float th = s * (MathF.PI * 2f) / seg + layer * 0.5f;
                a.Add(MathF.Cos(th) * rr * (0.96f + Hash(s, layer) * 0.08f), yy, MathF.Sin(th) * rr,
                    MathF.Cos(th) * 0.55f, 0.8f, MathF.Sin(th) * 0.55f, 1,
                    ShapeAnim.Pulse, Hash(s, layer + 40), 0.8f, 0.95f);
            }
        }
        a.Add(0f, 0.30f, 0f, 0f, 1f, 0f, 2, size: 1.3f); // остриё горки

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"hourglass {sh.Count} > {MaxDots}");
        return sh;
    }

    // ---- 2. Глобус: параллели, меридианы, пульсирующие узлы, кольцо-орбита со спутником ----

    private static VoiceToolShape BuildGlobe()
    {
        var a = new Acc();
        const float R = 0.58f;

        // Параллели.
        for (int li = -4; li <= 4; li++)
        {
            float lat = li * (MathF.PI / 10.5f);
            float yy = MathF.Sin(lat) * R;
            float rr = MathF.Cos(lat) * R;
            int seg = li == 0 ? 72 : 54;
            for (int s = 0; s < seg; s++)
            {
                float th = s * (MathF.PI * 2f) / seg;
                float x = MathF.Cos(th) * rr, z = MathF.Sin(th) * rr;
                a.Add(x, yy, z, x / R, yy / R, z / R, (byte)(li == 0 ? 1 : 0), fade: li == 0 ? 0.9f : 0.7f);
            }
        }
        // Меридианы.
        for (int mi = 0; mi < 12; mi++)
        {
            float lon = mi * MathF.PI / 6f;
            for (int s = 0; s < 56; s++)
            {
                float phi = -MathF.PI * 0.5f + s * MathF.PI / 55f;
                float x = MathF.Cos(phi) * MathF.Cos(lon) * R;
                float y = MathF.Sin(phi) * R;
                float z = MathF.Cos(phi) * MathF.Sin(lon) * R;
                a.Add(x, y, z, x / R, y / R, z / R, 0, fade: 0.7f);
            }
        }
        // Пульсирующие узлы-города.
        for (int k = 0; k < 140; k++)
        {
            Fib(k * 7 + 3, 140 * 7 + 13, out float x, out float y, out float z);
            a.Add(x * R * 1.01f, y * R * 1.01f, z * R * 1.01f, x, y, z, 2,
                ShapeAnim.Pulse, Hash(k, 10), 1.6f + Hash(k, 11) * 2.6f, 0.85f, 1.15f);
        }
        // Плёночный шиммер «данных» — редкие тихие точки океанов.
        for (int k = 0; k < 210; k++)
        {
            Fib(k * 11 + 5, 210 * 11 + 17, out float x, out float y, out float z);
            a.Add(x * R * 1.005f, y * R * 1.005f, z * R * 1.005f, x, y, z, 0,
                ShapeAnim.Pulse, Hash(k, 12), 0.5f + Hash(k, 13) * 0.9f, 0.38f, 0.8f);
        }
        // Кольцо орбиты вокруг оси (OrbitAx,Ay,Az) + три спутника.
        float e1x = 0f, e1y = OrbitAz, e1z = -OrbitAy;
        Norm(ref e1x, ref e1y, ref e1z);
        float e2x = OrbitAy * e1z - OrbitAz * e1y;
        float e2y = OrbitAz * e1x - OrbitAx * e1z;
        float e2z = OrbitAx * e1y - OrbitAy * e1x;
        const float orbR = 0.86f;
        for (int k = 0; k < 46; k++)
        {
            float u = k / 46f * MathF.PI * 2f;
            float x = (e1x * MathF.Cos(u) + e2x * MathF.Sin(u)) * orbR;
            float y = (e1y * MathF.Cos(u) + e2y * MathF.Sin(u)) * orbR;
            float z = (e1z * MathF.Cos(u) + e2z * MathF.Sin(u)) * orbR;
            a.Add(x, y, z, x, y, z, 2, ShapeAnim.Orbit, 0f, 0.55f, 0.5f, 0.7f);
        }
        for (int sat = 0; sat < 3; sat++)
        {
            float u0 = sat * MathF.PI * 2f / 3f + 0.6f;
            float cx = (e1x * MathF.Cos(u0) + e2x * MathF.Sin(u0)) * orbR;
            float cy = (e1y * MathF.Cos(u0) + e2y * MathF.Sin(u0)) * orbR;
            float cz = (e1z * MathF.Cos(u0) + e2z * MathF.Sin(u0)) * orbR;
            a.Add(cx, cy, cz, cx, cy, cz, 2, ShapeAnim.Orbit, u0, 1.7f, 1f, 1.7f);
            for (int h = 0; h < 8; h++) // ореол спутника
            {
                float ju = u0 + (Hash(h, sat) - 0.5f) * 0.16f;
                float jr = orbR * (0.96f + Hash(h, sat + 9) * 0.08f);
                float hx = (e1x * MathF.Cos(ju) + e2x * MathF.Sin(ju)) * jr;
                float hy = (e1y * MathF.Cos(ju) + e2y * MathF.Sin(ju)) * jr;
                float hz = (e1z * MathF.Cos(ju) + e2z * MathF.Sin(ju)) * jr;
                a.Add(hx + (Hash(h, sat + 20) - 0.5f) * 0.03f,
                      hy + (Hash(h, sat + 30) - 0.5f) * 0.03f,
                      hz + (Hash(h, sat + 40) - 0.5f) * 0.03f,
                      hx, hy, hz, 2, ShapeAnim.Orbit, u0, 1.7f, 0.55f, 0.75f);
            }
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"globe {sh.Count}");
        return sh;
    }

    // ---- 3. Мозг: два полушария с извилинами, мозжечок, ствол, искры-синапсы ----

    private static VoiceToolShape BuildBrain()
    {
        var a = new Acc();
        // Полушария: сплюснутые эллипсоиды с гирическим рельефом.
        for (int side = 0; side < 2; side++)
        {
            float sgn = side == 0 ? -1f : 1f;
            float cx = sgn * 0.235f;
            const float rx = 0.34f, ry = 0.40f, rz = 0.46f;
            const int n = 640;
            for (int k = 0; k < n; k++)
            {
                Fib(k, n, out float dx, out float dy, out float dz);
                float lx = dx * rx, ly = dy * ry, lz = dz * rz;
                // Извилины: детерминированные складки по поверхности.
                float fold = 0.055f * MathF.Sin(lx * 16f + ly * 6f)
                           + 0.045f * MathF.Sin(ly * 14f - lz * 9f + sgn)
                           + 0.04f * MathF.Sin(lz * 13f + lx * 5f);
                float scale = 1f + fold;
                float px = cx + lx * scale, py = -0.08f + ly * scale, pz = lz * scale;
                // Межполушарная щель: отбрасываем точки, вжатые в середину.
                if (MathF.Abs(px) < 0.035f && py < 0.28f) continue;
                float nx = dx / rx, ny = dy / ry, nz = dz / rz;
                Norm(ref nx, ref ny, ref nz);
                a.Add(px, py, pz, nx, ny, nz, 0);
            }
        }
        // Мозжечок — компактный шарик снизу-сзади.
        for (int k = 0; k < 150; k++)
        {
            Fib(k, 150, out float dx, out float dy, out float dz);
            float r = 0.19f * (1f + 0.05f * MathF.Sin(k * 1.7f));
            a.Add(dx * r, 0.30f + dy * r * 0.8f, -0.30f + dz * r, dx, dy, dz, 1);
        }
        // Ствол.
        for (int k = 0; k < 60; k++)
        {
            Fib(k, 60, out float dx, out float dy, out float dz);
            a.Add(dx * 0.10f, 0.44f + dy * 0.12f, -0.06f + dz * 0.10f, dx, dy, dz, 1, fade: 0.8f);
        }
        // Бегущие искры-синапсы: дуга между полушариями + вспышка.
        for (int k = 0; k < 48; k++)
        {
            float sx = -0.34f + Hash(k, 1) * 0.2f;
            float sy = -0.30f + Hash(k, 2) * 0.5f;
            float sz = -0.28f + Hash(k, 3) * 0.56f;
            a.Add(sx, sy, sz, 0f, 0f, 1f, 2,
                ShapeAnim.Spark, Hash(k, 4), 0.45f + Hash(k, 5) * 0.85f, 1f, 1.5f,
                -sx + Hash(k, 6) * 0.2f, sy + (Hash(k, 7) - 0.5f) * 0.15f, sz + (Hash(k, 8) - 0.5f) * 0.3f);
        }
        // Тихие синапсы-мерцания на коре.
        for (int k = 0; k < 150; k++)
        {
            Fib(k * 5 + 1, 150 * 5 + 7, out float dx, out float dy, out float dz);
            float sgn = dx < 0 ? -1f : 1f;
            a.Add(sgn * 0.235f + dx * 0.30f, -0.08f + dy * 0.36f, dz * 0.42f, dx, dy, dz, 2,
                ShapeAnim.Pulse, Hash(k, 15), 2.2f + Hash(k, 16) * 3.4f, 0.6f, 0.95f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"brain {sh.Count}");
        return sh;
    }

    // ---- 4. Документ: страница со строками текста, рамкой и бегущим лучом сканера ----

    private static VoiceToolShape BuildDocument()
    {
        var a = new Acc();
        const float hw = 0.40f;   // полуширина страницы
        const float hh = 0.55f;   // полувысота
        const float curve = 0.10f; // лёгкий изгиб листа

        float PageZ(float x) => curve * (x * x) / (hw * hw) - curve;

        // Рамка страницы (периметр).
        const int per = 88;
        for (int k = 0; k < per; k++)
        {
            float u = k / (float)per * 4f;
            float x, y;
            int side = (int)u;
            float f = u - side;
            switch (side)
            {
                case 0: x = -hw + f * 2 * hw; y = -hh; break;
                case 1: x = hw; y = -hh + f * 2 * hh; break;
                case 2: x = hw - f * 2 * hw; y = hh; break;
                default: x = -hw; y = hh - f * 2 * hh; break;
            }
            a.Add(x, y, PageZ(x) + 0.004f, 0f, 0f, 1f, 1, size: 1.1f);
        }
        // Полотно страницы — очень тихая сетка-подложка.
        for (int gy = 0; gy < 16; gy++)
        for (int gx = 0; gx < 14; gx++)
        {
            float x = -hw * 0.92f + gx * (hw * 1.84f / 13f);
            float y = -hh * 0.90f + gy * (hh * 1.80f / 15f);
            a.Add(x + (Hash(gx, gy) - 0.5f) * 0.02f, y, PageZ(x), 0f, 0f, 1f, 0, fade: 0.16f, size: 0.7f);
        }
        // Строки «текста» с рваным правым краем; первая строка — заголовок.
        for (int row = 0; row < 12; row++)
        {
            float y = -hh * 0.72f + row * (hh * 1.30f / 11f);
            bool title = row == 0;
            float w = title ? 0.55f : 0.86f * (0.55f + 0.45f * Hash(row, 3));
            float x0 = -hw * (title ? 0.42f : 0.78f);
            float x1 = x0 + w;
            int seg = (int)((x1 - x0) / 0.026f);
            for (int s = 0; s <= seg; s++)
            {
                float x = x0 + s * (x1 - x0) / seg;
                a.Add(x, y + (Hash(s, row) - 0.5f) * 0.008f, PageZ(x) + 0.002f, 0f, 0f, 1f,
                    (byte)(title ? 2 : 0), fade: title ? 0.95f : 0.72f, size: title ? 1.1f : 0.9f);
            }
        }
        // Загнутый уголок справа внизу.
        for (int k = 0; k < 26; k++)
        {
            float u = k / 25f;
            a.Add(hw - u * 0.12f, hh - 0.001f - u * 0.10f, PageZ(hw - u * 0.12f) + u * 0.05f,
                0.3f, 0.7f, 0.6f, 1, size: 0.9f);
        }
        // Сканирующий луч: яркая строка, бегущая вверх-вниз (PingPong).
        for (int k = 0; k < 30; k++)
        {
            float x = -hw * 0.86f + k * (hw * 1.72f / 29f);
            a.Add(x, -hh * 0.80f, PageZ(x) + 0.01f, 0f, 0f, 1f, 2,
                ShapeAnim.PingPong, 0f, 0.30f, 1f, 1.7f,
                x, hh * 0.82f, PageZ(x) + 0.01f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"document {sh.Count}");
        return sh;
    }

    // ---- 5. Шестерёнки: две сцепленные, вращаются в противофазе ----

    private static VoiceToolShape BuildGears()
    {
        var a = new Acc();

        void Gear(float cx, float cy, float cz, float r, int teeth, ShapeAnim dir, float speed, float phase0, byte tone)
        {
            // Два слоя по толщине (объём) + обод между зубьями + зубья-трапеции + ступица.
            for (int layer = 0; layer < 2; layer++)
            {
                float z = cz + (layer == 0 ? -0.045f : 0.045f);
                int ringSeg = (int)(r * 190);
                for (int s = 0; s < ringSeg; s++) // обод
                {
                    float th = s * (MathF.PI * 2f) / ringSeg;
                    a.Add(cx + MathF.Cos(th) * r * 0.80f, cy + MathF.Sin(th) * r * 0.80f, z,
                        MathF.Cos(th) * 0.7f, MathF.Sin(th) * 0.7f, 0.4f, tone,
                        dir, phase0, speed, 1f, 1f, cx, cy, 0f);
                }
                for (int s = 0; s < teeth; s++) // зубья: фланки + плоская вершина
                {
                    float th0 = s * (MathF.PI * 2f) / teeth + phase0;
                    for (int q = -2; q <= 2; q++)
                    {
                        float th = th0 + q * (MathF.PI / teeth) * 0.42f;
                        float rr = r * (MathF.Abs(q) == 2 ? 0.86f : 1.0f);
                        a.Add(cx + MathF.Cos(th) * rr, cy + MathF.Sin(th) * rr, z,
                            MathF.Cos(th), MathF.Sin(th), 0.3f, (byte)(MathF.Abs(q) <= 1 ? 2 : tone),
                            dir, phase0, speed, 1f, 1f, cx, cy, 0f);
                    }
                }
                int hubSeg = (int)(r * 60) + 8;
                for (int s = 0; s < hubSeg; s++) // ступица + спицы
                {
                    float th = s * (MathF.PI * 2f) / hubSeg;
                    a.Add(cx + MathF.Cos(th) * r * 0.22f, cy + MathF.Sin(th) * r * 0.22f, z,
                        MathF.Cos(th), MathF.Sin(th), 0.5f, tone, dir, phase0, speed, 1f, 0.9f, cx, cy, 0f);
                }
                for (int sp = 0; sp < teeth / 3; sp++) // спицы к ободу
                {
                    float th = sp * (MathF.PI * 2f) / (teeth / 3f) + phase0 + 0.3f;
                    for (int s = 1; s <= 5; s++)
                    {
                        float rr = r * (0.25f + 0.52f * s / 5f);
                        a.Add(cx + MathF.Cos(th) * rr, cy + MathF.Sin(th) * rr, z,
                            0f, 0f, 1f, tone, dir, phase0, speed, 0.85f, 0.8f, cx, cy, 0f);
                    }
                }
            }
            // Боковые кромки зубьев — связывают слои.
            for (int s = 0; s < teeth; s++)
            {
                float th0 = s * (MathF.PI * 2f) / teeth + phase0;
                for (int q = -1; q <= 1; q += 2)
                {
                    float th = th0 + q * (MathF.PI / teeth) * 0.42f;
                    for (int zi = 0; zi < 3; zi++)
                    {
                        float z = cz - 0.045f + zi * 0.045f;
                        a.Add(cx + MathF.Cos(th) * r * 0.97f, cy + MathF.Sin(th) * r * 0.97f, z,
                            MathF.Cos(th), MathF.Sin(th), 0f, tone, dir, phase0, speed, 0.9f, 0.8f, cx, cy, 0f);
                    }
                }
            }
        }

        Gear(-0.28f, 0.09f, 0f, 0.34f, 12, ShapeAnim.SpinCW, 0.85f, 0f, 0);
        Gear(0.30f, -0.115f, 0.03f, 0.25f, 9, ShapeAnim.SpinCCW, 0.85f * (0.34f / 0.25f), MathF.PI / 9f, 1);

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"gears {sh.Count}");
        return sh;
    }

    // ---- 6. Бумажный самолётик: два крыла-стрелы, киль и воздушный след ----

    private static VoiceToolShape BuildPaperPlane()
    {
        var a = new Acc();
        // Опорные точки дарт-плана (нос в +X, хвост сзади).
        float nx = 0.56f, ny = -0.02f, nz = 0f;            // нос
        float kx = -0.44f, ky = 0.10f, kz = 0f;            // низ киля
        float wl = -0.44f, wly = -0.30f, wlz = -0.34f;     // левый задний угол крыла
        float wr = -0.44f, wry = -0.30f, wrz = 0.34f;      // правый

        void Wing(float wx, float wy, float wz, int flip)
        {
            // Треугольник нос–задний угол–киль: заполняем сеткой u×v.
            const int rows = 14;
            for (int ri = 0; ri < rows; ri++)
            {
                float u = ri / (float)(rows - 1);           // 0 нос → 1 хвост
                float bx = nx + (kx - nx) * u;
                float by = ny + (ky - ny) * u;
                float bz = nz + (kz - nz) * u;
                float tx = nx + (wx - nx) * u;
                float ty = ny + (wy - ny) * u;
                float tz = nz + (wz - nz) * u;
                int seg = (int)(4 + 13 * u);
                for (int s = 0; s <= seg; s++)
                {
                    float v = s / (float)seg;
                    float x = bx + (tx - bx) * v;
                    float y = by + (ty - by) * v;
                    float z = bz + (tz - bz) * v;
                    bool edge = s == seg;
                    // Нормаль крыла ≈ вертикально-боковая.
                    a.Add(x, y, z, 0.15f * flip, -0.85f, 0.5f * flip,
                        (byte)(edge ? 1 : 0), fade: edge ? 0.95f : 0.7f, size: edge ? 1.05f : 0.85f);
                }
            }
        }
        Wing(wl, wly, wlz, -1);
        Wing(wr, wry, wrz, 1);
        // Киль — центральное ребро вниз.
        for (int k = 0; k < 40; k++)
        {
            float u = k / 39f;
            a.Add(nx + (kx - nx) * u, ny + (ky + 0.10f - ny) * u * 0.5f + u * 0.10f, 0f,
                0f, 0f, 1f, 1, fade: 0.9f, size: 0.95f);
        }
        // Воздушный след — затухающая пунктирная дуга за хвостом.
        for (int k = 0; k < 80; k++)
        {
            float u = k / 79f;
            float x = -0.46f - u * 0.62f;
            float y = -0.02f + MathF.Sin(u * 7f) * 0.10f * u - u * 0.06f;
            float z = MathF.Sin(u * 5.2f + 1.3f) * 0.13f * u;
            a.Add(x, y, z, 0f, 0f, 1f, 2,
                ShapeAnim.Pulse, Hash(k, 50), 1.1f + u, MathF.Max(0.08f, 0.85f - u * 0.8f), 0.9f - u * 0.4f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"plane {sh.Count}");
        return sh;
    }

    // ---- 7. Сердце: параметрическая 3D-оболочка + пульсирующие жилки ----

    private static VoiceToolShape BuildHeart()
    {
        var a = new Acc();
        // Классическая 2D-кривая сердца (верх — лопасти, низ — остриё; +Y вниз).
        float Hx(float th) => 16f * MathF.Pow(MathF.Sin(th), 3f) * (0.55f / 16f) * 1.75f;
        float Hy(float th) => (13f * MathF.Cos(th) - 5f * MathF.Cos(2f * th)
            - 2f * MathF.Cos(3f * th) - MathF.Cos(4f * th)) * (0.55f / 16f) * 1.75f;

        const int ringN = 34;
        const int layN = 19;
        for (int v = 0; v < layN; v++)
        {
            float vz = -1f + 2f * v / (layN - 1f);          // глубина слоя
            float w = MathF.Sqrt(MathF.Max(0f, 1f - vz * vz)) * 0.94f + 0.06f;
            for (int s = 0; s < ringN; s++)
            {
                float th = s * (MathF.PI * 2f) / ringN;
                float px = Hx(th) * w;
                float py = Hy(th) * w * 0.96f - 0.02f;
                float pz = vz * 0.36f * w;
                float nxv = px, nyv = py, nzv = pz * 1.9f;
                Norm(ref nxv, ref nyv, ref nzv);
                a.Add(px, py, pz, nxv, nyv, nzv, 0);
            }
        }
        // Второй проход — внутренняя мякоть для плотности силуэта.
        for (int k = 0; k < 260; k++)
        {
            float th = Hash(k, 60) * MathF.PI * 2f;
            float vz = (Hash(k, 61) * 2f - 1f) * 0.8f;
            float w = MathF.Sqrt(MathF.Max(0f, 1f - vz * vz)) * 0.94f + 0.06f;
            float shrink = 0.35f + Hash(k, 62) * 0.45f;
            a.Add(Hx(th) * w * shrink, Hy(th) * w * 0.96f * shrink - 0.02f, vz * 0.36f * w,
                0f, 0f, vz >= 0 ? 1f : -1f, 1, fade: 0.5f, size: 0.8f);
        }
        // Пульсирующие жилки-искры по контуру.
        for (int k = 0; k < 90; k++)
        {
            float th = Hash(k, 70) * MathF.PI * 2f;
            float vz = 0.35f + Hash(k, 71) * 0.6f;
            float w = MathF.Sqrt(MathF.Max(0f, 1f - vz * vz)) * 0.94f + 0.06f;
            a.Add(Hx(th) * w * 1.0f, Hy(th) * w * 0.96f - 0.02f, vz * 0.36f * w,
                0f, 0f, 1f, 2, ShapeAnim.Pulse, Hash(k, 72), 2.0f + Hash(k, 73) * 3.0f, 0.8f, 1.15f);
        }
        // Искры-блики.
        for (int k = 0; k < 26; k++)
        {
            float th = Hash(k, 80) * MathF.PI * 2f;
            a.Add(Hx(th) * 1.02f, Hy(th) * 0.98f - 0.02f, 0.20f + Hash(k, 81) * 0.16f,
                0f, 0f, 1f, 2, ShapeAnim.Pulse, Hash(k, 82), 3.0f + Hash(k, 83) * 3.0f, 0.9f, 1.5f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"heart {sh.Count}");
        return sh;
    }

    // ---- 8. Терминал: панель с бегущими вверх строками вывода и мигающим курсором ----

    private static VoiceToolShape BuildTerminal()
    {
        var a = new Acc();
        const float hw = 0.52f;   // полуширина окна терминала
        const float hh = 0.40f;   // полувысота
        const float tbY = -0.30f; // низ заголовка окна

        // Корпус панели: рамка + тихая заливка (матрица приглушённых точек).
        const int per = 96;
        for (int k = 0; k < per; k++)
        {
            float u = k / (float)per * 4f;
            float x, y;
            int side = (int)u;
            float f = u - side;
            switch (side)
            {
                case 0: x = -hw + f * 2 * hw; y = -hh; break;
                case 1: x = hw; y = -hh + f * 2 * hh; break;
                case 2: x = hw - f * 2 * hw; y = hh; break;
                default: x = -hw; y = hh - f * 2 * hh; break;
            }
            a.Add(x, y, 0.01f, 0f, 0f, 1f, 1, size: 1.05f);
        }
        for (int gy = 0; gy < 15; gy++)
        for (int gx = 0; gx < 19; gx++)
        {
            float x = -hw * 0.94f + gx * (hw * 1.88f / 18f);
            float y = -hh * 0.92f + gy * (hh * 1.84f / 14f);
            a.Add(x, y, -0.02f, 0f, 0f, 1f, 1, fade: 0.20f, size: 0.7f);
        }

        // Заголовок окна: линия + три кнопки слева (светофор).
        for (int s = 0; s < 42; s++)
        {
            float x = -hw + s * (2f * hw / 41f);
            a.Add(x, tbY, 0.012f, 0f, 0f, 1f, 1, fade: 0.85f);
        }
        for (int b = 0; b < 3; b++)
        {
            float bx = -hw * 0.88f + b * 0.085f;
            for (int k = 0; k < 10; k++)
            {
                float th = k * (MathF.PI * 2f) / 10f;
                a.Add(bx + MathF.Cos(th) * 0.020f, -hh + 0.05f + MathF.Sin(th) * 0.020f, 0.02f,
                    MathF.Cos(th) * 0.3f, 0f, 1f, 2, size: 0.85f);
            }
        }

        // Строки вывода: знакоместа движутся вверх (FlowPath по Y), гаснут у
        // краёв клипа. Рваный правый край и редкие «командные» строки с «>».
        const int rows = 9;
        const float clipTop = -0.24f, clipH = 0.60f;
        for (int row = 0; row < rows; row++)
        {
            bool cmd = row % 4 == 0;
            float w = (0.45f + 0.42f * Hash(row, 5)) * (cmd ? 0.72f : 1f);
            float x0 = -hw * 0.86f;
            float x1 = x0 + w;
            float phase = Hash(row, 9);
            float yStart = clipTop + clipH + (row % 3) * 0.06f;
            float yEnd = clipTop - 0.04f;
            if (cmd) // приглашение «>»
            {
                for (int s = 0; s < 6; s++)
                {
                    float u = s / 5f;
                    a.Add(x0 + u * 0.05f, yStart, 0.03f, 0f, 0f, 1f, 2,
                        ShapeAnim.FlowPath, phase, 0.075f, 1f, 0.8f,
                        x0 + u * 0.05f, yEnd, 0.03f);
                    a.Add(x0 + 0.018f + u * 0.05f, yStart - 0.028f, 0.03f, 0f, 0f, 1f, 2,
                        ShapeAnim.FlowPath, phase, 0.075f, 1f, 0.8f,
                        x0 + 0.018f + u * 0.05f, yEnd - 0.028f, 0.03f);
                }
            }
            int seg = Math.Max(6, (int)((x1 - x0) / 0.030f));
            for (int s = 0; s <= seg; s++)
            {
                // «Символы» — прямоугольные знакоместа 0.018×0.034 в мире.
                float x = x0 + s * (x1 - x0) / seg;
                a.Add(x, yStart + (s % 2 == 0 ? 0f : -0.030f), 0.03f, 0f, 0f, 1f, 0,
                    ShapeAnim.FlowPath, phase + s * 0.002f, 0.075f,
                    0.9f, 0.85f, x, yEnd + (s % 2 == 0 ? 0f : -0.030f), 0.03f);
            }
        }
        // Каретка: яркий блок-курсор, едет с самой нижней строкой.
        for (int k = 0; k < 10; k++)
        {
            float u = k / 9f;
            a.Add(hw * 0.18f + u * 0.028f, clipTop + clipH - 0.02f, 0.04f, 0f, 0f, 1f, 2,
                ShapeAnim.FlowPath, 0.05f, 0.075f, 1f, 1.25f,
                hw * 0.18f + u * 0.028f, clipTop - 0.06f, 0.04f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"terminal {sh.Count}");
        return sh;
    }

    // ---- 9. Часы: круглый циферблат, метки, стрелки-«время работы», звонок ----

    private static VoiceToolShape BuildClock()
    {
        var a = new Acc();
        const float R = 0.42f;

        // Циферблат: обод + концентрические редкие кольца полотна.
        for (int k = 0; k < 110; k++)
        {
            float th = k * (MathF.PI * 2f) / 110f;
            a.Add(MathF.Cos(th) * R, MathF.Sin(th) * R, 0.01f,
                MathF.Cos(th), MathF.Sin(th), 0.2f, 0, size: 1.05f);
        }
        for (int ring = 1; ring <= 2; ring++)
        {
            float rr = R * (ring == 1 ? 0.66f : 0.34f);
            int seg = ring == 1 ? 70 : 44;
            for (int s = 0; s < seg; s++)
            {
                float th = s * (MathF.PI * 2f) / seg;
                a.Add(MathF.Cos(th) * rr, MathF.Sin(th) * rr, -0.015f,
                    MathF.Cos(th) * 0.4f, MathF.Sin(th) * 0.4f, 0.6f, 0,
                    fade: ring == 1 ? 0.30f : 0.22f, size: 0.7f);
            }
        }
        // 12 меток: четверти крупнее и акцентнее.
        for (int h = 0; h < 12; h++)
        {
            float th = h * (MathF.PI / 6f);
            bool quarter = h % 3 == 0;
            float r0 = R * 0.80f, r1 = R * (quarter ? 0.96f : 0.90f);
            int seg = quarter ? 7 : 4;
            for (int s = 0; s <= seg; s++)
            {
                float u = s / (float)seg;
                float rr = r0 + (r1 - r0) * u;
                a.Add(MathF.Cos(th) * rr, MathF.Sin(th) * rr, 0.02f,
                    MathF.Cos(th), MathF.Sin(th), 0.3f, (byte)(quarter ? 2 : 0),
                    size: quarter ? 1.15f : 0.9f);
            }
        }
        // Стрелки: часовая (короткая, толстая) и минутная (длинная) — SpinCW
        // вокруг центра (0,0) с разной угловой скоростью; секундная — быстрый
        // тонкий луч с каплей на хвосте.
        void Hand(float len, float width, int dotsPerRow, float speed, byte tone, float tail)
        {
            int rows = (int)(len / 0.028f);
            for (int s = 0; s <= rows; s++)
            {
                float rr = -tail + (len + tail) * s / rows;
                for (int q = -dotsPerRow; q <= dotsPerRow; q++)
                {
                    float off = q * width;
                    a.Add(off, -rr, 0.035f, 0f, 0f, 1f, tone,
                        ShapeAnim.SpinCW, 0f, speed, 1f, q == 0 ? 1.0f : 0.8f, 0f, 0f, 0f);
                }
            }
        }
        Hand(0.24f, 0.012f, 1, 0.16f, 2, 0.045f);   // часовая
        Hand(0.36f, 0.009f, 1, 0.55f, 2, 0.055f);   // минутная
        Hand(0.40f, 0.0f, 0, 1.35f, 2, 0.10f);      // секундная
        for (int k = 0; k < 8; k++) // капля-противовес секундной
        {
            float th = k * (MathF.PI * 2f) / 8f;
            a.Add(MathF.Cos(th) * 0.030f, 0.115f + MathF.Sin(th) * 0.030f, 0.04f,
                0f, 0f, 1f, 2, ShapeAnim.SpinCW, 0f, 1.35f, 1f, 1.0f, 0f, 0f, 0f);
        }
        // Осевая гайка.
        for (int k = 0; k < 12; k++)
        {
            float th = k * (MathF.PI * 2f) / 12f;
            a.Add(MathF.Cos(th) * 0.026f, MathF.Sin(th) * 0.026f, 0.05f,
                MathF.Cos(th), MathF.Sin(th), 0.4f, 2, size: 1.1f);
        }
        // Колокольчики сверху (два купола) + ножки — отсылка к будильнику.
        for (int side = 0; side < 2; side++)
        {
            float sgn = side == 0 ? -1f : 1f;
            float bx = sgn * 0.20f, by = -0.44f;
            for (int k = 0; k < 34; k++)
            {
                float th = MathF.PI * (0.15f + 0.7f * k / 33f); // верхняя дуга
                a.Add(bx + MathF.Cos(th) * 0.11f * sgn, by - MathF.Sin(th) * 0.09f, 0f,
                    MathF.Cos(th) * sgn, -MathF.Sin(th), 0.3f, 1,
                    ShapeAnim.Pulse, Hash(k, side), 0.9f + Hash(k, side + 3), 0.85f);
            }
            // Ножка-подпора внизу.
            for (int s = 0; s <= 4; s++)
            {
                float u = s / 4f;
                a.Add(sgn * (0.16f + u * 0.14f), 0.42f + u * 0.16f, -0.01f,
                    0f, 0.4f, 0.8f, 1, fade: 0.8f);
            }
        }
        // Язычок-молоточек между колокольчиками — подпрыгивает (Slide по Y).
        for (int s = 0; s <= 6; s++)
        {
            float u = s / 6f;
            a.Add(0f, -0.52f + u * 0.05f, 0.02f, 0f, 0f, 1f, 2,
                ShapeAnim.Slide, 0.2f, 5.2f, 1f, 1.1f, 0f, -0.44f + u * 0.05f, 0.02f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"clock {sh.Count}");
        return sh;
    }

    // ---- 10. Ключ → скважина: латунный ключ подъезжает к замочной скважине ----

    private static VoiceToolShape BuildKeyLock()
    {
        var a = new Acc();
        const float lx = 0.30f;   // центр скважины

        // Пластина замка: мягкий круг-эскутcheon вокруг скважины.
        for (int ring = 0; ring < 3; ring++)
        {
            float rr = 0.16f + ring * 0.075f;
            int seg = 40 + ring * 22;
            for (int s = 0; s < seg; s++)
            {
                float th = s * (MathF.PI * 2f) / seg;
                a.Add(lx + MathF.Cos(th) * rr, MathF.Sin(th) * rr * 1.18f, -0.01f,
                    MathF.Cos(th) * 0.4f, MathF.Sin(th) * 0.3f, 0.7f, 1,
                    fade: ring == 0 ? 0.95f : 0.42f);
            }
        }
        // Скважина «замочная»: круглое устье + сужающаяся щель вниз.
        for (int k = 0; k < 26; k++)
        {
            float th = k * (MathF.PI * 2f) / 26f;
            a.Add(lx + MathF.Cos(th) * 0.075f, -0.09f + MathF.Sin(th) * 0.075f, 0.02f,
                MathF.Cos(th), MathF.Sin(th), 0.4f, 1, size: 1.0f);
        }
        for (int s = 0; s <= 12; s++)
        {
            float u = s / 12f;
            float rr = 0.058f * (1f - u * 0.55f);
            a.Add(lx - rr, -0.02f + u * 0.22f, 0.02f, -0.5f, 0.5f, 0.5f, 1, size: 0.9f);
            a.Add(lx + rr, -0.02f + u * 0.22f, 0.02f, 0.5f, 0.5f, 0.5f, 1, size: 0.9f);
        }

        // Ключ: бородка вправо (к скважине), кольцо-бант слева. Весь ключ —
        // FlowPath: точки бегут от «вне замка» к «вошёл в скважину», цикл = вставка.
        const float keyX0 = -0.30f; // положение центра банта «снаружи»
        const float keyDX = 0.46f;  // сдвиг к скважине на конце цикла

        void KeyDot(float x, float y, float z, float nx, float ny, float nz,
            byte tone, float fade, float size, float phase)
            => a.Add(x, y, z, nx, ny, nz, tone,
                ShapeAnim.FlowPath, phase, 0.16f, fade, size, x + keyDX, y, z);

        // Бант: кольцо + спицы.
        for (int k = 0; k < 52; k++)
        {
            float th = k * (MathF.PI * 2f) / 52f;
            KeyDot(keyX0 + MathF.Cos(th) * 0.16f, MathF.Sin(th) * 0.16f, 0.02f,
                MathF.Cos(th), MathF.Sin(th), 0.4f, 0, 1f, 1.05f, Hash(k, 1) * 0.25f);
        }
        for (int k = 0; k < 40; k++)
        {
            float th = k * (MathF.PI * 2f) / 40f;
            float rr = 0.16f * MathF.Sqrt((k % 10) / 10f + 0.05f);
            KeyDot(keyX0 + MathF.Cos(th) * rr, MathF.Sin(th) * rr, -0.005f,
                MathF.Cos(th), MathF.Sin(th), 0.3f, 0, 0.45f, 0.75f, Hash(k, 2) * 0.25f);
        }
        // Стержень.
        for (int s = 0; s <= 30; s++)
        {
            float u = s / 30f;
            float x = keyX0 + 0.16f + u * 0.34f;
            KeyDot(x, -0.014f, 0.025f, 0f, -0.6f, 0.8f, 0, 1f, 0.95f, u * 0.2f);
            KeyDot(x, 0.014f, 0.025f, 0f, 0.6f, 0.8f, 0, 1f, 0.95f, u * 0.2f + 0.02f);
            KeyDot(x, 0f, 0.015f, 0f, 0f, 1f, 0, 0.55f, 0.7f, u * 0.2f + 0.01f);
        }
        // Бородка: два зубца вниз у конца стержня.
        for (int t = 0; t < 2; t++)
        {
            float tx = keyX0 + 0.16f + 0.34f - t * 0.075f;
            for (int s = 0; s <= 6; s++)
            {
                float u = s / 6f;
                KeyDot(tx, 0.015f + u * (t == 0 ? 0.085f : 0.055f), 0.025f,
                    0f, 0.7f, 0.7f, 2, 1f, 0.9f, u * 0.15f + t * 0.05f);
            }
        }
        // Искры-всполохи у входа в скважину: Pulse-мерцание вокруг устья.
        for (int k = 0; k < 40; k++)
        {
            float th = Hash(k, 11) * MathF.PI * 2f;
            float rr = 0.12f + Hash(k, 12) * 0.20f;
            a.Add(lx + MathF.Cos(th) * rr, MathF.Sin(th) * rr * 1.15f, 0.03f + Hash(k, 13) * 0.05f,
                0f, 0f, 1f, 2, ShapeAnim.Pulse, Hash(k, 14), 1.6f + Hash(k, 15) * 2.6f, 0.5f, 1.2f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"keylock {sh.Count}");
        return sh;
    }

    // ---- 11. Мишень: концентрические кольца + стрела, бьющая в яблочко ----

    private static VoiceToolShape BuildTarget()
    {
        var a = new Acc();

        // Три кольца + полотно между ними (тон 0/тон 1 по чередованию).
        for (int ring = 0; ring < 3; ring++)
        {
            float rr = 0.50f - ring * 0.16f;
            int seg = 110 - ring * 26;
            byte tone = (byte)(ring % 2);
            for (int s = 0; s < seg; s++)
            {
                float th = s * (MathF.PI * 2f) / seg;
                a.Add(MathF.Cos(th) * rr, MathF.Sin(th) * rr, 0.01f,
                    MathF.Cos(th), MathF.Sin(th), 0.25f, tone, size: ring == 0 ? 1.05f : 0.95f);
            }
            // Тихое полотно кольца.
            int fill = 60 - ring * 12;
            for (int s = 0; s < fill; s++)
            {
                float th = s * (MathF.PI * 2f) / fill;
                float fr = rr - 0.07f;
                a.Add(MathF.Cos(th) * fr, MathF.Sin(th) * fr, -0.015f,
                    MathF.Cos(th) * 0.3f, MathF.Sin(th) * 0.3f, 0.7f, tone,
                    fade: 0.22f, size: 0.7f);
            }
        }
        // Яблочко: пульсирующее ядро.
        for (int k = 0; k < 70; k++)
        {
            float th = Hash(k, 21) * MathF.PI * 2f;
            float rr = 0.14f * MathF.Sqrt(Hash(k, 22));
            a.Add(MathF.Cos(th) * rr, MathF.Sin(th) * rr, 0.03f,
                0f, 0f, 1f, 2, ShapeAnim.Pulse, Hash(k, 23), 1.4f + Hash(k, 24) * 1.6f, 0.95f, 1.1f);
        }

        // Стрела: древко + наконечник + оперение; Slide — ритмичный укол
        // в центр (отступила и снова впилась), aux — скорость синусоиды.
        // Поза: диагональ из левого верхнего угла в центр.
        float dx = 0.7071f, dy = -0.7071f; // единичный вектор полёта
        const float tipX = -0.20f, tipY = 0.20f;
        void ArrowDot(float ox, float oy, float jx, float jy, float nz, byte tone, float size)
        {
            float x = tipX + ox + jx, y = tipY + oy + jy;
            a.Add(x, y, 0.05f, jx * 4f, jy * 4f, nz, tone,
                ShapeAnim.Slide, 0f, 4.4f, 1f, size, x + dx * 0.16f, y + dy * 0.16f, 0.05f);
        }
        for (int s = 0; s <= 34; s++) // древко от наконечника назад
        {
            float u = s / 34f;
            ArrowDot(-dx * u * 0.55f, -dy * u * 0.55f,
                (Hash(s, 30) - 0.5f) * 0.012f, (Hash(s, 31) - 0.5f) * 0.012f, 0.8f, 2, 0.9f);
        }
        for (int s = 0; s <= 12; s++) // наконечник-треугольник
        {
            float u = s / 12f;
            float spread = 0.045f * u;
            ArrowDot(dx * u * 0.085f, dy * u * 0.085f, -spread * dy, spread * dx, 0.9f, 2, 1.0f);
            ArrowDot(dx * u * 0.085f, dy * u * 0.085f, spread * dy, -spread * dx, 0.9f, 2, 1.0f);
        }
        for (int w = 0; w < 2; w++) // оперение — два пера на хвосте
        {
            float sgn = w == 0 ? -1f : 1f;
            for (int s = 0; s <= 10; s++)
            {
                float u = s / 10f;
                float back = 0.50f + u * 0.14f;
                ArrowDot(-dx * back, -dy * back,
                    sgn * u * 0.075f * -dy, sgn * u * 0.075f * dx, 0.7f, 1, 0.85f);
            }
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"target {sh.Count}");
        return sh;
    }

    // ---- 12. Пластины-стопка: три ромба «слои пространств», средняя парит ----

    private static VoiceToolShape BuildLayers()
    {
        var a = new Acc();
        // Изометрический ромб: полуоси (0.52, 0.26); три пластины по высоте.
        void Plate(float cy, byte tone, ShapeAnim anim, float slideAmp)
        {
            const float ax = 0.52f, ay = 0.26f;
            const int per = 80;
            for (int k = 0; k < per; k++)
            {
                float u = k / (float)per * 4f;
                int side = (int)u;
                float f = u - side;
                // Край ромба: четыре отрезка.
                float x = side switch
                {
                    0 => -ax + f * ax,
                    1 => f * ax,
                    2 => ax - f * ax,
                    _ => -f * ax,
                };
                float y = side switch
                {
                    0 => -f * ay,
                    1 => -ay + f * ay,
                    2 => f * ay,
                    _ => ay - f * ay,
                };
                a.Add(x, cy + y, 0.02f, x / ax, y / ay, 0.75f, tone,
                    anim, 0f, anim == ShapeAnim.Slide ? 1.1f : 0f,
                    1f, 1.05f, x, cy + y - slideAmp, 0.02f);
            }
            // Полотно пластины — тихая сетка.
            for (int gy = 0; gy < 7; gy++)
            for (int gx = 0; gx < 14; gx++)
            {
                float fx = -0.9f + gx * (1.8f / 13f);
                float fy = -0.9f + gy * (1.8f / 6f);
                if (MathF.Abs(fx) + MathF.Abs(fy) > 0.96f) continue; // вне ромба
                float x = fx * ax, y = fy * ay;
                a.Add(x, cy + y, -0.01f, 0f, 0f, 1f, tone,
                    anim, 0f, anim == ShapeAnim.Slide ? 1.1f : 0f,
                    0.26f, 0.65f, x, cy + y - slideAmp, -0.01f);
            }
        }

        Plate(-0.26f, 0, ShapeAnim.Static, 0f);                  // верхняя
        Plate(0.02f, 2, ShapeAnim.Slide, 0.055f);                // парящая средняя
        Plate(0.30f, 1, ShapeAnim.Static, 0f);                   // нижняя

        // Парящая пыль между пластинами — тихие Pulse-частицы.
        for (int k = 0; k < 60; k++)
        {
            float x = (Hash(k, 40) - 0.5f) * 0.95f;
            float y = -0.14f + Hash(k, 41) * 0.36f;
            float z = (Hash(k, 42) - 0.5f) * 0.14f;
            a.Add(x, y, z, 0f, 0f, 1f, 2,
                ShapeAnim.Pulse, Hash(k, 43), 0.7f + Hash(k, 44) * 1.4f, 0.5f, 0.9f);
        }

        var sh = a.Seal();
        Debug.Assert(sh.Count <= MaxDots, $"layers {sh.Count}");
        return sh;
    }
}
