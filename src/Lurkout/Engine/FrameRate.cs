using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Lurkout.Engine;

enum FrameStatus { NoCounter, NoGame, Starting, Live }

/// <summary>What limits the frame rate, measured from how busy each side was for every frame.</summary>
enum Limiter { Unknown, Gpu, Cpu, Cap }

/// <summary>Everything the frame-rate tile shows, handed to the screen in one piece.</summary>
sealed record FramePicture(
    FrameStatus Status,
    string Game,
    double Fps,            // over the last second
    double Average,        // since this game came to the front
    double Low1,           // 1% low over the last minute
    double Low01,          // 0.1% low over the last minute
    Limiter HeldBy,
    int RefreshHz);        // the game's monitor

/// <summary>
/// Measures the frame rate of the game you are playing, using PresentMon (Intel's open-source
/// frame counter, the one CapFrameX and others use). It reads Windows' own record of every frame
/// a game presents: nothing is injected into the game, so anti-cheats have nothing to object to.
///
/// "The game" is the last window in front that looks like one: a program in a game library
/// folder, or a window covering its whole screen. It stays the game while it runs, so alt-tabbing
/// to Discord keeps showing the game's numbers.
/// </summary>
sealed class FrameRate : IDisposable
{
    static readonly string[] CounterPlaces =
    [
        Path.Combine(AppContext.BaseDirectory, "tools", "PresentMon.exe"),
        @"C:\Program Files (x86)\CapFrameX\PresentMon\PresentMon-2.2.0-x64.exe",
    ];

    static readonly string[] LibraryFolders = [@"\steamapps\common\", @"\Epic Games\", @"\GOG Galaxy\Games\", @"\XboxGames\", @"\Riot Games\", @"\EA Games\", @"\Ubisoft Game Launcher\games\"];
    static readonly HashSet<string> NeverGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "Lurkout", "dwm", "ApplicationFrameHost", "ShellExperienceHost", "SearchHost", "StartMenuExperienceHost", "LockApp", "TextInputHost",
        // apps that often fill the screen but are not games
        "Discord", "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "Spotify", "Code", "Cursor", "Claude", "Codex", "ChatGPT",
        "Teams", "ms-teams", "slack", "WhatsApp", "Telegram", "Notion", "Figma", "obs64", "vlc", "mpc-hc64", "Photoshop", "devenv", "rider64", "idea64",
        "steam", "steamwebhelper", "EpicGamesLauncher", "EADesktop", "RiotClientServices", "Battle.net", "GalaxyClient", "SteelSeriesGG", "SteelSeriesGGClient",
        "WindowsTerminal", "powershell", "pwsh", "cmd", "mstsc", "Taskmgr",
    };

    public event Action<FramePicture>? Changed;

    readonly CancellationTokenSource stop = new();
    readonly object gate = new();
    readonly Frame[] frames = new Frame[40_000];        // the last minute, even at 600 fps
    readonly IntPtr job = CreateKillOnCloseJob();
    int head, count;
    long sessionFrames;
    double sessionMs;

    /// <summary>The PresentMon that will be used: the one shipped in the tools folder, else CapFrameX's.</summary>
    public static string? CounterPath => CounterPlaces.FirstOrDefault(File.Exists);

    string? counter = CounterPath;
    Process? presentMon;
    int gamePid;
    string gameName = "";
    int refreshHz;

    readonly record struct Frame(double At, float Ms, float GpuBusy, float CpuBusy);

    /// <summary>For testing: measure this process whatever is in front.</summary>
    public int ForcedPid { get; init; }

    public void Start() => _ = Task.Run(Loop);

    public void Dispose()
    {
        stop.Cancel();
        StopCounter();
        if (job != IntPtr.Zero) CloseHandle(job);
    }

    async Task Loop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                try { Tick(); }
                catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
                {
                    Log.Write("fps", $"{e.GetType().Name}: {e.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    void Tick()
    {
        if (counter is null) { Changed?.Invoke(new FramePicture(FrameStatus.NoCounter, "", 0, 0, 0, 0, Limiter.Unknown, 0)); return; }

        // Follow the game in front; keep the current one while it runs.
        var (pid, name, hz) = ForcedPid != 0 && IsAlive(ForcedPid) ? (ForcedPid, ProcessName(ForcedPid), RefreshOfMainScreen()) : GameInFront();
        bool currentAlive = gamePid != 0 && IsAlive(gamePid);
        if (pid != 0 && pid != gamePid) Switch(pid, name, hz);
        else if (!currentAlive && gamePid != 0) Switch(0, "", 0);
        else if (pid == gamePid && hz > 0) refreshHz = hz;

        if (gamePid == 0) { Changed?.Invoke(new FramePicture(FrameStatus.NoGame, "", 0, 0, 0, 0, Limiter.Unknown, 0)); return; }
        Changed?.Invoke(Measure());
    }

    void Switch(int pid, string name, int hz)
    {
        StopCounter();
        lock (gate) { head = count = 0; sessionFrames = 0; sessionMs = 0; }
        (gamePid, gameName, refreshHz) = (pid, name, hz);
        if (pid == 0) return;
        Log.Write("fps", $"measuring {name} (pid {pid}), screen {hz} Hz");

        var info = new ProcessStartInfo(counter!)
        {
            ArgumentList = { "--output_stdout", "--no_console_stats", "--process_id", pid.ToString(CultureInfo.InvariantCulture), "--session_name", "LurkoutFrameRate", "--stop_existing_session", "--terminate_on_proc_exit" },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        presentMon = Process.Start(info);
        if (presentMon is null) return;
        if (job != IntPtr.Zero) AssignProcessToJobObject(job, presentMon.Handle);   // dies with Lurkout, even on a crash
        var started = presentMon;
        _ = Task.Run(() => Read(started));
        _ = Task.Run(async () => { while (await started.StandardError.ReadLineAsync() is { } line) if (line.Length > 0) Log.Write("fps", "PresentMon: " + line); });
    }

    void StopCounter()
    {
        var p = presentMon;
        presentMon = null;
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
        p.Dispose();
    }

    async Task Read(Process p)
    {
        int at = -1, ms = -1, gpu = -1, cpu = -1;
        try
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                var cells = line.Split(',');
                if (at < 0)
                {
                    at = Array.IndexOf(cells, "CPUStartTime");
                    ms = Array.IndexOf(cells, "FrameTime");
                    gpu = Array.IndexOf(cells, "GPUBusy");
                    cpu = Array.IndexOf(cells, "CPUBusy");
                    if (at < 0 || ms < 0) { Log.Write("fps", "PresentMon's columns were not recognised"); return; }
                    continue;
                }
                if (cells.Length <= Math.Max(at, ms) || !double.TryParse(cells[at], NumberStyles.Float, CultureInfo.InvariantCulture, out double t)
                    || !float.TryParse(cells[ms], NumberStyles.Float, CultureInfo.InvariantCulture, out float frameMs) || frameMs <= 0) continue;
                float g = gpu >= 0 && gpu < cells.Length && float.TryParse(cells[gpu], NumberStyles.Float, CultureInfo.InvariantCulture, out float gv) ? gv : float.NaN;
                float c = cpu >= 0 && cpu < cells.Length && float.TryParse(cells[cpu], NumberStyles.Float, CultureInfo.InvariantCulture, out float cv) ? cv : float.NaN;
                lock (gate)
                {
                    frames[head] = new Frame(t, frameMs, g, c);
                    head = (head + 1) % frames.Length;
                    count = Math.Min(count + 1, frames.Length);
                    sessionFrames++;
                    sessionMs += frameMs;
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
    }

    FramePicture Measure()
    {
        Frame[] recent;
        double average;
        lock (gate)
        {
            recent = new Frame[count];
            for (int i = 0; i < count; i++) recent[i] = frames[(head - count + i + frames.Length) % frames.Length];
            average = sessionMs > 0 ? sessionFrames * 1000 / sessionMs : 0;
        }
        if (recent.Length < 10) return new FramePicture(FrameStatus.Starting, gameName, 0, 0, 0, 0, Limiter.Unknown, refreshHz);

        double newest = recent[^1].At;
        var minute = recent.Where(f => newest - f.At <= 60_000).ToArray();
        var second = minute.Where(f => newest - f.At <= 1_000).ToArray();
        var twoSeconds = minute.Where(f => newest - f.At <= 2_000).ToArray();
        double fps = second.Length > 0 ? 1000 / second.Average(f => f.Ms) : 0;

        var sorted = minute.Select(f => f.Ms).Order().ToArray();
        double Percentile(double p) => sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * p) - 1, 0, sorted.Length - 1)];
        double low1 = 1000 / Percentile(0.99), low01 = 1000 / Percentile(0.999);

        // A side that is busy for (nearly) the whole frame is the one setting the pace.
        Limiter held = Limiter.Unknown;
        var known = twoSeconds.Where(f => !float.IsNaN(f.GpuBusy) && !float.IsNaN(f.CpuBusy)).ToArray();
        if (known.Length > 10)
        {
            double frame = known.Average(f => f.Ms), gpuShare = known.Average(f => f.GpuBusy) / frame, cpuShare = known.Average(f => f.CpuBusy) / frame;
            held = gpuShare >= 0.85 ? Limiter.Gpu : cpuShare >= 0.85 ? Limiter.Cpu : Limiter.Cap;
        }
        return new FramePicture(FrameStatus.Live, gameName, fps, average, low1, low01, held, refreshHz);
    }

    // ------------------------------------------------------------------ which window is the game

    (int Pid, string Name, int Hz) GameInFront()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero) return (0, "", 0);
        GetWindowThreadProcessId(window, out int pid);
        if (pid == 0 || pid == Environment.ProcessId) return (0, "", 0);

        string path = ImagePath(pid);
        string exe = Path.GetFileNameWithoutExtension(path);
        if (exe.Length == 0 || NeverGames.Contains(exe)) return (0, "", 0);

        var monitor = MonitorFromWindow(window, 2 /* nearest */);
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        // A game in full screen or borderless full screen covers its monitor with no title bar. A
        // maximized app also covers it, so maximized windows and windows with a title bar do not count.
        bool coversScreen = GetMonitorInfo(monitor, ref info) && GetWindowRect(window, out var r)
            && r.Left <= info.Monitor.Left && r.Top <= info.Monitor.Top && r.Right >= info.Monitor.Right && r.Bottom >= info.Monitor.Bottom
            && !IsZoomed(window) && (GetWindowLong(window, -16 /* style */) & 0x00C00000 /* title bar */) != 0x00C00000;
        bool inLibrary = LibraryFolders.Any(folder => path.Contains(folder, StringComparison.OrdinalIgnoreCase));
        if (!coversScreen && !inLibrary) return (0, "", 0);

        var title = new StringBuilder(128);
        GetWindowText(window, title, title.Capacity);
        string name = title.Length > 0 ? title.ToString() : exe;
        return (pid, name.Length > 40 ? name[..39] + "…" : name, RefreshOf(info.Device));
    }

    static string ProcessName(int pid) => Path.GetFileNameWithoutExtension(ImagePath(pid));

    static int RefreshOfMainScreen()
    {
        var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettings(null!, -1, ref mode) ? mode.DisplayFrequency : 0;
    }

    static int RefreshOf(string device)
    {
        var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettings(device, -1 /* current */, ref mode) ? mode.DisplayFrequency : 0;
    }

    static string ImagePath(int pid)
    {
        var handle = OpenProcess(0x1000 /* query limited information */, false, pid);
        if (handle == IntPtr.Zero) return "";
        try
        {
            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : "";
        }
        finally { CloseHandle(handle); }
    }

    static bool IsAlive(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return false;
        try { return GetExitCodeProcess(handle, out int code) && code == 259 /* still active */; }
        finally { CloseHandle(handle); }
    }

    static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var limits = new JobExtendedLimits { Basic = new JobBasicLimits { LimitFlags = 0x2000 /* kill on job close */ } };
        int size = Marshal.SizeOf<JobExtendedLimits>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            SetInformationJobObject(job, 9 /* extended limit information */, buffer, size);
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return job;
    }

    // ------------------------------------------------------------------ Windows

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobBasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public int LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public int ActiveProcessLimit;
        public UIntPtr Affinity;
        public int PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JobExtendedLimits
    {
        public JobBasicLimits Basic;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DevMode devMode);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, int length);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
