using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Lurkout.Engine;

namespace Lurkout.Ui;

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

/// <summary>The small line marks: session states, and one simple mark per tool (not the companies' logos).</summary>
static class Glyphs
{
    static readonly Geometry Ring = Freeze(Geometry.Parse("M12,3 A9,9 0 1 0 21,12"));
    static readonly Geometry Bell = Freeze(Geometry.Parse("M6,16 V11 A6,6 0 0 1 18,11 V16 L19.5,18 H4.5 Z M10,20.5 A2,2 0 0 0 14,20.5"));
    static readonly Geometry Tick = Freeze(Geometry.Parse("M4,12.5 L9,17.5 L20,6.5"));
    static readonly Geometry Cross = Freeze(Geometry.Parse("M6,6 L18,18 M18,6 L6,18"));
    static readonly Geometry Dot = Freeze(new EllipseGeometry(new Point(12, 12), 6, 6));

    /// <summary>Claude: an eight-point star. Codex: a command prompt.</summary>
    public static readonly Geometry Star = Freeze(Geometry.Parse("M12,3 V21 M3,12 H21 M5.6,5.6 L18.4,18.4 M18.4,5.6 L5.6,18.4"));
    public static readonly Geometry Prompt = Freeze(Geometry.Parse("M5,7 L10,12 L5,17 M12,18 H19"));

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

enum Tool { Claude, Codex }

/// <summary>
/// One tile per tool: its sessions on top (what each is doing, "needs you" first, with an amber
/// edge) and its 5-hour and weekly limits underneath. The blue mark on a limit bar is where even
/// use would be by now, so a fill past it means you are spending faster than the window allows.
/// </summary>
sealed class ToolTile : FrameworkElement
{
    const double RowTop = 40, RowHeight = 38;

    readonly Tool tool;
    AgentPicture? picture;

    public ToolTile(Tool tool, double width, double height) { this.tool = tool; Width = width; Height = height; }

    public void Show(AgentPicture value) { picture = value; InvalidateVisual(); }

    /// <summary>Said instead of "no sessions" when the tool is missing or not connected; amber when it is something to do.</summary>
    public (string Text, bool Act)? Note
    {
        get => note;
        set { if (note != value) { note = value; InvalidateVisual(); } }
    }
    (string Text, bool Act)? note;

    protected override void OnRender(DrawingContext dc)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip, w = Width, h = Height;
        dc.DrawRoundedRectangle(Theme.Tile, null, new Rect(0, 0, w, h), 14, 14);
        string name = tool == Tool.Claude ? "Claude" : "Codex";
        Glyphs.Draw(dc, tool == Tool.Claude ? Glyphs.Star : Glyphs.Prompt, Theme.Ink2, 16, 11, 18);
        Ink.At(dc, Ink.Line(name, 18, Theme.Ink, true, 0, dip), 42, 28);
        if (picture is null) return;

        var sessions = picture.Sessions.Where(s => s.Tool == name).ToList();
        var (five, week, limitsAt) = tool == Tool.Claude
            ? (picture.ClaudeFiveHour, picture.ClaudeWeekly, picture.ClaudeLimitsAtUtc)
            : (picture.CodexFiveHour, picture.CodexWeekly, picture.CodexLimitsAtUtc);

        // top right: why Claude can't report, or how many more sessions there are, or how old the limits are
        var old = limitsAt is { } at ? DateTime.UtcNow - at : TimeSpan.Zero;
        string? corner = tool == Tool.Claude && !picture.BridgeListening ? "can't report (port busy)"
            : sessions.Count > 2 ? $"+{sessions.Count - 2} more"
            : old > TimeSpan.FromMinutes(20) ? $"limits from {Ink.Span(old)} ago" : null;
        if (corner is not null)
        {
            var c = Ink.Line(corner, 10.5, tool == Tool.Claude && !picture.BridgeListening ? Theme.Warn : Theme.Ink3, false, w - 120, dip);
            Ink.At(dc, c, w - 16 - c.Width, 26);
        }

        if (sessions.Count == 0)
        {
            var (text, act) = note ?? ("No sessions in the last two hours.", false);
            var line = Ink.Line(text, 12, act ? Theme.Warn : Theme.Ink3, false, w - 32, dip);
            line.MaxLineCount = 2;
            dc.DrawText(line, new Point(16, RowTop + 4));
        }
        var now = DateTime.UtcNow;
        for (int i = 0; i < Math.Min(2, sessions.Count); i++) Row(dc, dip, sessions[i], RowTop + i * RowHeight, now);

        Limit(dc, dip, "5-hour", five, TimeSpan.FromHours(5), h - 41, now);
        Limit(dc, dip, "weekly", week, TimeSpan.FromDays(7), h - 18, now);
    }

    void Row(DrawingContext dc, double dip, AgentSession s, double y, DateTime now)
    {
        double w = Width;
        var (shape, colour, word) = Glyphs.For(s.State);
        if (s.State == AgentState.NeedsYou)
            dc.DrawRoundedRectangle(Theme.Warn, null, new Rect(6, y + 2, 3, RowHeight - 8), 1.5, 1.5);
        Glyphs.Draw(dc, shape, colour, 16, y + 2, 16);

        // right: the state as a tinted pill, and how long it has been in that state
        var pillText = Ink.Line(word, 11, colour, true, 0, dip);
        double pillW = pillText.Width + 16, pillX = w - 16 - pillW;
        dc.DrawRoundedRectangle(Theme.Wash((SolidColorBrush)colour, 0.17), null, new Rect(pillX, y + 1, pillW, 16), 8, 8);
        Ink.At(dc, pillText, pillX + 8, y + 13);
        var age = Ink.Line(Ink.Span(now - s.StateSinceUtc), 10.5, Theme.Ink3, false, 0, dip);
        Ink.At(dc, age, w - 16 - age.Width, y + 29);

        // left: the session's name and what it is doing or asking
        Ink.At(dc, Ink.Line(s.Project, 14, Theme.Ink, true, pillX - 8 - 46, dip), 46, y + 14);
        Ink.At(dc, Ink.Line(s.Step, 11.5, s.State == AgentState.NeedsYou ? Theme.Ink : Theme.Ink2, false, w - 46 - 16 - age.Width - 8, dip), 46, y + 29);
    }

    /// <summary>One window on one line: name, when it resets (or runs out, at this pace), the percentage, and a thin bar.</summary>
    void Limit(DrawingContext dc, double dip, string name, LimitWindow? limit, TimeSpan length, double y, DateTime now)
    {
        double w = Width, barW = w - 32, barY = y + 4;
        double afterName = Ink.At(dc, Ink.Line(name, 12, Theme.Ink, false, 0, dip), 16, y);
        dc.DrawRoundedRectangle(Theme.Track, null, new Rect(16, barY, barW, 4), 2, 2);

        if (limit is null)
        {
            Ink.At(dc, Ink.Line("not reported yet", 10.5, Theme.Ink3, false, 0, dip), afterName + 8, y);
            return;
        }
        if (limit.ResetsAtUtc is { } r && r <= now)
        {
            Ink.At(dc, Ink.Line("reset, waiting for new figures", 10.5, Theme.Ink3, false, w - afterName - 24, dip), afterName + 8, y);
            return;
        }

        // How far through the window we are, and where that leaves you at this rate.
        double? elapsed = limit.ResetsAtUtc is { } reset ? Math.Clamp(1 - (reset - now) / length, 0, 1) : null;
        Level level = Theme.LevelFor(limit.PercentUsed, 80, 95);
        string note = limit.ResetsAtUtc is { } rr ? $"resets in {Ink.Span(rr - now)}" : "";
        if (elapsed is { } f && f >= 0.05 && limit.PercentUsed > 0 && limit.PercentUsed / f > 100)
        {
            var runsOut = TimeSpan.FromTicks((long)((100 - limit.PercentUsed) / limit.PercentUsed * (length * f).Ticks));
            if (runsOut < limit.ResetsAtUtc!.Value - now) note = $"runs out in {Ink.Span(runsOut)}";
            if (level == Level.Fine) level = Level.Warn;
        }

        var colour = Theme.Value(level);
        var pct = Ink.Line(string.Create(CultureInfo.InvariantCulture, $"{limit.PercentUsed:0}%"), 14, colour, true, 0, dip);
        Ink.At(dc, pct, w - 16 - pct.Width, y);
        Ink.At(dc, Ink.Line(note, 10.5, level == Level.Fine ? Theme.Ink3 : colour, false, w - 16 - pct.Width - afterName - 16, dip), afterName + 8, y);

        double fill = Math.Clamp(limit.PercentUsed / 100, 0, 1) * barW;
        if (fill > 0) dc.DrawRoundedRectangle(level == Level.Fine ? Theme.Ink : colour, null, new Rect(16, barY, Math.Max(fill, 3), 4), 2, 2);
        if (elapsed is { } e) dc.DrawRectangle(Theme.Accent, null, new Rect(16 + e * barW - 1, barY - 3, 2, 10));
    }
}
