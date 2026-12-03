using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace Lurkout.Engine;

/// <summary>
/// The person signed in to this screen, who is not always the account Lurkout runs as.
///
/// On a PC where the person's own account is not an administrator, "Restart as administrator"
/// makes Windows ask for another account's password, and Lurkout then runs as that account.
/// Its user folder is a different one, with no Claude and no Codex in it. Everything that belongs
/// to the person (their Claude and Codex folders, Lurkout's own data) is therefore looked up
/// here, from the Windows session, rather than from the running account.
/// </summary>
static class SignedIn
{
    /// <summary>True when Lurkout runs as a different account than the person signed in.</summary>
    public static readonly bool OtherAccount;

    /// <summary>The person's account, as DOMAIN\name.</summary>
    public static readonly string AccountName;

    public static readonly string Home, LocalAppData, RoamingAppData;

    static readonly string sid = "";

    static SignedIn()
    {
        using var me = WindowsIdentity.GetCurrent();
        AccountName = me.Name;
        Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        try
        {
            // Two ways to learn who is signed in. Windows' session record needs the account name
            // looked up, which can fail for work or Microsoft accounts when the PC is offline;
            // the desktop's own process (Explorer) answers without any lookup.
            var theirs = SessionSid() ?? ShellSid();
            if (theirs is null || me.User is null || theirs.Equals(me.User)) return;   // unknown, or the usual case: one and the same

            using var profile = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{theirs.Value}");
            if (profile?.GetValue("ProfileImagePath") is not string home || !Directory.Exists(home)) return;

            (OtherAccount, AccountName, Home, sid) = (true, NameOf(theirs), home, theirs.Value);
            LocalAppData = Path.Combine(home, "AppData", "Local");
            RoamingAppData = Path.Combine(home, "AppData", "Roaming");
            // The person may have moved these folders; their own registry says where they are.
            using var folders = Registry.Users.OpenSubKey($@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders");
            if (folders?.GetValue("Local AppData") is string local && Directory.Exists(local)) LocalAppData = local;
            if (folders?.GetValue("AppData") is string roaming && Directory.Exists(roaming)) RoamingAppData = roaming;
        }
        catch (SystemException)   // unknown account, registry not readable, and the like
        {
            // Could not tell who is signed in: carry on as the running account, as before.
        }
    }

    /// <summary>One of the person's environment variables, or null when it is not set.</summary>
    public static string? Env(string name)
    {
        if (!OtherAccount) return Environment.GetEnvironmentVariable(name) is { Length: > 0 } own ? own : null;
        try
        {
            // The running account's variables are someone else's; the person's own are in their registry.
            using var key = Registry.Users.OpenSubKey($@"{sid}\Environment");
            if (key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string { Length: > 0 } raw) return null;
            raw = raw.Replace("%USERPROFILE%", Home, StringComparison.OrdinalIgnoreCase)
                     .Replace("%LOCALAPPDATA%", LocalAppData, StringComparison.OrdinalIgnoreCase)
                     .Replace("%APPDATA%", RoamingAppData, StringComparison.OrdinalIgnoreCase);
            return Environment.ExpandEnvironmentVariables(raw);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    /// <summary>The exit code <see cref="Run"/> gives when Windows would not start the program at all.</summary>
    public const int CouldNotStart = -3;

    /// <summary>
    /// Runs a program as the person signed in (not as the account Lurkout runs as), without a
    /// window, and returns its exit code and what it printed. Used for changes that must land in
    /// the person's own settings, such as installing the Claude add-on.
    /// </summary>
    public static (int Code, string Output) Run(string file, string arguments, int timeoutMs)
    {
        IntPtr process = IntPtr.Zero, shellToken = IntPtr.Zero, token = IntPtr.Zero, environment = IntPtr.Zero;
        var started = default(PROCESS_INFORMATION);
        string printed = Path.Combine(LocalAppData, "Lurkout", $"run-{Environment.ProcessId}-{Environment.TickCount64}.txt");
        try
        {
            // The desktop itself (Explorer) runs as the person: borrow its identity.
            var shell = GetShellWindow();
            if (shell == IntPtr.Zero) return (-1, "The Windows desktop was not found.");
            GetWindowThreadProcessId(shell, out uint shellPid);
            process = OpenProcess(PROCESS_QUERY_INFORMATION, false, shellPid);
            if (process == IntPtr.Zero) return Failed("OpenProcess");
            if (!OpenProcessToken(process, TOKEN_DUPLICATE, out shellToken)) return Failed("OpenProcessToken");
            if (!DuplicateTokenEx(shellToken, TOKEN_FOR_START, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out token)) return Failed("DuplicateTokenEx");
            if (!CreateEnvironmentBlock(out environment, token, false)) return Failed("CreateEnvironmentBlock");

            Directory.CreateDirectory(Path.GetDirectoryName(printed)!);
            // Through cmd so that what the program prints lands in a file the person's account can write.
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var line = new StringBuilder($"\"{cmd}\" /d /s /c \"\"{file}\" {arguments} > \"{printed}\" 2>&1\"");
            var info = new STARTUPINFO { lpDesktop = @"winsta0\default", dwFlags = STARTF_USESHOWWINDOW, wShowWindow = SW_HIDE };
            info.cb = Marshal.SizeOf<STARTUPINFO>();
            if (!CreateProcessWithTokenW(token, 0, cmd, line, CREATE_UNICODE_ENVIRONMENT, environment, Home, ref info, out started))
                return Failed("CreateProcessWithTokenW");

            if (WaitForSingleObject(started.hProcess, (uint)timeoutMs) != WAIT_OBJECT_0)
            {
                TerminateProcess(started.hProcess, 1);
                return (-2, "timed out");
            }
            GetExitCodeProcess(started.hProcess, out uint code);
            return ((int)code, ReadPrinted(printed));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (CouldNotStart, e.Message); }
        finally
        {
            if (started.hThread != IntPtr.Zero) CloseHandle(started.hThread);
            if (started.hProcess != IntPtr.Zero) CloseHandle(started.hProcess);
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            if (token != IntPtr.Zero) CloseHandle(token);
            if (shellToken != IntPtr.Zero) CloseHandle(shellToken);
            if (process != IntPtr.Zero) CloseHandle(process);
            try { File.Delete(printed); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        static (int, string) Failed(string step) => (CouldNotStart, $"{step} failed (Windows error {Marshal.GetLastWin32Error()})");
    }

    static string ReadPrinted(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Who this Windows session belongs to, from Windows' own record of the session.</summary>
    static SecurityIdentifier? SessionSid()
    {
        try
        {
            string user = SessionText(WTSUserName), domain = SessionText(WTSDomainName);
            if (user.Length == 0) return null;                 // no one is signed in to this session
            var account = domain.Length > 0 ? new NTAccount(domain, user) : new NTAccount(user);
            return (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        }
        catch (SystemException) { return null; }
    }

    /// <summary>Who the desktop (Explorer) runs as. Null when there is no desktop or it may not be asked.</summary>
    static SecurityIdentifier? ShellSid()
    {
        IntPtr process = IntPtr.Zero, token = IntPtr.Zero;
        try
        {
            var shell = GetShellWindow();
            if (shell == IntPtr.Zero) return null;
            GetWindowThreadProcessId(shell, out uint pid);
            process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero || !OpenProcessToken(process, TOKEN_QUERY, out token)) return null;
            using var identity = new WindowsIdentity(token);
            return identity.User;
        }
        catch (SystemException) { return null; }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }

    static string NameOf(SecurityIdentifier account)
    {
        try { return account.Translate(typeof(NTAccount)).Value; }
        catch (SystemException)
        {
            string user = SessionText(WTSUserName), domain = SessionText(WTSDomainName);
            return user.Length == 0 ? account.Value : domain.Length > 0 ? $@"{domain}\{user}" : user;
        }
    }

    static string SessionText(int what)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, WTS_CURRENT_SESSION, what, out var buffer, out _)) return "";
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { WTSFreeMemory(buffer); }
    }

    // ------------------------------------------------------------------ Windows

    const int WTS_CURRENT_SESSION = -1, WTSUserName = 5, WTSDomainName = 7;
    const uint PROCESS_QUERY_INFORMATION = 0x0400, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_DUPLICATE = 0x0002, TOKEN_QUERY = 0x0008;
    const uint TOKEN_FOR_START = 0x0001 | 0x0002 | 0x0008 | 0x0080 | 0x0100;   // assign primary, duplicate, query, adjust default, adjust session
    const int SecurityImpersonation = 2, TokenPrimary = 1;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x0400, WAIT_OBJECT_0 = 0;
    const int STARTF_USESHOWWINDOW = 0x1;
    const short SW_HIDE = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("user32.dll")]
    static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);

    [DllImport("userenv.dll", SetLastError = true)]
    static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll")]
    static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string? application, StringBuilder commandLine,
        uint creationFlags, IntPtr environment, string? directory, ref STARTUPINFO startup, out PROCESS_INFORMATION started);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll")]
    static extern bool TerminateProcess(IntPtr process, uint code);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
}
