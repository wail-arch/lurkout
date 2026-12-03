using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lurkout.Engine;
using Lurkout.Ui;

namespace Lurkout;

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
        // "--sonar-selftest" mutes Sonar's Aux channel through the same code the Audio tile uses,
        // then unmutes it, and logs every step to lurkout.log. Aux is chosen because it is usually silent.
        if (args.Contains("--sonar-selftest")) return SonarSelfTest();

        // "--pawnio-test" downloads PawnIO's installer, checks its signature and deletes it, without
        // running it; "--pawnio-test <file>" only checks that file's signature. Results go to lurkout.log.
        int pawnAt = Array.IndexOf(args, "--pawnio-test");
        if (pawnAt >= 0)
        {
            bool given = pawnAt + 1 < args.Length;
            string file = given ? args[pawnAt + 1] : PawnIoInstaller.Download();
            var (signed, signer) = PawnIoInstaller.Verify(file);
            Log.Write("test", $"PawnIO check of {(given ? file : "the download")}: {(signed ? "accepted" : "refused")} ({signer})");
            if (!given) File.Delete(file);
            return signed ? 0 : 1;
        }

        // "--connect-claude" does what the Setup card's Connect button does, without a window,
        // and writes the outcome to lurkout.log. Exit code 0 means connected.
        if (args.Contains("--connect-claude"))
        {
            var (ok, message) = Setup.ConnectClaude();
            Log.Write("setup", $"--connect-claude: {message}");
            return ok ? 0 : 1;
        }

        int at = Array.IndexOf(args, "--snapshot");
        string? snapshotPath = at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        bool testing = snapshotPath is not null || args.Contains("--picture");

        // One Lurkout at a time: a second start brings the open one to the front instead.
        // "--replace N" is how a copy restarting itself with administrator rights hands over.
        int replaceAt = Array.IndexOf(args, "--replace");
        if (replaceAt >= 0 && replaceAt + 1 < args.Length && int.TryParse(args[replaceAt + 1], out int oldPid)) WaitForExit(oldPid);
        using var single = testing ? null : TakeSingleInstance();
        if (!testing && single is null) { ShowOtherCopy(); return 0; }
        if (SignedIn.OtherAccount) Log.Write("setup", $"running as {Environment.UserName}, for {SignedIn.AccountName}: using {SignedIn.Home}");

        var app = new Application { ShutdownMode = snapshotPath is null ? ShutdownMode.OnMainWindowClose : ShutdownMode.OnExplicitShutdown };
        var panel = new PanelView();
        PanelWindow? window = null;   // made just before the app runs; the tray follows the readings through it
        using var monitor = new HardwareMonitor();
        using var agents = new AgentHub();
        agents.Changed += picture => app.Dispatcher.BeginInvoke(() => panel.ShowAgents(picture));
        agents.Start();
        using var codex = new CodexWatcher();
        codex.Changed += agents.ReportCodex;
        codex.Start();
        using var sonar = new Sonar();
        sonar.Changed += picture => app.Dispatcher.BeginInvoke(() => { panel.ShowAudio(picture); window?.ShowMic(picture.MicMuted); });
        panel.Audio.MicPressed = sonar.ToggleMic;
        panel.Audio.MutePressed = sonar.ToggleMute;
        panel.Audio.VolumeSet = sonar.SetVolume;
        sonar.Start();
        // "--game-pid N" measures that process whatever window is in front (for testing).
        int gameAt = Array.IndexOf(args, "--game-pid");
        using var frames = new FrameRate { ForcedPid = gameAt >= 0 && gameAt + 1 < args.Length && int.TryParse(args[gameAt + 1], out int g) ? g : 0 };
        frames.Changed += picture => app.Dispatcher.BeginInvoke(() => panel.ShowFrames(picture));
        frames.Start();

        if (snapshotPath is not null)
        {
            int seen = 0, waitAt = Array.IndexOf(args, "--after");
            int snapshotTick = waitAt >= 0 && waitAt + 1 < args.Length && int.TryParse(args[waitAt + 1], out int w) ? Math.Max(3, w) : 3;
            monitor.Updated += readings => app.Dispatcher.BeginInvoke(() =>
            {
                panel.Show(readings);
                if (++seen != snapshotTick) return;   // the first readings are incomplete: speeds and loads need two samples
                SavePicture(panel, snapshotPath);
                Housekeeping.RemoveOldUnpackedCopies();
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
        window = new PanelWindow(panel, sonar.ToggleMic, tray: !testing || args.Contains("--tray"));   // "--tray" adds it to a test run
        monitor.Updated += readings => app.Dispatcher.BeginInvoke(() =>
        {
            panel.Show(readings);
            window.ShowReadings(readings);
            if (picturePath is not null && ++shown == pictureTick) SavePicture(panel, picturePath, alreadyOnScreen: true);
        });
        monitor.Start();
        panel.Setup.Refresh();
        if ((!testing && !Setup.SetupSeen()) || args.Contains("--setup")) panel.Setup.Open();   // "--setup" opens it for testing
        // Once the window is up (WPF's parts are loaded by then), tidy older versions' leftovers.
        window.ContentRendered += (_, _) => Task.Run(Housekeeping.RemoveOldUnpackedCopies);
        return app.Run(window);
    }

    /// <summary>True once Lurkout is really quitting, not just hiding its window to the tray.</summary>
    public static bool Quitting { get; private set; }

    /// <summary>Quits Lurkout: the tray's "Quit", and the Setup card's restart with administrator rights.</summary>
    public static void Quit()
    {
        Quitting = true;
        Application.Current.Shutdown();
    }

    /// <summary>Asked of a second copy's start: the open one shows itself (see PanelWindow).</summary>
    public static readonly int ShowMessage = RegisterWindowMessage("Lurkout.ShowPanel");

    /// <summary>Holds Lurkout's name for this sign-in, or returns null when another copy already holds it.</summary>
    static Mutex? TakeSingleInstance()
    {
        try
        {
            var mutex = new Mutex(true, @"Local\Lurkout.Panel", out bool first);
            if (first) return mutex;
            mutex.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException) { return null; }   // held by a copy running as administrator
    }

    static void WaitForExit(int pid)
    {
        try { using var old = System.Diagnostics.Process.GetProcessById(pid); old.WaitForExit(10_000); }
        catch (ArgumentException) { }            // already gone
        catch (InvalidOperationException) { }
    }

    /// <summary>
    /// Tells the open copy to show itself, even when it is hidden in the tray. The message goes to
    /// every window and only Lurkout's answers it; this copy (started by you, so allowed to) lets
    /// the other one come to the front.
    /// </summary>
    static void ShowOtherCopy()
    {
        AllowSetForegroundWindow(-1);             // ASFW_ANY
        PostMessage(new IntPtr(0xFFFF), ShowMessage, IntPtr.Zero, IntPtr.Zero);   // HWND_BROADCAST
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int RegisterWindowMessage(string name);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr window, int msg, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    static int SonarSelfTest()
    {
        using var sonar = new Sonar();
        SonarPicture? seen = null;
        sonar.Changed += p => seen = p;
        sonar.Start();
        bool Wait(Func<SonarPicture, bool> ok, int seconds)
        {
            for (int i = 0; i < seconds * 10; i++) { if (seen is { } p && ok(p)) return true; Thread.Sleep(100); }
            return false;
        }
        Log.Write("test", "self-test started");
        if (!Wait(p => p.Status == SonarStatus.Live, 10)) { Log.Write("test", $"Sonar never became live: {seen?.Status}"); return 2; }
        bool before = seen!.Channels.First(c => c.Key == "aux").Muted;
        Log.Write("test", $"aux muted before: {before}");
        sonar.SetMute("aux", !before);
        Thread.Sleep(4000);
        Log.Write("test", $"aux muted after toggle (as Sonar reports): {seen!.Channels.First(c => c.Key == "aux").Muted}");
        sonar.SetMute("aux", before);
        Thread.Sleep(4000);
        Log.Write("test", $"aux muted after restoring: {seen!.Channels.First(c => c.Key == "aux").Muted}");
        return 0;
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
/// The window. F11 switches to borderless full screen on whichever monitor it is on, which is how
/// it lives on the side monitor. In full screen a click on the panel does not take focus away from
/// whatever is in front (your game keeps it); double-click the top bar to leave full screen.
/// Ctrl+Alt+M mutes and unmutes the mic from anywhere, game included.
/// Closing the window hides it to the tray icon, which keeps Lurkout running; Quit is in its menu.
/// </summary>
sealed class PanelWindow : Window
{
    const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3, WM_HOTKEY = 0x0312, HotkeyMic = 1;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000, VK_M = 0x4D;

    readonly PanelView panel;
    readonly Action toggleMic;
    readonly TrayIcon? tray;
    bool fullScreen, micMuted;
    string? cpuTemp, gpuTemp;

    public PanelWindow(PanelView panel, Action toggleMic, bool tray)
    {
        (this.panel, this.toggleMic) = (panel, toggleMic);
        if (tray)
        {
            this.tray = new TrayIcon
            {
                ShowPanel = ShowPanel,
                HidePanel = Hide,
                ToggleMic = toggleMic,
                OpenSetup = () => { ShowPanel(); panel.Setup.Open(); },
                Quit = Program.Quit,
                PanelShowing = () => IsVisible && WindowState != WindowState.Minimized,
            };
        }
        Title = "Lurkout";
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/lurkout.ico"));
        Background = Theme.Bg;
        Width = 1296;
        Height = 849;
        Content = new Viewbox { Child = panel, Stretch = Stretch.Uniform };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11) ToggleFullScreen();
            else if (e.Key == Key.Escape && fullScreen) ToggleFullScreen();
        };
        panel.MouseLeftButtonDown += (_, e) =>
        {
            if (fullScreen && e.ClickCount == 2 && e.GetPosition(panel).Y < 46) ToggleFullScreen();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        System.Windows.Interop.HwndSource.FromHwnd(handle).AddHook(Hook);
        bool shortcut = RegisterHotKey(handle, HotkeyMic, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_M);
        panel.Audio.Shortcut = shortcut ? "Ctrl+Alt+M" : null;   // taken by another app: no hint shown

        // A second start asks this copy to show itself. When this copy runs as administrator,
        // Windows drops messages from ordinary programs unless they are let through.
        ChangeWindowMessageFilterEx(handle, Program.ShowMessage, 1, IntPtr.Zero);   // MSGFLT_ALLOW
        if (tray is not null)
        {
            tray.Shortcut = panel.Audio.Shortcut;
            tray.Attach(handle);
        }
    }

    /// <summary>The tray's hover text: the two temperatures and the mic.</summary>
    public void ShowReadings(Readings r)
    {
        cpuTemp = r.CpuTemp is { } c ? $"{c:0}°" : null;
        gpuTemp = r.GpuTemp is { } g ? $"{g:0}°" : null;
        UpdateTray();
    }

    public void ShowMic(bool muted)
    {
        micMuted = muted;
        UpdateTray();
    }

    void UpdateTray()
    {
        if (tray is null) return;
        var parts = new List<string>();
        if (cpuTemp is not null) parts.Add($"CPU {cpuTemp}");
        if (gpuTemp is not null) parts.Add($"GPU {gpuTemp}");
        parts.Add(micMuted ? "mic muted" : "mic on");
        tray.Show("Lurkout\n" + string.Join(" · ", parts), micMuted);
    }

    /// <summary>Brings the panel back from the tray (or from minimised) and in front.</summary>
    void ShowPanel()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = fullScreen ? WindowState.Maximized : WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // With the tray icon there, closing only hides the window; Quit in the tray menu ends Lurkout.
        if (!Program.Quitting && tray is { Added: true })
        {
            e.Cancel = true;
            Hide();
            if (!Setup.TrayTipShown())
            {
                tray.Notify("Lurkout is still running", "It's here in the tray. Right-click it to quit.");
                Setup.MarkTrayTipShown();
            }
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        UnregisterHotKey(new System.Windows.Interop.WindowInteropHelper(this).Handle, HotkeyMic);
        tray?.Dispose();
        base.OnClosed(e);
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (tray is not null && tray.Handle(msg, wParam, lParam)) { handled = true; return IntPtr.Zero; }
        if (msg == Program.ShowMessage) { ShowPanel(); handled = true; return IntPtr.Zero; }
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyMic) { Log.Write("key", "Ctrl+Alt+M"); toggleMic(); handled = true; }
        else if (msg == WM_MOUSEACTIVATE && fullScreen) { handled = true; return MA_NOACTIVATE; }
        return IntPtr.Zero;
    }

    void ToggleFullScreen()
    {
        fullScreen = !fullScreen;
        WindowState = WindowState.Normal;       // must leave maximised before changing the border
        WindowStyle = fullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = fullScreen ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = fullScreen ? WindowState.Maximized : WindowState.Normal;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, int message, int action, IntPtr changeInfo);
}
