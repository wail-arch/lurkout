using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arpoza.Engine;
using Arpoza.Ui;

namespace Arpoza;

static class Program
{
    /// <summary>
    /// Normal start opens the panel window.
    /// "--snapshot file.png" instead draws the panel from live readings, saves a picture of it and
    /// exits: the way to check the screen without anyone looking at a monitor.
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        int at = Array.IndexOf(args, "--snapshot");
        string? snapshotPath = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;

        var app = new Application { ShutdownMode = snapshotPath is null ? ShutdownMode.OnMainWindowClose : ShutdownMode.OnExplicitShutdown };
        var panel = new PanelView();
        using var monitor = new HardwareMonitor();
        using var agents = new AgentHub();
        agents.Changed += picture => app.Dispatcher.BeginInvoke(() => panel.ShowAgents(picture));
        agents.Start();

        if (snapshotPath is not null)
        {
            int seen = 0;
            monitor.Updated += readings => app.Dispatcher.BeginInvoke(() =>
            {
                panel.Show(readings);
                if (++seen != 3) return;          // the first readings are incomplete: speeds and loads need two samples
                SavePicture(panel, snapshotPath);
                app.Shutdown();
            });
            monitor.Start();
            return app.Run();
        }

        // "--picture file.png" opens the window as usual and also saves one picture of it after a few
        // seconds: the way to check a run that needs administrator rights.
        // "--after N" waits N seconds before that picture instead of 5.
        int pictureAt = Array.IndexOf(args, "--picture"), afterAt = Array.IndexOf(args, "--after");
        string? picturePath = pictureAt >= 0 && pictureAt + 1 < args.Length ? args[pictureAt + 1] : null;
        int pictureTick = afterAt >= 0 && afterAt + 1 < args.Length && int.TryParse(args[afterAt + 1], out int s) ? Math.Max(2, s) : 5;
        int shown = 0;
        monitor.Updated += readings => app.Dispatcher.BeginInvoke(() =>
        {
            panel.Show(readings);
            if (picturePath is not null && ++shown == pictureTick) SavePicture(panel, picturePath, alreadyOnScreen: true);
        });
        monitor.Start();
        return app.Run(new PanelWindow(panel));
    }

    static void SavePicture(PanelView panel, string path, bool alreadyOnScreen = false)
    {
        if (!alreadyOnScreen)
        {
            var size = new Size(PanelView.DesignWidth, PanelView.DesignHeight);
            panel.Measure(size);
            panel.Arrange(new Rect(size));
            panel.UpdateLayout();
        }
        var picture = new RenderTargetBitmap(2000, 1250, 192, 192, PixelFormats.Pbgra32);
        picture.Render(panel);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(picture));
        using var file = File.Create(path);
        png.Save(file);
    }
}

/// <summary>
/// The window. For now an ordinary one; F11 switches to borderless full screen on whichever
/// monitor it is on, which is how it will live on the side monitor.
/// </summary>
sealed class PanelWindow : Window
{
    public PanelWindow(PanelView panel)
    {
        Title = "Arpoza";
        Background = Theme.Bg;
        Width = 1296;
        Height = 849;
        Content = new Viewbox { Child = panel, Stretch = Stretch.Uniform };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11) ToggleFullScreen();
            else if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) ToggleFullScreen();
        };
    }

    void ToggleFullScreen()
    {
        bool goFull = WindowStyle != WindowStyle.None;
        WindowState = WindowState.Normal;       // must leave maximised before changing the border
        WindowStyle = goFull ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = goFull ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = goFull ? WindowState.Maximized : WindowState.Normal;
    }
}
