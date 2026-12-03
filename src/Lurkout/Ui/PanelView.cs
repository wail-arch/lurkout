using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Lurkout.Engine;

namespace Lurkout.Ui;

/// <summary>
/// The whole screen, laid out on a fixed 1000 x 625 canvas. The window stretches this canvas
/// to whatever monitor it is on, so every position below is in the same units as the mock-up.
/// </summary>
sealed class PanelView : Canvas
{
    public const double DesignWidth = 1000, DesignHeight = 625;

    // Where the numbers start to mean trouble. These become settings later.
    const double CpuWarn = 85, CpuBad = 93, GpuWarn = 80, GpuBad = 87;
    const double RamWarn = 85, RamBad = 95, VramWarn = 90, VramBad = 97;

    static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    readonly TextBlock status, footprint, clock, date;
    readonly Border micFlag, setupButton;
    readonly TextBlock setupLabel;
    readonly Half cpu, gpu;
    readonly DieView die = new();
    readonly FanView fan = new();
    readonly TextBlock network, disk;

    public PanelView()
    {
        Width = DesignWidth;
        Height = DesignHeight;
        Background = Theme.Bg;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        // ---- top bar ----
        Place(Text("Lurkout", 14, Theme.Ink, bold: true), 18, 15);
        Place(status = Text("Starting…", 12, Theme.Ink2), 84, 17);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Height = 46 };
        setupButton = new Border
        {
            Background = Theme.Track,
            CornerRadius = new CornerRadius(99),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 18, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = setupLabel = Text("Setup", 12, Theme.Ink2, bold: true),
        };
        right.Children.Add(setupButton);
        micFlag = new Border
        {
            Background = Theme.Bad,
            CornerRadius = new CornerRadius(99),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 18, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = Text("Mic muted", 12, Brushes.White, bold: true),
        };
        right.Children.Add(micFlag);
        right.Children.Add(footprint = Centered(Text("", 11, Theme.Ink3), new Thickness(0, 0, 18, 0)));
        right.Children.Add(clock = Centered(Text("", 20, Theme.Ink, bold: true), default));
        right.Children.Add(date = Centered(Text("", 12, Theme.Ink2), new Thickness(10, 0, 0, 0)));
        SetRight(right, 18);
        SetTop(right, 0);
        Children.Add(right);

        // ---- hardware: the square and the circle ----
        Place(Tile(666, 397), 8, 46);
        Place(new Border { Width = 1, Height = 397, Background = Theme.Line }, 8 + 333, 46);
        cpu = BuildHalf(26, "CPU", die, "Memory", CellsKind.Stick);
        gpu = BuildHalf(359, "GPU", fan, "Video memory", CellsKind.Chips);

        // ---- frame rate (connected in a later step) ----
        Place(frames = new FrameTile(666, 108), 8, 451);

        // ---- network and disk ----
        Place(Tile(666, 50), 8, 567);
        Place(network = Text("", 12.5, Theme.Ink2), 26, 583);
        Place(new Border { Width = 1, Height = 50, Background = Theme.Line }, 8 + 333, 567);
        Place(disk = Text("", 12.5, Theme.Ink2), 359, 583);

        // ---- side column ----
        Place(claude = new ToolTile(Tool.Claude, 310, 175), 682, 46);
        Place(codex = new ToolTile(Tool.Codex, 310, 175), 682, 229);
        Place(Audio = new AudioTile(310, 205), 682, 412);

        // ---- the Setup card, over everything while open ----
        Place(Setup = new SetupCard(), 0, 0);
        Setup.Checked += ShowSetup;
        setupButton.MouseLeftButtonUp += (_, e) => { e.Handled = true; Setup.Open(); };
    }

    /// <summary>The Setup card. Opened by the top bar's button, or by the app on first start.</summary>
    public SetupCard Setup { get; }

    /// <summary>
    /// Shows the results of the setup checks outside the card: how many things want attention on
    /// the top bar's button, and a line in the Claude and Codex tiles when a tool is missing.
    /// </summary>
    void ShowSetup(IReadOnlyList<Check> checks)
    {
        int waiting = checks.Count(c => c.State == CheckState.NeedsAction && c.Action is not null);
        setupLabel.Text = waiting > 0 ? $"Setup · {waiting}" : "Setup";
        setupLabel.Foreground = waiting > 0 ? Theme.Warn : Theme.Ink2;
        setupButton.Background = waiting > 0 ? Theme.Wash(Theme.Warn, 0.17) : Theme.Track;

        var claudeCheck = checks.FirstOrDefault(c => c.Key == "claude");
        claude.Note = claudeCheck?.State switch
        {
            CheckState.NotInstalled => ("Claude Code isn't installed on this PC.", false),
            CheckState.NeedsAction => ("Not connected yet. Press Setup at the top to connect Claude.", true),
            _ => null,
        };
        codex.Note = checks.FirstOrDefault(c => c.Key == "codex")?.State == CheckState.NotInstalled
            ? ("Codex isn't installed on this PC.", false)
            : null;
    }

    readonly ToolTile claude, codex;
    readonly FrameTile frames;

    /// <summary>Draws the game's frame rate. Called on the screen's own thread.</summary>
    public void ShowFrames(FramePicture picture) => frames.Show(picture);

    /// <summary>The Audio tile; the app wires its buttons to Sonar.</summary>
    public AudioTile Audio { get; }

    /// <summary>Draws the Sonar mixer, and a red "Mic muted" in the top bar while the mic is muted.</summary>
    public void ShowAudio(SonarPicture picture)
    {
        Audio.Show(picture);
        micFlag.Visibility = picture.MicMuted ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Draws the agent sessions and limits. Called on the screen's own thread.</summary>
    public void ShowAgents(AgentPicture picture)
    {
        claude.Show(picture);
        codex.Show(picture);
    }

    /// <summary>Draws one set of readings. Called on the screen's own thread, about once a second.</summary>
    public void Show(Readings r)
    {
        var now = DateTime.Now;
        clock.Text = now.ToString("HH:mm", Plain);
        date.Text = now.ToString("ddd d MMM", Plain);
        status.Text = r.IsAdmin ? "Hardware live" : "CPU temperature needs administrator rights";
        status.Foreground = r.IsAdmin ? Theme.Ink2 : Theme.Warn;
        footprint.Text = string.Create(Plain, $"Panel {r.PanelMemoryMb:0} MB, {r.PanelCpuPercent:0.0}% CPU, sensors {r.RefreshMs:0} ms ({r.RefreshDetail})");

        // CPU
        var cpuLevel = Theme.LevelFor(r.CpuTemp, CpuWarn, CpuBad);
        die.Set(r.CpuTemp, r.CoreLoads, CpuWarn, CpuBad);
        cpu.Model.Text = r.CpuName;
        cpu.Chip.Show(cpuLevel, "Warm", "Hot");
        Caption(cpu.Caption,
            ("Load", Percent(r.CpuLoad)),
            ("Busiest core", Percent(r.CoreLoads.Length > 0 ? r.CoreLoads.Max() : 0)),
            ("Peak", Degrees(r.CpuPeak)));
        ShowMemory(cpu, r.RamUsedGb, r.RamTotalGb, RamWarn, RamBad);

        // GPU
        // Graphics built into the processor shows the processor's temperature, so it is judged by the processor's limits.
        var (gpuWarn, gpuBad) = r.GpuBuiltIn ? (CpuWarn, CpuBad) : (GpuWarn, GpuBad);
        var gpuLevel = Theme.LevelFor(r.GpuTemp, gpuWarn, gpuBad);
        fan.Set(r.GpuTemp, r.GpuFanPercent ?? 0, gpuWarn, gpuBad);
        gpu.Model.Text = r.GpuBuiltIn ? r.GpuName + " · built into the CPU" : r.GpuName;
        gpu.Chip.Show(gpuLevel, "Warm", "Hot");
        var power = ("Power", r.GpuPowerWatts is { } w ? string.Create(Plain, $"{w:0} W") : "–");
        if (r.GpuFanPercent is { } fanPercent)
            Caption(gpu.Caption, ("Load", Percent(r.GpuLoad)), ("Fan", Percent(fanPercent)), power, ("Peak", Degrees(r.GpuPeak)));
        else
            Caption(gpu.Caption, ("Load", Percent(r.GpuLoad)), power, ("Peak", Degrees(r.GpuPeak)));   // no fan of its own to report
        gpu.MemoryName.Text = r.GpuBuiltIn ? "Shared memory" : "Video memory";
        ShowMemory(gpu, r.VramUsedGb, r.VramTotalGb, VramWarn, VramBad);

        Caption(network, 20, ("Network", string.Create(Plain, $"{r.NetDownMbps:0.0}")), ("down,", string.Create(Plain, $"{r.NetUpMbps:0.0}")), ("up Mb/s", ""));
        Caption(disk, 20, ("Disk C:", string.Create(Plain, $"{r.DiskFreeGb:0}")), ("GB free", ""));
    }

    // ------------------------------------------------------------------ building

    sealed record Half(TextBlock Model, Chip Chip, TextBlock Caption, TextBlock MemoryName, Chip MemoryChip, TextBlock Amount, CellsView Cells);

    Half BuildHalf(double x, string name, UIElement shape, string memoryName, CellsKind kind)
    {
        const double inner = 297;

        // name, model, state pill
        var header = new Grid { Width = inner, Height = 40 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        title.Children.Add(Text(name, 34, Theme.Ink, bold: true));
        var model = Text("", 11.5, Theme.Ink3);
        model.Margin = new Thickness(10, 0, 0, 7);
        model.VerticalAlignment = VerticalAlignment.Bottom;
        title.Children.Add(model);
        var chip = new Chip { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(title);
        header.Children.Add(chip);
        Place(header, x, 54);

        // the shape, drawn at 240 units and scaled into its place
        const double shapeSize = 221;
        ((FrameworkElement)shape).RenderTransform = new ScaleTransform(shapeSize / 240, shapeSize / 240);
        Place(shape, x + (inner - shapeSize) / 2, 101);

        var caption = Text("", 12, Theme.Ink2);
        caption.Width = inner;
        caption.TextAlignment = TextAlignment.Center;
        Place(caption, x, 328);

        // memory
        Place(new Border { Width = inner, Height = 1, Background = Theme.Line }, x, 356);
        var row = new Grid { Width = inner, Height = 26 };
        var left = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
        var memoryLabel = Text(memoryName, 12.5, Theme.Ink2);
        left.Children.Add(memoryLabel);
        var memoryChip = new Chip { Margin = new Thickness(8, 0, 0, 0) };
        left.Children.Add(memoryChip);
        var amount = Text("", 12.5, Theme.Ink2);
        amount.HorizontalAlignment = HorizontalAlignment.Right;
        amount.VerticalAlignment = VerticalAlignment.Bottom;
        row.Children.Add(left);
        row.Children.Add(amount);
        Place(row, x, 362);

        var cells = new CellsView(kind) { RenderTransform = new ScaleTransform(inner / 300, inner / 300) };
        Place(cells, x, 394);

        return new Half(model, chip, caption, memoryLabel, memoryChip, amount, cells);
    }

    void ShowMemory(Half half, double usedGb, double totalGb, double warnPercent, double badPercent)
    {
        var level = totalGb > 0 ? Theme.LevelFor(usedGb / totalGb * 100, warnPercent, badPercent) : Level.Fine;
        half.Cells.Set(usedGb, totalGb, level);
        half.MemoryChip.Show(level, "Filling up", "Full");
        string key = string.Create(Plain, $"{usedGb:0.0}|{totalGb:0}|{level}");
        if (key == half.Amount.Tag as string) return;
        half.Amount.Tag = key;
        half.Amount.Inlines.Clear();
        half.Amount.Inlines.Add(new Run(string.Create(Plain, $"{usedGb:0.0}")) { FontSize = 20, FontWeight = FontWeights.Bold, Foreground = Theme.Value(level) });
        half.Amount.Inlines.Add(new Run(string.Create(Plain, $" of {totalGb:0} GB")));
    }

    void Placeholder(string title, double y, double height)
    {
        Place(Tile(310, height), 682, y);
        Place(Text(title, 18, Theme.Ink, bold: true), 698, y + 12);
        Place(Text("Not connected yet", 12.5, Theme.Ink3), 698, y + 39);
    }

    // ------------------------------------------------------------------ small helpers

    void Place(UIElement element, double x, double y)
    {
        SetLeft(element, x);
        SetTop(element, y);
        Children.Add(element);
    }

    static Border Tile(double width, double height) => new() { Width = width, Height = height, CornerRadius = new CornerRadius(14), Background = Theme.Tile };

    static TextBlock Text(string text, double size, Brush colour, bool bold = false)
    {
        var block = new TextBlock { Text = text, FontFamily = Theme.Font, FontSize = size, Foreground = colour, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal };
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        return block;
    }

    static TextBlock Centered(TextBlock block, Thickness margin)
    {
        block.VerticalAlignment = VerticalAlignment.Center;
        block.Margin = margin;
        return block;
    }

    /// <summary>A line of "label value" pairs: quiet labels, bright values.</summary>
    static void Caption(TextBlock block, params (string Label, string Value)[] parts) => Caption(block, 14, parts);

    static void Caption(TextBlock block, double valueSize, params (string Label, string Value)[] parts)
    {
        // Rebuilding a line of text is the costliest thing this screen does, so it only happens
        // when the words actually changed.
        string key = string.Join('|', parts.Select(p => p.Label + ' ' + p.Value));
        if (key == block.Tag as string) return;
        block.Tag = key;
        block.Inlines.Clear();
        for (int i = 0; i < parts.Length; i++)
        {
            block.Inlines.Add(new Run((i > 0 ? (valueSize > 14 ? "  " : "      ") : "") + parts[i].Label + (parts[i].Value.Length > 0 ? " " : "")));
            if (parts[i].Value.Length > 0)
                block.Inlines.Add(new Run(parts[i].Value) { FontSize = valueSize, FontWeight = FontWeights.Bold, Foreground = Theme.Ink });
        }
    }

    static string Percent(double value) => string.Create(Plain, $"{value:0}%");
    static string Degrees(double? value) => value is { } v ? string.Create(Plain, $"{v:0}°") : "–";
}

/// <summary>A small state pill ("Warm", "Hot", "Full"). Invisible while things are fine.</summary>
sealed class Chip : Border
{
    readonly TextBlock label = new() { FontFamily = Theme.Font, FontSize = 11, FontWeight = FontWeights.Bold };

    public Chip()
    {
        CornerRadius = new CornerRadius(99);
        Padding = new Thickness(8, 2, 8, 2);
        Child = label;
        Visibility = Visibility.Collapsed;
    }

    public void Show(Level level, string warnWord, string badWord)
    {
        Visibility = level == Level.Fine ? Visibility.Collapsed : Visibility.Visible;
        if (level == Level.Fine) return;
        var colour = Theme.Value(level);
        label.Text = (level == Level.Bad ? "⬣ " : "▲ ") + (level == Level.Bad ? badWord : warnWord);
        label.Foreground = colour;
        Background = Theme.Wash(colour, 0.17);
    }
}
