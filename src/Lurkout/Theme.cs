using System.Windows;
using System.Windows.Media;

namespace Lurkout;

/// <summary>How a value is doing. Drives every colour that means "state".</summary>
enum Level { Fine, Warn, Bad }

/// <summary>
/// Colours and type for the whole panel. Green, amber and red only ever mean state;
/// the accent is the panel's own colour. All brushes are frozen so they cost nothing to share.
/// </summary>
static class Theme
{
    public static readonly FontFamily Font = new("Bahnschrift, Segoe UI");
    public static readonly Typeface Regular = new(Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    public static readonly Typeface Bold = new(Font, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    public static readonly SolidColorBrush Bg = Solid(0x050607);
    public static readonly SolidColorBrush Tile = Solid(0x101317);
    public static readonly SolidColorBrush Line = Solid(0x232A31);
    public static readonly SolidColorBrush Ink = Solid(0xF4F6F7);     // live numbers
    public static readonly SolidColorBrush Ink2 = Solid(0xA3ADB5);    // names and units
    public static readonly SolidColorBrush Ink3 = Solid(0x6A747D);    // quiet notes
    public static readonly SolidColorBrush Track = Solid(0x262D34);
    public static readonly SolidColorBrush Tooth = Solid(0x39424B);
    public static readonly SolidColorBrush Ok = Solid(0x2AC24A);
    public static readonly SolidColorBrush Warn = Solid(0xFAB219);
    public static readonly SolidColorBrush Bad = Solid(0xF0554E);
    public static readonly SolidColorBrush Accent = Solid(0x5CC8F0);

    // Unlit thermometer marks: the zone colour, mostly sunk into the background.
    public static readonly SolidColorBrush OkDim = Sunk(0x2AC24A, 0.20);
    public static readonly SolidColorBrush WarnDim = Sunk(0xFAB219, 0.24);
    public static readonly SolidColorBrush BadDim = Sunk(0xF0554E, 0.28);

    public static readonly Pen LinePen = FrozenPen(Line, 1.5);
    public static readonly Pen InkPen = FrozenPen(Ink, 2);

    /// <summary>The colour of a zone on a gauge: always shown, whatever the value is.</summary>
    public static SolidColorBrush Zone(Level level, bool lit) => level switch
    {
        Level.Bad => lit ? Bad : BadDim,
        Level.Warn => lit ? Warn : WarnDim,
        _ => lit ? Ok : OkDim,
    };

    /// <summary>The colour of a number or a fill: white while fine, then amber, then red.</summary>
    public static SolidColorBrush Value(Level level) => level switch
    {
        Level.Bad => Bad,
        Level.Warn => Warn,
        _ => Ink,
    };

    public static Level LevelFor(double? value, double warn, double bad) =>
        value is null ? Level.Fine : value >= bad ? Level.Bad : value >= warn ? Level.Warn : Level.Fine;

    /// <summary>A see-through version of a colour, for the background of a state pill.</summary>
    public static SolidColorBrush Wash(SolidColorBrush brush, double alpha)
    {
        var c = brush.Color;
        var washed = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B));
        washed.Freeze();
        return washed;
    }

    static SolidColorBrush Solid(uint rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    static SolidColorBrush Sunk(uint rgb, double share)
    {
        byte Mix(int shift, byte floor) => (byte)Math.Round(((rgb >> shift) & 0xFF) * share + floor * (1 - share));
        var brush = new SolidColorBrush(Color.FromRgb(Mix(16, 0x0B), Mix(8, 0x0D), Mix(0, 0x0F)));
        brush.Freeze();
        return brush;
    }

    static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}
