using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;

namespace Lurkout.Engine;

/// <summary>
/// Reads the hardware once a second on its own thread and publishes a <see cref="Readings"/>.
/// Only the parts the panel shows are refreshed: refreshing everything the library knows
/// about took 92 ms on the development PC, which is too much to spend every second.
/// </summary>
sealed class HardwareMonitor : IDisposable
{
    /// <summary>Raised on the monitor's thread, about once a second.</summary>
    public event Action<Readings>? Updated;

    readonly CancellationTokenSource stop = new();
    Task? loop;

    public void Start() => loop = Task.Run(RunAsync);

    public void Dispose()
    {
        stop.Cancel();
        try { loop?.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        stop.Dispose();
    }

    async Task RunAsync()
    {
        bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        // An NVIDIA card is read through NVIDIA's own fast library; anything else through the general one.
        using var nvidia = NvidiaGpu.TryOpen();
        var computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = nvidia is null, IsMemoryEnabled = true };
        computer.Open();
        try
        {
            var cpu = computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            var gpu = nvidia is null ? PickMainGpu(computer) : null;
            var memory = computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Memory && h.Name == "Total Memory")
                      ?? computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Memory);

            using var self = Process.GetCurrentProcess();
            var wall = Stopwatch.StartNew();
            var lastSelfCpu = self.TotalProcessorTime;
            double lastSelfAt = 0, panelCpu = 0, panelMemory = OwnMemoryMb(self);

            var disk = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            double diskFree = 0, diskTotal = 0;
            NetworkInterface[] nics = [];
            long lastDown = -1, lastUp = 0;
            double lastNetAt = 0, down = 0, up = 0;
            double? cpuPeak = null, gpuPeak = null;
            long tick = 0;

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                var clock = Stopwatch.StartNew();
                cpu?.Update();
                double cpuMs = clock.Elapsed.TotalMilliseconds;
                NvidiaGpu.Sample? nv = nvidia?.Read();
                gpu?.Update();
                double gpuMs = clock.Elapsed.TotalMilliseconds - cpuMs;
                memory?.Update();

                double? cpuTemp = CpuTemperature(cpu);
                double? gpuTemp = Positive(nv is { } sample ? sample.Temp : Read(gpu, SensorType.Temperature, "GPU Core") ?? First(gpu, SensorType.Temperature));
                if (cpuTemp > (cpuPeak ?? 0)) cpuPeak = cpuTemp;
                if (gpuTemp > (gpuPeak ?? 0)) gpuPeak = gpuTemp;

                // Slow-changing or costlier things are refreshed less often.
                if (tick % 30 == 0)
                {
                    try { diskFree = disk.AvailableFreeSpace / 1e9; diskTotal = disk.TotalSize / 1e9; } catch (IOException) { }
                    nics = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                        .ToArray();
                    lastDown = -1;
                }
                long totalDown = 0, totalUp = 0;
                foreach (var nic in nics)
                {
                    var stats = nic.GetIPStatistics();
                    totalDown += stats.BytesReceived;
                    totalUp += stats.BytesSent;
                }
                double at = wall.Elapsed.TotalSeconds;
                if (lastDown >= 0 && at > lastNetAt)
                {
                    down = Math.Max(0, (totalDown - lastDown) * 8 / 1e6 / (at - lastNetAt));
                    up = Math.Max(0, (totalUp - lastUp) * 8 / 1e6 / (at - lastNetAt));
                }
                (lastDown, lastUp, lastNetAt) = (totalDown, totalUp, at);

                if (tick % 2 == 0)
                {
                    self.Refresh();
                    var selfCpu = self.TotalProcessorTime;
                    if (at > lastSelfAt) panelCpu = (selfCpu - lastSelfCpu).TotalSeconds / (at - lastSelfAt) / Environment.ProcessorCount * 100;
                    (lastSelfCpu, lastSelfAt) = (selfCpu, at);
                    panelMemory = OwnMemoryMb(self);
                }

                double ramUsed = Read(memory, SensorType.Data, "Memory Used") ?? 0;
                double ramFree = Read(memory, SensorType.Data, "Memory Available") ?? 0;

                Updated?.Invoke(new Readings(
                    CpuName: Tidy(cpu?.Name ?? "Processor"),
                    CpuTemp: cpuTemp,
                    CpuLoad: Read(cpu, SensorType.Load, "CPU Total") ?? 0,
                    CoreLoads: CoreLoads(cpu),
                    CpuPeak: cpuPeak,
                    GpuName: Tidy(nvidia?.Name ?? gpu?.Name ?? "Graphics"),
                    GpuTemp: gpuTemp,
                    GpuLoad: nv?.Load ?? Read(gpu, SensorType.Load, "GPU Core") ?? 0,
                    GpuPowerWatts: nv is null ? Read(gpu, SensorType.Power, "GPU Package") ?? Read(gpu, SensorType.Power, "GPU Core") : nv.Value.PowerWatts,
                    GpuFanPercent: nv?.FanPercent ?? Max(gpu, SensorType.Control) ?? 0,
                    GpuPeak: gpuPeak,
                    VramUsedGb: nv?.MemoryUsedGb ?? (Read(gpu, SensorType.SmallData, "GPU Memory Used") ?? 0) / 1024,
                    VramTotalGb: nv?.MemoryTotalGb ?? (Read(gpu, SensorType.SmallData, "GPU Memory Total") ?? 0) / 1024,
                    RamUsedGb: ramUsed,
                    RamTotalGb: ramUsed + ramFree,
                    DiskFreeGb: diskFree,
                    DiskTotalGb: diskTotal,
                    NetDownMbps: down,
                    NetUpMbps: up,
                    IsAdmin: isAdmin,
                    RefreshMs: clock.Elapsed.TotalMilliseconds,
                    RefreshDetail: FormattableString.Invariant($"CPU {cpuMs:0}, GPU {gpuMs:0}"),
                    PanelMemoryMb: panelMemory,
                    PanelCpuPercent: panelCpu));
                tick++;
            }
            while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) { }
        finally
        {
            computer.Close();
        }
    }

    /// <summary>The graphics card that matters: the one with the most memory, so a built-in chip never wins over a real card.</summary>
    static IHardware? PickMainGpu(Computer computer)
    {
        var gpus = computer.Hardware.Where(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel).ToList();
        foreach (var g in gpus) g.Update();
        return gpus.OrderByDescending(g => Read(g, SensorType.SmallData, "GPU Memory Total") ?? 0).FirstOrDefault();
    }

    /// <summary>The processor's overall temperature. Reads as zero without administrator rights, which is reported as "unknown".</summary>
    static double? CpuTemperature(IHardware? cpu)
    {
        foreach (var name in new[] { "Core (Tctl/Tdie)", "CPU Package", "Core Max", "Core Average" })
            if (Positive(Read(cpu, SensorType.Temperature, name)) is { } t) return t;
        return Positive(First(cpu, SensorType.Temperature));
    }

    /// <summary>
    /// Load per physical core; a core is as busy as its busier thread. The library names its
    /// readings either per thread of a core ("CPU Core #3 Thread #2") or as a flat list of
    /// threads ("CPU Core #5"). The flat list is folded into cores using Windows' own map of
    /// which threads share a core, so it is right on any processor.
    /// </summary>
    static double[] CoreLoads(IHardware? cpu)
    {
        if (cpu is null) return [];
        var byNumber = new SortedDictionary<int, double>();
        bool namedPerThread = false;
        foreach (var s in cpu.Sensors)
        {
            if (s.SensorType != SensorType.Load || !s.Name.StartsWith("CPU Core #", StringComparison.Ordinal)) continue;
            var digits = s.Name.AsSpan(10);
            int end = 0;
            while (end < digits.Length && char.IsDigit(digits[end])) end++;
            if (end == 0 || !int.TryParse(digits[..end], out int number)) continue;
            namedPerThread |= s.Name.Contains("Thread", StringComparison.Ordinal);
            double load = s.Value ?? 0;
            byNumber[number] = byNumber.TryGetValue(number, out double seen) ? Math.Max(seen, load) : load;
        }
        double[] loads = [.. byNumber.Values];
        if (namedPerThread || Topology.Length == 0 || Topology.Sum(core => core.Length) != loads.Length) return loads;
        return [.. Topology.Select(core => core.Max(thread => loads[thread]))];
    }

    /// <summary>
    /// The panel's own memory as Task Manager shows it: the private working set, i.e. memory only
    /// Lurkout uses. The plain working set also counts Windows' shared parts (fonts, graphics
    /// driver, system libraries) and reads two to three times higher. Older Windows without the
    /// private figure fall back to the plain one.
    /// </summary>
    static double OwnMemoryMb(Process self)
    {
        var counters = new MemoryCountersEx2 { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryCountersEx2>() };
        if (GetProcessMemoryInfo(self.Handle, ref counters, counters.Size) && counters.PrivateWorkingSetSize != 0)
            return counters.PrivateWorkingSetSize / 1048576.0;
        return self.WorkingSet64 / 1048576.0;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct MemoryCountersEx2
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                     QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage,
                     PrivateUsage, PrivateWorkingSetSize, SharedCommitUsage;
    }

    [System.Runtime.InteropServices.DllImport("psapi.dll")]
    static extern bool GetProcessMemoryInfo(IntPtr process, ref MemoryCountersEx2 counters, uint size);

    /// <summary>For each physical core, the positions of its threads. Asked of Windows once.</summary>
    static readonly int[][] Topology = ReadTopology();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint length);

    static int[][] ReadTopology()
    {
        uint length = 0;
        GetLogicalProcessorInformation(IntPtr.Zero, ref length);
        if (length == 0) return [];
        IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformation(buffer, ref length)) return [];
            int entry = IntPtr.Size == 8 ? 32 : 24;          // size of one record
            var cores = new List<int[]>();
            for (int at = 0; at + entry <= length; at += entry)
            {
                if (System.Runtime.InteropServices.Marshal.ReadInt32(buffer, at + IntPtr.Size) != 0) continue;   // 0 = "these threads share a core"
                ulong mask = IntPtr.Size == 8 ? (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, at) : (uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer, at);
                cores.Add([.. Enumerable.Range(0, 64).Where(bit => (mask >> bit & 1) == 1)]);
            }
            return [.. cores.OrderBy(core => core[0])];
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }
    }

    static double? Read(IHardware? hardware, SensorType type, string name)
    {
        if (hardware is null) return null;
        foreach (var s in hardware.Sensors)
            if (s.SensorType == type && s.Name == name) return s.Value;
        return null;
    }

    static double? First(IHardware? hardware, SensorType type)
    {
        if (hardware is null) return null;
        foreach (var s in hardware.Sensors)
            if (s.SensorType == type) return s.Value;
        return null;
    }

    static double? Max(IHardware? hardware, SensorType type)
    {
        if (hardware is null) return null;
        double? max = null;
        foreach (var s in hardware.Sensors)
            if (s.SensorType == type && s.Value is { } v && v > (max ?? double.MinValue)) max = v;
        return max;
    }

    static double? Positive(double? value) => value > 0 ? value : null;

    /// <summary>"AMD Ryzen 9 9950X3D" reads better as "Ryzen 9 9950X3D", "NVIDIA GeForce RTX 5080" as "RTX 5080".</summary>
    static string Tidy(string name)
    {
        foreach (var noise in new[] { "AMD ", "Intel ", "NVIDIA ", "GeForce ", "(R)", "(TM)", " Processor", " Graphics" })
            name = name.Replace(noise, "", StringComparison.OrdinalIgnoreCase);
        return name.Trim();
    }
}
