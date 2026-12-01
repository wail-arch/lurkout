using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Lurkout.Ui;

/// <summary>
/// Lurkout's icon in the notification area, by the clock (or behind its ^ arrow). It carries a
/// red badge while the mic is muted, shows temperatures and the mic on hover, brings the panel
/// back on a left click, and opens a small menu on a right click. Windows draws all of it
/// (Shell_NotifyIcon and a native menu), so it costs next to nothing.
/// </summary>
sealed class TrayIcon : IDisposable
{
    /// <summary>The message Windows sends the panel's window about clicks on the icon.</summary>
    public const int CallbackMessage = 0x8000 + 1;   // WM_APP + 1

    const int IconId = 1, CmdShow = 1, CmdMic = 2, CmdSetup = 3, CmdQuit = 4;
    static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    public Action? ShowPanel, HidePanel, ToggleMic, OpenSetup, Quit;
    public Func<bool>? PanelShowing;

    /// <summary>The mic shortcut as text, shown in the menu; null when Windows refused it.</summary>
    public string? Shortcut { get; set; }

    /// <summary>Whether the icon is in the notification area. Without it, closing the window quits.</summary>
    public bool Added { get; private set; }

    IntPtr window, normalIcon, mutedIcon;
    bool micMuted;
    string tip = "Lurkout";

    public void Attach(IntPtr hwnd)
    {
        window = hwnd;
        int size = Math.Max(16, (int)Math.Round(16 * GetDpiForSystem() / 96.0));
        normalIcon = LoadIcon("lurkout.ico", size);
        mutedIcon = LoadIcon("lurkout-muted.ico", size);
        UseDarkMenus();
        Add();
    }

    /// <summary>Updates the hover text and the badge; does nothing when neither changed.</summary>
    public void Show(string text, bool muted)
    {
        if (text.Length > 127) text = text[..127];
        if (text == tip && muted == micMuted) return;
        (tip, micMuted) = (text, muted);
        if (!Added) return;
        var data = Data(NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>A quiet one-off notice from the icon (Windows shows it as a notification).</summary>
    public void Notify(string title, string text)
    {
        if (!Added) return;
        var data = Data(NIF_INFO);
        data.szInfoTitle = title;
        data.szInfo = text;
        data.dwInfoFlags = NIIF_NONE | NIIF_NOSOUND;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>Called from the window's message hook. True when the message was the icon's.</summary>
    public bool Handle(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == TaskbarCreated && TaskbarCreated != 0)
        {
            Add();   // Explorer restarted and forgot every icon
            return false;
        }
        if (msg != CallbackMessage) return false;
        switch ((int)(lParam.ToInt64() & 0xFFFF))
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
                ShowPanel?.Invoke();
                break;
            case WM_CONTEXTMENU:
                long anchor = wParam.ToInt64();
                ShowMenu((short)(anchor & 0xFFFF), (short)((anchor >> 16) & 0xFFFF));
                break;
        }
        return true;
    }

    public void Dispose()
    {
        if (Added)
        {
            var data = Data(0);
            Shell_NotifyIcon(NIM_DELETE, ref data);
            Added = false;
        }
        if (normalIcon != IntPtr.Zero) DestroyIcon(normalIcon);
        if (mutedIcon != IntPtr.Zero) DestroyIcon(mutedIcon);
        normalIcon = mutedIcon = IntPtr.Zero;
    }

    void Add()
    {
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (!Added) { Engine.Log.Write("tray", "Windows did not add the icon"); return; }
        data.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, ref data);
    }

    void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        try
        {
            bool showing = PanelShowing?.Invoke() ?? true;
            AppendMenu(menu, MF_STRING, CmdShow, showing ? "Hide panel" : "Show panel");
            AppendMenu(menu, MF_STRING, CmdMic, (micMuted ? "Unmute mic" : "Mute mic") + (Shortcut is { } keys ? "\t" + keys : ""));
            AppendMenu(menu, MF_STRING, CmdSetup, "Setup");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, CmdQuit, "Quit Lurkout");
            SetMenuDefaultItem(menu, CmdShow, 0);

            // Windows' rule for menus from a tray icon: the owner must be in front while it is
            // open, or the menu does not close when you click elsewhere.
            SetForegroundWindow(window);
            int command = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN | TPM_RIGHTALIGN, x, y, window, IntPtr.Zero);
            PostMessage(window, 0, IntPtr.Zero, IntPtr.Zero);   // WM_NULL, the other half of that rule

            switch (command)
            {
                case CmdShow: (showing ? HidePanel : ShowPanel)?.Invoke(); break;
                case CmdMic: ToggleMic?.Invoke(); break;
                case CmdSetup: OpenSetup?.Invoke(); break;
                case CmdQuit: Quit?.Invoke(); break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    NotifyIconData Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = window,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = micMuted ? mutedIcon : normalIcon,
        szTip = tip,
        szInfo = "",
        szInfoTitle = "",
    };

    /// <summary>Makes a Windows icon from the PNG of the right size inside one of the app's .ico files.</summary>
    static IntPtr LoadIcon(string name, int size)
    {
        var resource = Application.GetResourceStream(new Uri($"pack://application:,,,/{name}"));
        if (resource is null) return IntPtr.Zero;
        byte[] ico;
        using (var stream = resource.Stream)
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            ico = copy.ToArray();
        }

        // The directory: 6-byte header, then 16 bytes per image (width, height, ..., size, offset).
        int count = BitConverter.ToUInt16(ico, 4), best = -1, bestWidth = int.MaxValue, largest = -1, largestWidth = 0;
        for (int i = 0; i < count; i++)
        {
            int width = ico[6 + 16 * i] == 0 ? 256 : ico[6 + 16 * i];
            if (width >= size && width < bestWidth) (best, bestWidth) = (i, width);
            if (width > largestWidth) (largest, largestWidth) = (i, width);
        }
        int entry = 6 + 16 * (best >= 0 ? best : largest);
        int length = BitConverter.ToInt32(ico, entry + 8), offset = BitConverter.ToInt32(ico, entry + 12);
        return CreateIconFromResourceEx(ico.AsSpan(offset, length).ToArray(), length, true, 0x00030000, size, size, 0);
    }

    /// <summary>Asks Windows for dark menus to match the panel (Windows 10 1903 and later).</summary>
    static void UseDarkMenus()
    {
        if (Environment.OSVersion.Version.Build < 18362) return;
        try
        {
            SetPreferredAppMode(2);   // force dark
            FlushMenuThemes();
        }
        catch (EntryPointNotFoundException) { }
    }

    // ------------------------------------------------------------------ Windows

    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4, NOTIFYICON_VERSION_4 = 4;
    const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    const int NIIF_NONE = 0, NIIF_NOSOUND = 0x10;
    const int NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401, WM_CONTEXTMENU = 0x7B;
    const int MF_STRING = 0, MF_SEPARATOR = 0x800;
    const int TPM_RIGHTBUTTON = 0x2, TPM_RIGHTALIGN = 0x8, TPM_BOTTOMALIGN = 0x20, TPM_NONOTIFY = 0x80, TPM_RETURNCMD = 0x100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    static extern IntPtr CreateIconFromResourceEx(byte[] data, int size, bool icon, int version, int width, int height, int flags);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    static extern bool AppendMenu(IntPtr menu, int flags, int id, string? text);

    [DllImport("user32.dll")]
    static extern bool SetMenuDefaultItem(IntPtr menu, int item, int byPosition);

    [DllImport("user32.dll")]
    static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll")]
    static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr window, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    static extern int SetPreferredAppMode(int mode);

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    static extern void FlushMenuThemes();
}
