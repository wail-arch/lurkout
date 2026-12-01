using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lurkout.Engine;

namespace Lurkout.Ui;

/// <summary>
/// The Setup card: one row per thing Lurkout uses on this PC, whether it is ready, and a button
/// for the fix when Lurkout can apply it. Shown over the panel on first start, and from the
/// "Setup" button in the top bar afterwards. Nothing changes until a button is pressed.
/// </summary>
sealed class SetupCard : Grid
{
    static readonly SolidColorBrush ButtonIdle = Freeze(new SolidColorBrush(Color.FromRgb(0x1B, 0x21, 0x27)));
    static readonly SolidColorBrush ButtonHover = Freeze(new SolidColorBrush(Color.FromRgb(0x26, 0x2E, 0x36)));
    static readonly Geometry Attention = Freeze(Geometry.Parse("M12,5 V13.5 M12,18.5 V18.6"));
    static readonly Geometry Dash = Freeze(Geometry.Parse("M7,12 H17"));
    static readonly Geometry Tick = Freeze(Geometry.Parse("M4,12.5 L9,17.5 L20,6.5"));

    readonly StackPanel rows = new();
    readonly TextBlock message;
    bool busy;

    /// <summary>Fresh results of the checks, for the top bar and the tiles. Raised on the screen's thread.</summary>
    public event Action<IReadOnlyList<Check>>? Checked;

    public SetupCard()
    {
        Width = PanelView.DesignWidth;
        Height = PanelView.DesignHeight;
        Background = Theme.Wash(Theme.Bg, 0.9);
        Visibility = Visibility.Collapsed;

        var card = new StackPanel();
        card.Children.Add(Text("Setup", 22, Theme.Ink, bold: true));
        var intro = Text("What Lurkout uses on this PC. Nothing changes until you press a button.", 12.5, Theme.Ink2);
        intro.Margin = new Thickness(0, 4, 0, 8);
        card.Children.Add(intro);
        card.Children.Add(rows);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = true };
        var done = Button("Done", primary: true, () => Close());
        DockPanel.SetDock(done, Dock.Right);
        footer.Children.Add(done);
        footer.Children.Add(message = Text("", 12, Theme.Ink2));
        message.TextWrapping = TextWrapping.Wrap;
        message.VerticalAlignment = VerticalAlignment.Center;
        message.Margin = new Thickness(0, 0, 16, 0);
        card.Children.Add(footer);

        Children.Add(new Border
        {
            Width = 640,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Theme.Tile,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(26, 20, 26, 20),
            Child = card,
        });
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public void Open()
    {
        message.Text = "";
        Visibility = Visibility.Visible;
        Refresh();
    }

    public void Close()
    {
        Visibility = Visibility.Collapsed;
        Setup.MarkSetupSeen();
        Refresh();   // so the top bar and tiles reflect anything that changed
    }

    /// <summary>Runs the checks away from the screen's thread (one starts a small program), then shows them.</summary>
    public void Refresh() => Task.Run(() =>
    {
        IReadOnlyList<Check> checks;
        try { checks = Setup.Run(); }
        catch (Exception e) { Log.Write("setup", $"checks failed: {e.GetType().Name}: {e.Message}"); return; }
        Dispatcher.BeginInvoke(() => { Fill(checks); Checked?.Invoke(checks); });
    });

    void Fill(IReadOnlyList<Check> checks)
    {
        rows.Children.Clear();
        foreach (var check in checks) rows.Children.Add(Row(check));
    }

    UIElement Row(Check check)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var (shape, colour) = check.State switch
        {
            CheckState.Ready => (Tick, Theme.Ok),
            CheckState.NeedsAction => (Attention, Theme.Warn),
            _ => (Dash, Theme.Ink3),
        };
        var mark = new GlyphView(shape, colour) { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        grid.Children.Add(mark);

        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        bool absent = check.State == CheckState.NotInstalled;
        words.Children.Add(Text(check.Name, 14.5, absent ? Theme.Ink2 : Theme.Ink, bold: true));
        var detail = Text(check.Detail, 12, absent ? Theme.Ink3 : Theme.Ink2);
        detail.TextWrapping = TextWrapping.Wrap;
        detail.Margin = new Thickness(0, 2, 0, 0);
        words.Children.Add(detail);
        SetColumn(words, 1);
        grid.Children.Add(words);

        if (check.Action is { } label)
        {
            var button = Button(label, primary: check.State == CheckState.NeedsAction, () => Act(check, label));
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Margin = new Thickness(16, 0, 0, 0);
            SetColumn(button, 2);
            grid.Children.Add(button);
        }

        return new Border
        {
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 10, 0, 10),
            Child = grid,
        };
    }

    void Act(Check check, string label)
    {
        if (busy) return;
        busy = true;
        message.Foreground = Theme.Ink2;
        message.Text = check.Key switch
        {
            "admin" or "startup" => "Waiting for Windows to ask for permission…",
            "claude" => "Installing the add-on in Claude…",
            "pawnio" => "Downloading PawnIO from its official page…",
            _ => "",
        };
        Task.Run(() =>
        {
            string text;
            bool ok = true;
            try
            {
                switch (check.Key)
                {
                    case "admin":
                        ok = Setup.RestartAsAdmin();
                        if (ok) { Dispatcher.BeginInvoke(Program.Quit); return; }
                        text = "Windows did not get permission, so Lurkout stays as it is.";
                        break;
                    case "startup":
                        bool on = label != "Turn off";
                        ok = Setup.SetStartWithWindows(on);
                        text = ok ? on ? "Lurkout will open when you sign in." : "Lurkout will no longer open when you sign in."
                                  : "Windows did not make the change (permission was not given).";
                        break;
                    case "pawnio":
                        PawnIoOutcome outcome;
                        (outcome, text) = PawnIoInstaller.Install(step => Dispatcher.BeginInvoke(() => message.Text = step));
                        ok = outcome is PawnIoOutcome.Installed or PawnIoOutcome.NeedsRestartOfWindows;
                        if (outcome == PawnIoOutcome.Failed) Setup.OpenPawnIoSite();   // the way it used to work, as a fallback
                        if (outcome == PawnIoOutcome.Installed)
                        {
                            // The hardware reader only finds the driver when it starts, so Lurkout starts again.
                            Dispatcher.BeginInvoke(() => message.Text = "PawnIO is installed. Restarting Lurkout so it can read CPU temperature…");
                            Thread.Sleep(1500);
                            if (Setup.RestartLurkout()) { Dispatcher.BeginInvoke(Program.Quit); return; }
                            text = "PawnIO is installed. Restart Lurkout as administrator to see CPU temperature.";
                        }
                        break;
                    case "claude":
                        (ok, text) = Setup.ConnectClaude();
                        break;
                    default:
                        text = "";
                        break;
                }
            }
            catch (Exception e)
            {
                (ok, text) = (false, $"That did not work: {e.Message}");
                Log.Write("setup", $"{check.Key}: {e}");
            }
            Dispatcher.BeginInvoke(() =>
            {
                busy = false;
                message.Foreground = ok ? Theme.Ink2 : Theme.Warn;
                message.Text = text;
                Refresh();
            });
        });
    }

    // ------------------------------------------------------------------ small parts

    static Border Button(string label, bool primary, Action pressed)
    {
        var text = Text(label, 12.5, primary ? Theme.Bg : Theme.Ink, bold: true);
        var idle = primary ? Theme.Accent : ButtonIdle;
        var button = new Border
        {
            Background = idle,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 7, 14, 7),
            Cursor = Cursors.Hand,
            Child = text,
        };
        button.MouseEnter += (_, _) => button.Background = primary ? Theme.Ink : ButtonHover;
        button.MouseLeave += (_, _) => button.Background = idle;
        button.MouseLeftButtonUp += (_, e) => { e.Handled = true; pressed(); };
        return button;
    }

    static TextBlock Text(string text, double size, Brush colour, bool bold = false) => new()
    {
        Text = text,
        FontFamily = Theme.Font,
        FontSize = size,
        Foreground = colour,
        FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
    };

    static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }

    /// <summary>One line mark, 20 units square.</summary>
    sealed class GlyphView(Geometry shape, Brush colour) : FrameworkElement
    {
        protected override Size MeasureOverride(Size available) => new(20, 20);

        protected override void OnRender(DrawingContext dc) => Glyphs.Draw(dc, shape, colour, 0, 0, 20);
    }
}
