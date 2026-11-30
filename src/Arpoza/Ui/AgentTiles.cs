using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Arpoza.Engine;

namespace Arpoza.Ui;

/// <summary>Text drawing shared by the side tiles: one line, cut with "…" when it does not fit.</summary>
static class Ink
{
    static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    public static FormattedText Line(string text, double size, Brush brush, bool bold, double maxWidth, double dip)
    {
        var t = new FormattedText(text, Plain, FlowDirection.LeftToRight, bold ? Theme.Bold : Theme.Regular, size, brush, dip)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (maxWidth > 0) t.MaxTextWidth = maxWidth;
        return t;
    }

    /// <summary>Draws text with its baseline at y, so mixed sizes line up.</summary>
    public static double At(DrawingContext dc, FormattedText t, double x, double baseline)
    {
        dc.DrawText(t, new Point(x, baseline - t.Baseline));
        return x + t.WidthIncludingTrailingWhitespace;
    }

    public static string Span(TimeSpan t) =>
        t.TotalSeconds < 60 ? "under a minute"
        : t.TotalMinutes < 60 ? $"{Math.Floor(t.TotalMinutes):0} min"
        : t.TotalHours < 48 ? $"{Math.Floor(t.TotalHours):0} h {t.Minutes:00} min"
        : $"{Math.Floor(t.TotalDays):0} d {t.Hours} h";
}

/// <summary>The little state marks: a ring for working, a bell for "needs you", a tick for done.</summary>
static class Glyphs
{
    static readonly Geometry Ring = Freeze(Geometry.Parse("M12,3 A9,9 0 1 0 21,12"));
    static readonly Geometry Bell = Freeze(Geometry.Parse("M6,16 V11 A6,6 0 0 1 18,11 V16 L19.5,18 H4.5 Z M10,20.5 A2,2 0 0 0 14,20.5"));
    static readonly Geometry Tick = Freeze(Geometry.Parse("M4,12.5 L9,17.5 L20,6.5"));
    static readonly Geometry Cross = Freeze(Geometry.Parse("M6,6 L18,18 M18,6 L6,18"));
    static readonly Geometry Dot = Freeze(new EllipseGeometry(new Point(12, 12), 6, 6));

    public static (Geometry Shape, Brush Colour, string Word) For(AgentState state) => state switch
    {
        AgentState.Working => (Ring, Theme.Accent, "working"),
        AgentState.NeedsYou => (Bell, Theme.Warn, "needs you"),
        AgentState.Done => (Tick, Theme.Ok, "done"),
        AgentState.Stopped => (Cross, Theme.Ink3, "stopped"),
        _ => (Dot, Theme.Ink3, "quiet"),
    };

    public static void Draw(DrawingContext dc, Geometry shape, Brush colour, double x, double y, double size)
    {
        var pen = new Pen(colour, 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(size / 24, size / 24));
        dc.DrawGeometry(null, pen, shape);
        dc.Pop();
        dc.Pop();
    }

    static Geometry Freeze(Geometry g) { g.Freeze(); return g; }
}

/// <summary>
/// The Agents tile: each session's project, what it is doing right now, and its state.
/// "Needs you" sorts first and is the only row with a coloured edge.
/// </summary>
sealed class AgentsTile : FrameworkElement
{
    AgentPicture? picture;

    public AgentsTile(double width, double height) { Width = width; Height = height; }

    public void Show(AgentPicture value) { picture = value; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip, w = Width;
        dc.DrawRoundedRectangle(Theme.Tile, null, new Rect(0, 0, w, Height), 14, 14);
        Ink.At(dc, Ink.Line("Agents", 18, Theme.Ink, true, 0, dip), 16, 30);

        if (picture is null) return;
        if (!picture.BridgeListening)
        {
            Ink.At(dc, Ink.Line($"Can't listen for Claude: port {AgentHub.Port} is in use.", 12, Theme.Warn, false, w - 32, dip), 16, 56);
            return;
        }
        if (picture.Sessions.Count == 0)
        {
            Ink.At(dc, Ink.Line("No sessions yet.", 12.5, Theme.Ink2, false, w - 32, dip), 16, 58);
            Ink.At(dc, Ink.Line("Claude sessions appear here while the", 11.5, Theme.Ink3, false, w - 32, dip), 16, 78);
            Ink.At(dc, Ink.Line("Arpoza add-on is on in Claude.", 11.5, Theme.Ink3, false, w - 32, dip), 16, 94);
            return;
        }

        const double rowHeight = 46, top = 44;
        int fit = (int)((Height - top - 6) / rowHeight);
        var now = DateTime.UtcNow;
        for (int i = 0; i < Math.Min(fit, picture.Sessions.Count); i++)
        {
            var s = picture.Sessions[i];
            double y = top + i * rowHeight;
            var (shape, colour, word) = Glyphs.For(s.State);

            if (s.State == AgentState.NeedsYou)
                dc.DrawRoundedRectangle(Theme.Warn, null, new Rect(6, y + 2, 3, rowHeight - 8), 1.5, 1.5);
            Glyphs.Draw(dc, shape, colour, 16, y + 3, 17);

            // right side: the state word as a tinted pill, and how long it has been in that state
            var wordText = Ink.Line(word, 11, colour, true, 0, dip);
            double pillW = wordText.Width + 16, pillX = w - 16 - pillW;
            dc.DrawRoundedRectangle(Theme.Wash((SolidColorBrush)colour, 0.17), null, new Rect(pillX, y + 2, pillW, 18), 9, 9);
            Ink.At(dc, wordText, pillX + 8, y + 15);
            var age = Ink.Line(Ink.Span(now - s.StateSinceUtc), 10.5, Theme.Ink3, false, 0, dip);
            Ink.At(dc, age, w - 16 - age.Width, y + 36);

            // left side: project, tool, and the step
            double x = Ink.At(dc, Ink.Line(s.Project, 14.5, Theme.Ink, true, pillX - 50, dip), 42, y + 15);
            Ink.At(dc, Ink.Line(s.Tool, 10.5, Theme.Ink3, false, 0, dip), Math.Min(x + 6, pillX - 40), y + 15);
            var stepBrush = s.State == AgentState.NeedsYou ? Theme.Ink : Theme.Ink2;
            Ink.At(dc, Ink.Line(s.Step, 11.5, stepBrush, false, w - 42 - 16 - age.Width - 8, dip), 42, y + 35);
        }
        int hidden = picture.Sessions.Count - fit;
        if (hidden > 0)
            Ink.At(dc, Ink.Line($"+{hidden} more", 11, Theme.Ink3, false, 0, dip), w - 70, 30);
    }
}

/// <summary>
/// The Usage tile: Claude's 5-hour and weekly limits as the Claude app itself reported them.
/// The blue mark is where even use would be by now, so a fill past it means you are
/// spending faster than the window allows.
/// </summary>
sealed class UsageTile : FrameworkElement
{
    AgentPicture? picture;

    public UsageTile(double width, double height) { Width = width; Height = height; }

    public void Show(AgentPicture value) { picture = value; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip, w = Width;
        dc.DrawRoundedRectangle(Theme.Tile, null, new Rect(0, 0, w, Height), 14, 14);
        Ink.At(dc, Ink.Line("Usage", 18, Theme.Ink, true, 0, dip), 16, 30);

        if (picture?.ClaudeFiveHour is null && picture?.ClaudeWeekly is null)
        {
            Ink.At(dc, Ink.Line("Claude reports its limits after its", 11.5, Theme.Ink3, false, w - 32, dip), 16, 58);
            Ink.At(dc, Ink.Line("first answer in a session.", 11.5, Theme.Ink3, false, w - 32, dip), 16, 74);
            return;
        }

        // key for the blue mark
        var key = Ink.Line("even pace", 10.5, Theme.Ink3, false, 0, dip);
        Ink.At(dc, key, w - 16 - key.Width, 28);
        dc.DrawRectangle(Theme.Accent, null, new Rect(w - 16 - key.Width - 8, 19, 2, 10));

        var now = DateTime.UtcNow;
        Window(dc, dip, "Claude 5-hour", picture!.ClaudeFiveHour, TimeSpan.FromHours(5), 56, now);
        Window(dc, dip, "Claude weekly", picture.ClaudeWeekly, TimeSpan.FromDays(7), 108, now);

        if (picture.ClaudeLimitsAtUtc is { } at && now - at > TimeSpan.FromMinutes(20))
        {
            var note = Ink.Line($"As of {Ink.Span(now - at)} ago", 10.5, Theme.Ink3, false, 0, dip);
            Ink.At(dc, note, w - 16 - note.Width, Height - 8);
        }
    }

    void Window(DrawingContext dc, double dip, string name, LimitWindow? limit, TimeSpan length, double y, DateTime now)
    {
        double w = Width, barW = w - 32;
        if (limit is null)
        {
            Ink.At(dc, Ink.Line(name, 12.5, Theme.Ink2, false, 0, dip), 16, y);
            Ink.At(dc, Ink.Line("not reported", 11, Theme.Ink3, false, 0, dip), 16, y + 18);
            return;
        }

        // How far through the window we are, and where that leaves you at this rate.
        double? elapsed = limit.ResetsAtUtc is { } reset ? Math.Clamp(1 - (reset - now) / length, 0, 1) : null;
        string note;
        Level level = Theme.LevelFor(limit.PercentUsed, 80, 95);
        if (limit.ResetsAtUtc is { } r && r <= now) note = "The window has reset. New figures come with Claude's next answer.";
        else if (elapsed is { } f && f >= 0.05 && limit.PercentUsed > 0)
        {
            double projected = limit.PercentUsed / f;
            var left = limit.ResetsAtUtc!.Value - now;
            if (projected <= 100) note = $"Resets in {Ink.Span(left)}. On pace for {projected:0}%.";
            else
            {
                var runsOut = TimeSpan.FromTicks((long)((100 - limit.PercentUsed) / limit.PercentUsed * (length * f).Ticks));
                note = runsOut < left ? $"Runs out in {Ink.Span(runsOut)} at this pace, before the reset." : $"Resets in {Ink.Span(left)}.";
                if (level == Level.Fine) level = Level.Warn;
            }
        }
        else note = limit.ResetsAtUtc is { } rr ? $"Resets in {Ink.Span(rr - now)}." : "";

        var colour = Theme.Value(level);
        Ink.At(dc, Ink.Line(name, 12.5, Theme.Ink, false, 0, dip), 16, y);
        var pct = Ink.Line(string.Create(CultureInfo.InvariantCulture, $"{limit.PercentUsed:0}%"), 17, colour, true, 0, dip);
        Ink.At(dc, pct, w - 16 - pct.Width, y + 1);

        double barY = y + 8;
        dc.DrawRoundedRectangle(Theme.Track, null, new Rect(16, barY, barW, 7), 3.5, 3.5);
        double fill = Math.Clamp(limit.PercentUsed / 100, 0, 1) * barW;
        if (fill > 0) dc.DrawRoundedRectangle(level == Level.Fine ? Theme.Ink : colour, null, new Rect(16, barY, Math.Max(fill, 4), 7), 3.5, 3.5);
        if (elapsed is { } e) dc.DrawRectangle(Theme.Accent, null, new Rect(16 + e * barW - 1, barY - 3, 2, 13));

        Ink.At(dc, Ink.Line(note, 10.5, level == Level.Fine ? Theme.Ink3 : colour, false, barW, dip), 16, barY + 22);
    }
}
