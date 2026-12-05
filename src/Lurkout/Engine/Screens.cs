using System.Runtime.InteropServices;

namespace Lurkout.Engine;

/// <summary>
/// The screens plugged in, known by the monitor's own name ("ARZOPA") and connection rather than
/// Windows' display number, which changes whenever a screen is added, removed or switched off.
/// Rectangles are in screen pixels.
/// </summary>
static class Screens
{
    public readonly record struct Px(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    /// <summary>
    /// One screen. <paramref name="Path"/> names the monitor on its connection (it changes if the cable
    /// moves to another port); <paramref name="Name"/> is the monitor's own name, the fallback.
    /// </summary>
    public sealed record Screen(string Path, string Name, Px Bounds, Px Work);

    /// <summary>The screen showing most of this window.</summary>
    public static Screen? Of(IntPtr window) => Describe(MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST), Names());

    /// <summary>The screen remembered earlier, if it is plugged in and on: same connection first, else same monitor name.</summary>
    public static Screen? Find(string path, string name)
    {
        var all = All();
        return all.FirstOrDefault(s => s.Path.Length > 0 && string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
    }

    static List<Screen> All()
    {
        var names = Names();
        var monitors = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) => { monitors.Add(monitor); return true; }, IntPtr.Zero);
        return monitors.Select(m => Describe(m, names)).OfType<Screen>().ToList();
    }

    static Screen? Describe(IntPtr monitor, Dictionary<string, Link> names)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        var (path, name) = names.TryGetValue(info.szDevice, out var known) ? (known.Path, known.Name) : ("", info.szDevice);
        return new Screen(path, name.Length > 0 ? name : info.szDevice, info.rcMonitor, info.rcWork);
    }

    /// <summary>
    /// Keeps HDR off on the screen showing this window, unless it is the main screen. Windows' HDR
    /// shortcut (Win+Alt+B) switches every screen that says it can do HDR, and a small side screen
    /// usually only looks washed out in it. Returns the screen's name when HDR was switched off,
    /// null when there was nothing to do; <paramref name="failed"/> tells when Windows refused.
    /// </summary>
    public static string? KeepHdrOffBeside(IntPtr window, out bool failed)
    {
        failed = false;
        try
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            var monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || (info.dwFlags & MONITORINFOF_PRIMARY) != 0) return null;
            if (!Names().TryGetValue(info.szDevice, out var link)) return null;

            var color = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
            color.header = Header(DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO, Marshal.SizeOf(color), link.Adapter, link.TargetId);
            if (DisplayConfigGetDeviceInfo(ref color) != 0 || (color.value & AdvancedColorEnabled) == 0) return null;

            var off = new DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE { value = 0 };
            off.header = Header(DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE, Marshal.SizeOf(off), link.Adapter, link.TargetId);
            int result = DisplayConfigSetDeviceInfo(ref off);
            if (result != 0) throw new InvalidOperationException($"Windows error {result}");
            return link.Name.Length > 0 ? link.Name : info.szDevice;
        }
        catch (Exception e) when (e is InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
        {
            Log.Write("screen", $"could not switch HDR off on the side screen: {e.Message}");
            failed = true;
            return null;
        }
    }

    /// <summary>A monitor as Windows' display settings know it: connection, own name, and where to ask about it.</summary>
    readonly record struct Link(string Path, string Name, LUID Adapter, uint TargetId);

    /// <summary>Windows' display names (\\.\DISPLAY2) mapped to each monitor's connection and own name.</summary>
    static Dictionary<string, Link> Names()
    {
        var names = new Dictionary<string, Link>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0) return names;
            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return names;
            foreach (var path in paths.Take((int)pathCount))
            {
                var source = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                source.header = Header(DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, Marshal.SizeOf(source), path.sourceInfo.adapterId, path.sourceInfo.id);
                var target = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                target.header = Header(DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, Marshal.SizeOf(target), path.targetInfo.adapterId, path.targetInfo.id);
                if (DisplayConfigGetDeviceInfo(ref source) == 0 && DisplayConfigGetDeviceInfo(ref target) == 0)
                    names[source.viewGdiDeviceName] = new Link(target.monitorDevicePath ?? "", target.monitorFriendlyDeviceName ?? "",
                        path.targetInfo.adapterId, path.targetInfo.id);
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { }
        return names;
    }

    static DISPLAYCONFIG_DEVICE_INFO_HEADER Header(int type, int size, LUID adapter, uint id) =>
        new() { type = type, size = size, adapterId = adapter, id = id };

    // ------------------------------------------------------------------ Windows

    const uint MONITOR_DEFAULTTONEAREST = 2, QDC_ONLY_ACTIVE_PATHS = 2, MONITORINFOF_PRIMARY = 1, AdvancedColorEnabled = 0x2;
    const int DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1, DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2,
              DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9, DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE = 10;

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value, colorEncoding, bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;   // 1 = on, 0 = off
    }

    [DllImport("user32.dll")]
    static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO request);

    [DllImport("user32.dll")]
    static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE request);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public Px rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)] struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] struct DISPLAYCONFIG_RATIONAL { public uint Numerator, Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_PATH_SOURCE_INFO { public LUID adapterId; public uint id, modeInfoIdx, statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id, modeInfoIdx, outputTechnology, rotation, scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_PATH_INFO { public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo; public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo; public uint flags; }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    struct DISPLAYCONFIG_MODE_INFO { [FieldOffset(0)] public uint infoType; }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_DEVICE_INFO_HEADER { public int type, size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint flags, outputTechnology;
        public ushort edidManufactureId, edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }

    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);

    [DllImport("user32.dll")]
    static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DISPLAYCONFIG_PATH_INFO[] paths,
        ref uint modeCount, [Out] DISPLAYCONFIG_MODE_INFO[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME request);

    [DllImport("user32.dll")]
    static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME request);
}
