using System.Runtime.InteropServices;
using System.Text;

namespace Lurkout.Engine;

/// <summary>
/// Reads an NVIDIA graphics card straight from NVIDIA's own library (nvml.dll, installed with
/// the driver). The general sensor library can read the same card, but took about 75 ms per
/// refresh on the development PC because it also gathers many readings the panel never shows.
/// This takes well under a millisecond and needs no administrator rights.
/// </summary>
sealed class NvidiaGpu : IDisposable
{
    public readonly record struct Sample(double? Temp, double Load, double MemoryUsedGb, double MemoryTotalGb, double? PowerWatts, double FanPercent);

    readonly IntPtr device;
    readonly uint fans;

    public string Name { get; }

    NvidiaGpu(IntPtr device, string name, uint fans) => (this.device, Name, this.fans) = (device, name, fans);

    /// <summary>Null when there is no NVIDIA card or driver; the caller then falls back to the general library.</summary>
    public static NvidiaGpu? TryOpen()
    {
        try
        {
            if (nvmlInit_v2() != 0) return null;
            if (nvmlDeviceGetCount_v2(out uint count) != 0 || count == 0) { nvmlShutdown(); return null; }

            // With several cards, the one with the most memory is the one games use.
            IntPtr best = IntPtr.Zero;
            ulong bestMemory = 0;
            for (uint i = 0; i < count; i++)
            {
                if (nvmlDeviceGetHandleByIndex_v2(i, out IntPtr handle) != 0) continue;
                if (nvmlDeviceGetMemoryInfo(handle, out var memory) != 0) continue;
                if (memory.Total >= bestMemory) (best, bestMemory) = (handle, memory.Total);
            }
            if (best == IntPtr.Zero) { nvmlShutdown(); return null; }

            var name = new StringBuilder(96);
            nvmlDeviceGetName(best, name, (uint)name.Capacity);
            if (nvmlDeviceGetNumFans(best, out uint fanCount) != 0) fanCount = 1;
            return new NvidiaGpu(best, name.ToString(), fanCount);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public Sample Read()
    {
        double? temp = nvmlDeviceGetTemperature(device, 0, out uint degrees) == 0 ? degrees : null;
        double load = nvmlDeviceGetUtilizationRates(device, out var use) == 0 ? use.Gpu : 0;
        nvmlDeviceGetMemoryInfo(device, out var memory);
        double? power = nvmlDeviceGetPowerUsage(device, out uint milliwatts) == 0 ? milliwatts / 1000.0 : null;
        double fan = 0;
        for (uint i = 0; i < fans; i++)
            if (nvmlDeviceGetFanSpeed_v2(device, i, out uint percent) == 0) fan = Math.Max(fan, percent);
        return new Sample(temp, load, memory.Used / 1073741824.0, memory.Total / 1073741824.0, power, fan);
    }

    public void Dispose() => nvmlShutdown();

    [StructLayout(LayoutKind.Sequential)]
    struct Memory { public ulong Total, Free, Used; }

    [StructLayout(LayoutKind.Sequential)]
    struct Utilization { public uint Gpu, MemoryController; }

    const string Library = "nvml.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint degrees);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out Memory memory);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetNumFans(IntPtr device, out uint count);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetFanSpeed_v2(IntPtr device, uint fan, out uint percent);
}
