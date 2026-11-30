using System.Runtime.InteropServices;

namespace Lurkout.Engine;

/// <summary>
/// Mutes and unmutes microphones at the Windows level, through Windows' own audio API.
///
/// Sonar's mic mute only silences apps that record from Sonar's virtual microphone. An app that
/// records from the headset mic directly (Steam voice, many games) skips Sonar and still hears
/// you. Muting the real microphones in Windows closes that gap: no app hears you, whichever
/// microphone it picked. Unmuting restores only the microphones this muted, so a mic you keep
/// muted on purpose stays muted.
/// </summary>
static class Microphones
{
    static readonly object Gate = new();
    static readonly HashSet<string> MutedByUs = new();

    /// <summary>True when every active microphone is muted in Windows (and there is at least one).</summary>
    public static bool AllMuted()
    {
        try
        {
            var mics = Active();
            try { return mics.Count > 0 && mics.All(m => m.Muted); }
            finally { foreach (var m in mics) m.Dispose(); }
        }
        catch (COMException) { return false; }
    }

    /// <summary>Mutes every active microphone, remembering which ones were on.</summary>
    public static void MuteAll()
    {
        lock (Gate)
        {
            var mics = Active();
            try
            {
                foreach (var m in mics.Where(m => !m.Muted))
                {
                    m.SetMuted(true);
                    MutedByUs.Add(m.Id);
                    Log.Write("mic", $"muted in Windows: {m.Name}");
                }
            }
            finally { foreach (var m in mics) m.Dispose(); }
        }
    }

    /// <summary>Unmutes the microphones MuteAll muted. If it knows of none (the app restarted meanwhile), unmutes them all.</summary>
    public static void Unmute()
    {
        lock (Gate)
        {
            var mics = Active();
            try
            {
                bool all = MutedByUs.Count == 0;
                foreach (var m in mics.Where(m => m.Muted && (all || MutedByUs.Contains(m.Id))))
                {
                    m.SetMuted(false);
                    Log.Write("mic", $"unmuted in Windows: {m.Name}");
                }
                MutedByUs.Clear();
            }
            finally { foreach (var m in mics) m.Dispose(); }
        }
    }

    // ------------------------------------------------------------------ Windows' audio API

    sealed class Mic(string id, string name, IAudioEndpointVolume volume) : IDisposable
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public bool Muted => volume.GetMute(out bool m) == 0 && m;

        public void SetMuted(bool muted)
        {
            var context = Guid.Empty;
            Marshal.ThrowExceptionForHR(volume.SetMute(muted, ref context));
        }

        public void Dispose() => Marshal.ReleaseComObject(volume);
    }

    static List<Mic> Active()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        var list = new List<Mic>();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(1 /* capture */, 1 /* active */, out var devices));
            devices.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                if (devices.Item(i, out var device) != 0) continue;
                device.GetId(out var id);
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var volume) != 0) continue;
                list.Add(new Mic(id, NameOf(device), (IAudioEndpointVolume)volume));
                Marshal.ReleaseComObject(device);
            }
            Marshal.ReleaseComObject(devices);
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return list;
    }

    static string NameOf(IMMDevice device)
    {
        if (device.OpenPropertyStore(0, out var store) != 0) return "microphone";
        var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };   // friendly name
        try { return store.GetValue(ref key, out var value) == 0 && value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "microphone" : "microphone"; }
        finally { Marshal.ReleaseComObject(store); }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator;

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid Format; public int Id; }

    [StructLayout(LayoutKind.Explicit)]
    struct PropVariant { [FieldOffset(0)] public short Type; [FieldOffset(8)] public IntPtr Pointer; }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out int count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(int channel, float level, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(int channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(int channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(int channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
}
