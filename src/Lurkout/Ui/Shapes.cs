using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lurkout.Ui;

/// <summary>
/// The thermometer both hardware shapes share: 40 marks from 30 to 100 °C. Marks light up one
/// by one as it gets hotter, and each mark carries the colour of the zone it sits in, so you
/// can see how far from trouble you are even while the number is still white.
/// </summary>
static class Thermometer
{
    public const int Marks = 40;
    const double Coolest = 30, Hottest = 100;

    public static SolidColorBrush Brush(int mark, double? temp, double warn, double bad)
    {
        double at = Coolest + (mark + 0.5) / Marks * (Hottest - Coolest);
        var zone = at >= bad ? Level.Bad : at >= warn ? Level.Warn : Level.Fine;
        return Theme.Zone(zone, lit: temp is { } t && at <= t);
    }
}

/// <summary>A large number with a small unit under it, centred in a 240 x 240 shape. Drawn last so it sits on top.</summary>
sealed class HeartNumber : FrameworkElement
{
    string text = "–";
    Brush brush = Theme.Ink3;
    double size = 68;

    public HeartNumber() { Width = Height = 240; IsHitTestVisible = false; }

    public void Set(string value, Brush colour, double fontSize = 68)
    {
        if (value == text && ReferenceEquals(colour, brush) && fontSize == size) return;
        (text, brush, size) = (value, colour, fontSize);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var number = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Theme.Bold, size, brush, dip);
        var unit = new FormattedText("°C", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Theme.Regular, size * 0.22, Theme.Ink2, dip);
        double baseline = 120 + size * 0.25;
        dc.DrawText(number, new Point(120 - number.Width / 2, baseline - number.Baseline));
        dc.DrawText(unit, new Point(120 - unit.Width / 2, baseline + size * 0.34 - unit.Baseline));
    }
}

/// <summary>
/// The CPU, drawn as the chip it is: a square. The pins around the edge are the thermometer.
/// The blocks around the heart are the cores, each brighter the harder it works, and the
/// busiest one is outlined. Any core count fits: the blocks always form a square ring.
/// </summary>
sealed class DieBody : FrameworkElement
{
    const double Origin = 22, Size = 196;
    double? temp;
    double warn = 85, bad = 93;
    double[] cores = [];

    public DieBody() { Width = Height = 240; }

    /// <summary>How many blocks along one side of the ring. Never fewer than 3, so there is always a heart for the number.</summary>
    public static int RingSide(int coreCount) => Math.Max(3, (int)Math.Ceiling(coreCount / 4.0) + 1);

    /// <summary>Side of the empty square in the middle, where the number goes.</summary>
    public static double HeartSide(int coreCount) => Size - 2 * ((Size + 4) / RingSide(coreCount));

    public void Set(double? temperature, double[] coreLoads, double warnAt, double badAt)
    {
        (temp, cores, warn, bad) = (temperature, coreLoads, warnAt, badAt);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        // pins: left side going up, top left to right, right side going down, bottom right to left
        const double pitch = Size / 10;
        for (int k = 0; k < Thermometer.Marks; k++)
        {
            int side = k / 10, j = k % 10;
            double along = Origin + j * pitch + 3.8, back = Origin + Size - (j + 1) * pitch + 3.8;
            var rect = side switch
            {
                0 => new Rect(5, back, 11, 12),
                1 => new Rect(along, 5, 12, 11),
                2 => new Rect(224, along, 11, 12),
                _ => new Rect(back, 224, 12, 11),
            };
            dc.DrawRoundedRectangle(Thermometer.Brush(k, temp, warn, bad), null, rect, 2.5, 2.5);
        }

        // cores: the outer ring of an n x n grid holds 4(n-1) blocks
        // (before the first reading arrives there are no cores yet: a 3 x 3 ring of empty outlines is drawn)
        int n = RingSide(cores.Length);
        double step = (Size + 4) / n, block = step - 4, radius = Math.Min(6, block / 5);
        int busiest = cores.Length == 0 ? -1 : Array.IndexOf(cores, cores.Max());
        for (int i = 0; i < 4 * (n - 1); i++)
        {
            var (col, row) = i < n ? (i, 0)
                : i < 2 * n - 1 ? (n - 1, i - n + 1)
                : i < 3 * n - 2 ? (3 * n - 3 - i, n - 1)
                : (0, 4 * n - 4 - i);
            var rect = new Rect(Origin + col * step, Origin + row * step, block, block);
            if (i >= cores.Length) { dc.DrawRoundedRectangle(null, Theme.LinePen, rect, radius, radius); continue; }   // no such core
            dc.PushOpacity(0.07 + Math.Clamp(cores[i], 0, 100) / 100 * 0.88);
            dc.DrawRoundedRectangle(Brushes.White, null, rect, radius, radius);
            dc.Pop();
            if (i == busiest) dc.DrawRoundedRectangle(null, Theme.InkPen, rect, radius, radius);
        }

        double heart = HeartSide(cores.Length);
        dc.DrawRoundedRectangle(Theme.Bg, Theme.LinePen, new Rect(Origin + step, Origin + step, heart, heart), 9, 9);
    }
}

/// <summary>The marks around the GPU's fan: the same thermometer as the CPU's pins, bent into a ring open at the bottom.</summary>
sealed class FanRing : FrameworkElement
{
    double? temp;
    double warn = 80, bad = 87;

    public FanRing() { Width = Height = 240; }

    public void Set(double? temperature, double warnAt, double badAt)
    {
        if (temperature == temp && warnAt == warn && badAt == bad) return;
        (temp, warn, bad) = (temperature, warnAt, badAt);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var mark = new Rect(120 - 3.6, 5, 7.2, 13);
        for (int k = 0; k < Thermometer.Marks; k++)
        {
            dc.PushTransform(new RotateTransform(135 + (k + 0.5) / Thermometer.Marks * 270 + 90, 120, 120));
            dc.DrawRoundedRectangle(Thermometer.Brush(k, temp, warn, bad), null, mark, 2.5, 2.5);
            dc.Pop();
        }
        dc.DrawEllipse(null, Theme.LinePen, new Point(120, 120), 94, 94);
    }
}

/// <summary>
/// The GPU, drawn as the fan it is: a circle. The blades turn at the real fan speed and stop
/// when the fans stop. The blades are drawn once and the graphics card turns the picture,
/// which is what keeps the animation nearly free.
/// </summary>
sealed class FanView : Canvas
{
    readonly FanRing ring = new();
    readonly RotateTransform turn = new();
    readonly HeartNumber number = new();
    double secondsPerTurn;

    public FanView()
    {
        Width = Height = 240;
        Children.Add(ring);

        var blades = new Canvas { Width = 180, Height = 180, RenderTransform = turn, RenderTransformOrigin = new Point(0.5, 0.5), CacheMode = new BitmapCache(2) };
        var blade = Geometry.Parse("M0,-17.3 C23,-38.4 42.2,-65.3 19.2,-86.4 C0,-76.8 -15.4,-46.1 0,-17.3Z");
        blade.Freeze();
        for (int i = 0; i < 7; i++)
        {
            var path = new System.Windows.Shapes.Path { Data = blade, Fill = Brushes.White, Opacity = 0.17, RenderTransform = new RotateTransform(i * 360.0 / 7) };
            SetLeft(path, 90);
            SetTop(path, 90);
            blades.Children.Add(path);
        }
        SetLeft(blades, 30);
        SetTop(blades, 30);
        Children.Add(blades);

        var hub = new System.Windows.Shapes.Ellipse { Width = 118, Height = 118, Fill = Theme.Bg, Stroke = Theme.Line, StrokeThickness = 1.5 };
        SetLeft(hub, 61);
        SetTop(hub, 61);
        Children.Add(hub);
        Children.Add(number);
    }

    public void Set(double? temperature, double fanPercent, double warnAt, double badAt)
    {
        ring.Set(temperature, warnAt, badAt);
        var level = Theme.LevelFor(temperature, warnAt, badAt);
        number.Set(temperature is { } t ? t.ToString("0", CultureInfo.InvariantCulture) : "–", temperature is null ? Theme.Ink3 : Theme.Value(level));
        Spin(fanPercent);
    }

    void Spin(double fanPercent)
    {
        double wanted = fanPercent < 1 ? 0 : Math.Round(Math.Clamp(2.4 - fanPercent / 100 * 2, 0.35, 3), 1);
        if (wanted == secondsPerTurn) return;
        secondsPerTurn = wanted;

        double angle = turn.Angle % 360;                       // where the blades are right now
        turn.BeginAnimation(RotateTransform.AngleProperty, null);
        turn.Angle = angle;
        if (wanted == 0) return;

        var spin = new DoubleAnimation(angle, angle + 360, TimeSpan.FromSeconds(wanted)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(spin, 24);
        turn.BeginAnimation(RotateTransform.AngleProperty, spin);
    }
}

/// <summary>The CPU shape with its number on top.</summary>
sealed class DieView : Canvas
{
    readonly DieBody body = new();
    readonly HeartNumber number = new();

    public DieView()
    {
        Width = Height = 240;
        Children.Add(body);
        Children.Add(number);
    }

    public void Set(double? temperature, double[] coreLoads, double warnAt, double badAt)
    {
        body.Set(temperature, coreLoads, warnAt, badAt);
        var level = Theme.LevelFor(temperature, warnAt, badAt);
        double heart = DieBody.HeartSide(coreLoads.Length);
        number.Set(temperature is { } t ? t.ToString("0", CultureInfo.InvariantCulture) : "–", temperature is null ? Theme.Ink3 : Theme.Value(level), Math.Min(68, heart * 0.58));
    }
}

enum CellsKind { Stick, Chips }

/// <summary>
/// Memory, drawn as what it is. System memory is a stick with 32 blocks and contact teeth;
/// video memory is a row of 16 chips. Blocks fill from the left as memory is used.
/// </summary>
sealed class CellsView : FrameworkElement
{
    readonly CellsKind kind;
    double used, total = 1;
    Level level;

    public CellsView(CellsKind kind) { this.kind = kind; Width = 300; Height = 33; }

    /// <summary>How much one block stands for, in GB.</summary>
    public double GbPerCell => total / (kind == CellsKind.Stick ? 32 : 16);

    public void Set(double usedGb, double totalGb, Level state)
    {
        if (usedGb == used && totalGb == total && state == level) return;
        (used, total, level) = (usedGb, Math.Max(totalGb, 0.001), state);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var fill = Theme.Value(level);
        if (kind == CellsKind.Stick)
        {
            dc.DrawRoundedRectangle(null, new Pen(Theme.Tooth, 1.5), new Rect(0.75, 0.75, 298.5, 24), 4, 4);
            for (int i = 0; i < 32; i++)
                dc.DrawRoundedRectangle((i + 0.5) / 32 <= used / total ? fill : Theme.Track, null, new Rect(6 + i * 9, 6, 7, 13), 1.5, 1.5);
            for (int i = 0; i < 56; i++)
                if (i is not (24 or 25)) dc.DrawRoundedRectangle(Theme.Tooth, null, new Rect(5 + i * 5.2, 27, 3, 5), 0.8, 0.8);
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                dc.DrawRoundedRectangle((i + 0.5) / 16 <= used / total ? fill : Theme.Track, null, new Rect(1 + i * 18.7, 5, 15.5, 15.5), 3.5, 3.5);
                dc.DrawRoundedRectangle(Theme.Tooth, null, new Rect(4.5 + i * 18.7, 24, 8.5, 3), 1, 1);
            }
        }
    }
}
