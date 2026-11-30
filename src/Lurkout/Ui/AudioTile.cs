using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Lurkout.Engine;

namespace Lurkout.Ui;

/// <summary>
/// The Audio tile: a big mic mute button and Sonar's mixer channels as sliders.
/// Click a slider's bar (or drag along it) to set its volume, scroll over it to nudge it,
/// click its name to mute it. The mute button turns fully red while the mic is muted.
/// </summary>
sealed class AudioTile : FrameworkElement
{
    const double Pad = 16, ButtonTop = 42, ButtonHeight = 40, RowsTop = 100, RowHeight = 21, NameWidth = 62, ValueWidth = 46;

    static readonly Geometry MicShape = Freeze(Geometry.Parse("M12,3 A3,3 0 0 1 15,6 V11 A3,3 0 0 1 9,11 V6 A3,3 0 0 1 12,3 Z M5.5,10.5 A6.5,6.5 0 0 0 18.5,10.5 M12,17 V21"));
    static readonly Geometry SlashShape = Freeze(Geometry.Parse("M4,3 L20,21"));
    static readonly SolidColorBrush ButtonIdle = Freeze(new SolidColorBrush(Color.FromRgb(0x1B, 0x21, 0x27)));
    static readonly SolidColorBrush MutedRow = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0x52, 0x5A)));

    SonarPicture picture = new(SonarStatus.Starting, [], false);
    string? dragging;

    public AudioTile(double width, double height) { Width = width; Height = height; }

    /// <summary>Wired by the app to the Sonar connection.</summary>
    public Action? MicPressed;
    public Action<string>? MutePressed;
    public Action<string, double>? VolumeSet;

    /// <summary>The keyboard shortcut for the mic, as text, or null when Windows refused it.</summary>
    public string? Shortcut { get; set; }

    public void Show(SonarPicture value) { picture = value; InvalidateVisual(); }

    double BarLeft => Pad + NameWidth;
    double BarRight => Width - Pad - ValueWidth;

    protected override void OnRender(DrawingContext dc)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip, w = Width;
        dc.DrawRoundedRectangle(Theme.Tile, null, new Rect(0, 0, w, Height), 14, 14);
        Ink.At(dc, Ink.Line("Audio", 18, Theme.Ink, true, 0, dip), Pad, 30);
        var source = Ink.Line("SteelSeries Sonar", 10.5, Theme.Ink3, false, 0, dip);
        Ink.At(dc, source, w - Pad - source.Width, 28);

        string? problem = picture.Status switch
        {
            SonarStatus.Starting => "Looking for SteelSeries Sonar…",
            SonarStatus.NotInstalled => "SteelSeries Sonar is not installed.",
            SonarStatus.NotRunning => "Sonar isn't running. Open SteelSeries GG.",
            SonarStatus.StreamerMode => "Sonar is in Streamer mode. Lurkout controls Classic mode only for now.",
            _ => null,
        };
        if (problem is not null)
        {
            var t = Ink.Line(problem, 12, picture.Status == SonarStatus.Starting ? Theme.Ink3 : Theme.Warn, false, 0, dip);
            t.MaxTextWidth = w - 2 * Pad;
            t.MaxLineCount = 3;
            dc.DrawText(t, new Point(Pad, 46));
            return;
        }

        // the mic button
        // Red: no app can hear you. Amber: only Sonar is muted, so apps using the headset mic directly still can.
        bool muted = picture.MicMuted, sonarOnly = !muted && picture.MicSonarMuted;
        var button = new Rect(Pad, ButtonTop, w - 2 * Pad, ButtonHeight);
        dc.DrawRoundedRectangle(muted ? Theme.Bad : sonarOnly ? Theme.Warn : ButtonIdle, null, button, 10, 10);
        Brush ink = muted ? Brushes.White : sonarOnly ? Brushes.Black : Theme.Ink;
        Glyph(dc, MicShape, ink, Pad + 12, ButtonTop + 9, 22);
        if (muted || sonarOnly) Glyph(dc, SlashShape, ink, Pad + 12, ButtonTop + 9, 22);
        Ink.At(dc, Ink.Line(muted ? "Mic muted" : sonarOnly ? "Muted in Sonar only" : "Mic on", sonarOnly ? 14 : 16, ink, true, 0, dip), Pad + 44, ButtonTop + 26);
        if (Shortcut is not null && !sonarOnly)
        {
            var hint = Ink.Line(Shortcut, 10.5, muted ? Brushes.White : Theme.Ink3, false, 0, dip);
            Ink.At(dc, hint, button.Right - 12 - hint.Width, ButtonTop + 25);
        }

        // the sliders
        for (int i = 0; i < picture.Channels.Count; i++)
        {
            var c = picture.Channels[i];
            double y = RowsTop + i * RowHeight, mid = y + 8;
            Ink.At(dc, Ink.Line(c.Name, 12.5, c.Muted ? Theme.Ink3 : Theme.Ink2, false, NameWidth - 6, dip), Pad, mid + 4.5);

            double barW = BarRight - BarLeft;
            dc.DrawRoundedRectangle(Theme.Track, null, new Rect(BarLeft, mid - 3, barW, 6), 3, 3);
            double fill = Math.Clamp(c.Volume, 0, 1) * barW;
            if (fill > 0) dc.DrawRoundedRectangle(c.Muted ? MutedRow : Theme.Ink, null, new Rect(BarLeft, mid - 3, Math.Max(fill, 6), 6), 3, 3);
            dc.DrawEllipse(c.Muted ? MutedRow : Theme.Ink, null, new Point(BarLeft + fill, mid), 5.5, 5.5);

            var value = Ink.Line(c.Muted ? "muted" : string.Create(CultureInfo.InvariantCulture, $"{c.Volume * 100:0}%"), c.Muted ? 11 : 13, c.Muted ? Theme.Warn : Theme.Ink, !c.Muted, 0, dip);
            Ink.At(dc, value, w - Pad - value.Width, mid + 4.5);
        }
    }

    // ------------------------------------------------------------------ mouse

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        Log.Write("click", $"audio tile at {p.X:0},{p.Y:0}, Sonar {picture.Status}");
        if (picture.Status != SonarStatus.Live) return;
        if (new Rect(Pad, ButtonTop, Width - 2 * Pad, ButtonHeight).Contains(p)) { MicPressed?.Invoke(); e.Handled = true; return; }
        if (RowAt(p) is not { } c) return;
        if (p.X < BarLeft - 4) { MutePressed?.Invoke(c.Key); e.Handled = true; return; }
        if (p.X <= BarRight + 8)
        {
            dragging = c.Key;
            CaptureMouse();
            VolumeSet?.Invoke(c.Key, VolumeAt(p.X));
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging is not null && e.LeftButton == MouseButtonState.Pressed)
            VolumeSet?.Invoke(dragging, VolumeAt(e.GetPosition(this).X));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (dragging is null) return;
        VolumeSet?.Invoke(dragging, VolumeAt(e.GetPosition(this).X));
        dragging = null;
        ReleaseMouseCapture();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (picture.Status != SonarStatus.Live || RowAt(e.GetPosition(this)) is not { } c) return;
        VolumeSet?.Invoke(c.Key, Math.Clamp(Math.Round(c.Volume * 50 + Math.Sign(e.Delta)) / 50, 0, 1));   // 2% a notch
        e.Handled = true;
    }

    SonarChannel? RowAt(Point p)
    {
        int i = (int)Math.Floor((p.Y - RowsTop + 2) / RowHeight);
        return i >= 0 && i < picture.Channels.Count && p.X >= Pad - 4 && p.X <= Width - Pad ? picture.Channels[i] : null;
    }

    double VolumeAt(double x) => Math.Round(Math.Clamp((x - BarLeft) / (BarRight - BarLeft), 0, 1), 2);

    static void Glyph(DrawingContext dc, Geometry shape, Brush colour, double x, double y, double size)
    {
        var pen = new Pen(colour, 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(size / 24, size / 24));
        dc.DrawGeometry(null, pen, shape);
        dc.Pop();
        dc.Pop();
    }

    static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
