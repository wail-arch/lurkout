using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Lurkout.Engine;

namespace Lurkout.Ui;

/// <summary>
/// The frame-rate tile. Left: the frame rate now, big, with the session's average under it.
/// Middle: the 1% and 0.1% lows as bars on a scale that ends at the screen's refresh rate, so
/// short bars mean stutter. Right: what is holding the frame rate back.
/// </summary>
sealed class FrameTile : FrameworkElement
{
    static readonly CultureInfo Plain = CultureInfo.InvariantCulture;
    FramePicture picture = new(FrameStatus.Starting, "", 0, 0, 0, 0, Limiter.Unknown, 0);

    public FrameTile(double width, double height) { Width = width; Height = height; }

    public void Show(FramePicture value) { picture = value; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip, w = Width, h = Height;
        dc.DrawRoundedRectangle(Theme.Tile, null, new Rect(0, 0, w, h), 14, 14);
        var p = picture;

        if (p.Status != FrameStatus.Live)
        {
            Ink.At(dc, Ink.Line("Frame rate", 18, Theme.Ink, true, 0, dip), 18, 32);
            string message = p.Status switch
            {
                FrameStatus.NoCounter => "The frame counter (PresentMon) was not found on this PC.",
                FrameStatus.NoGame => "No game in front. Start one and its frame rate shows here.",
                _ => $"Measuring {p.Game}…",
            };
            Ink.At(dc, Ink.Line(message, 12.5, p.Status == FrameStatus.NoCounter ? Theme.Warn : Theme.Ink3, false, w - 36, dip), 18, 58);
            return;
        }

        // ---- left: the frame rate now ----
        Ink.At(dc, Ink.Line(p.Game, 11.5, Theme.Ink3, false, 180, dip), 18, 22);
        double x = Ink.At(dc, Ink.Line(Number(p.Fps), 58, Theme.Ink, true, 0, dip), 16, 78);
        Ink.At(dc, Ink.Line("fps", 15, Theme.Ink2, false, 0, dip), x + 5, 78);
        x = Ink.At(dc, Ink.Line("Session average ", 11.5, Theme.Ink2, false, 0, dip), 18, 97);
        Ink.At(dc, Ink.Line(Number(p.Average), 13, Theme.Ink, true, 0, dip), x, 97);

        // ---- middle: the lows, on a scale that ends at the screen's refresh rate ----
        const double rowsLeft = 212, valueRight = 314, trackLeft = 326, trackRight = 476;
        double scaleMax = Math.Max(p.RefreshHz, Math.Max(p.Fps, p.Average) * 1.05);
        if (scaleMax <= 0) scaleMax = 1;
        double Pos(double v) => trackLeft + Math.Clamp(v / scaleMax, 0, 1) * (trackRight - trackLeft);

        Row(dc, dip, "1% low", p.Low1, LevelOf(p.Low1, p.Average), 47, rowsLeft, valueRight, trackLeft, trackRight, Pos);
        Row(dc, dip, "0.1% low", p.Low01, LevelOf(p.Low01, p.Average), 79, rowsLeft, valueRight, trackLeft, trackRight, Pos);
        if (p.RefreshHz > 0)
        {
            double cx = Pos(p.RefreshHz);
            dc.DrawRectangle(Theme.Accent, null, new Rect(cx - 1, 30, 2, 60));
            var cap = Ink.Line(string.Create(Plain, $"{p.RefreshHz} Hz screen"), 11, Theme.Accent, true, 0, dip);
            Ink.At(dc, cap, cx - 5 - cap.Width, 26);
        }
        bool stutter = LevelOf(p.Low1, p.Average) != Level.Fine;
        if (stutter)
        {
            var word = Ink.Line("Stutter", 11, Theme.Value(LevelOf(p.Low1, p.Average)), true, 0, dip);
            Ink.At(dc, word, rowsLeft, 26);
        }

        // ---- right: what holds it back ----
        const double side = 500;
        dc.DrawRectangle(Theme.Line, null, new Rect(side, 16, 1, h - 32));
        Ink.At(dc, Ink.Line("Held back by", 11, Theme.Ink2, false, 0, dip), side + 18, 30);
        var (word2, why) = p.HeldBy switch
        {
            Limiter.Gpu => ("GPU", "The graphics card is the limit. Lower settings for more frames."),
            Limiter.Cpu => ("CPU", "The processor is the limit, not the graphics card."),
            Limiter.Cap => ("Frame cap", "Waiting on a frame limit or V-Sync."),
            _ => ("–", "Not measured yet."),
        };
        Ink.At(dc, Ink.Line(word2, 22, Theme.Ink, true, w - side - 36, dip), side + 18, 56);
        var reason = new FormattedText(why, Plain, FlowDirection.LeftToRight, Theme.Regular, 10.5, Theme.Ink2, dip)
        {
            MaxTextWidth = w - side - 34,
            MaxLineCount = 3,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(reason, new Point(side + 18, 64));
    }

    static void Row(DrawingContext dc, double dip, string label, double value, Level level, double baseline,
        double left, double valueRight, double trackLeft, double trackRight, Func<double, double> pos)
    {
        Ink.At(dc, Ink.Line(label, 12.5, Theme.Ink2, false, 0, dip), left, baseline);
        var number = Ink.Line(Number(value), 20, Theme.Value(level), true, 0, dip);
        Ink.At(dc, number, valueRight - number.Width, baseline + 1);
        double mid = baseline - 5;
        dc.DrawRoundedRectangle(Theme.Track, null, new Rect(trackLeft, mid - 2, trackRight - trackLeft, 4), 2, 2);
        double end = pos(value);
        dc.DrawRoundedRectangle(Theme.Value(level), null, new Rect(trackLeft, mid - 6, Math.Max(end - trackLeft, 4), 12), 3, 3);
    }

    /// <summary>Lows far below the average are what you feel as stutter.</summary>
    static Level LevelOf(double low, double average) =>
        average <= 0 ? Level.Fine : low < average * 0.3 ? Level.Bad : low < average * 0.5 ? Level.Warn : Level.Fine;

    static string Number(double v) => v > 0 ? v.ToString("0", Plain) : "–";
}
