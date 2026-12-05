using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurkout.Engine;

enum CheckState { Ready, NeedsAction, NotInstalled }

/// <summary>One line of the Setup card: what it is, whether it is ready, and the fix if there is one.</summary>
sealed record Check(string Key, string Name, CheckState State, string Detail, string? Action);

/// <summary>
/// What Lurkout needs on a PC, checked on the spot, and the fixes it can apply. Nothing here runs
/// on its own: every change happens because the person pressed its button on the Setup card.
/// </summary>
static class Setup
{
    public const string TaskName = "Lurkout";
    // The folders of the person signed in, which are not the running account's when Windows
    // asked for another account's password to give Lurkout administrator rights (see SignedIn).
    static readonly string Home = SignedIn.Home;

    /// <summary>Claude's settings folder: ~/.claude, unless CLAUDE_CONFIG_DIR moves it.</summary>
    static string ClaudeFolder => SignedIn.Env("CLAUDE_CONFIG_DIR") ?? Path.Combine(Home, ".claude");

    /// <summary>Codex's folder: ~/.codex, unless CODEX_HOME moves it.</summary>
    public static string CodexFolder => SignedIn.Env("CODEX_HOME") ?? Path.Combine(Home, ".codex");

    public static readonly string DataFolder = Path.Combine(SignedIn.LocalAppData, "Lurkout");
    static string SettingsPath => Path.Combine(DataFolder, "settings.json");

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Lurkout.exe");

    // ------------------------------------------------------------------ the checks

    public static IReadOnlyList<Check> Run()
    {
        bool admin = IsAdmin();
        string? taskCommand = StartupCommand();
        bool startup = taskCommand is not null;
        bool startupHere = startup && string.Equals(Path.GetFullPath(taskCommand!), ExePath, StringComparison.OrdinalIgnoreCase);
        string? claudeCli = FindClaudeCli();
        bool claudeHere = Directory.Exists(ClaudeFolder) || claudeCli is not null || ClaudeDesktopHere();
        return
        [
            admin
                ? new Check("admin", "Administrator rights", CheckState.Ready, "On. CPU temperature and power can be read.", null)
                : new Check("admin", "Administrator rights", CheckState.NeedsAction, "Off. Windows only shares CPU temperature and power with administrator rights.", "Restart as administrator"),
            startupHere
                ? new Check("startup", "Start with Windows", CheckState.Ready, "On. Lurkout opens at sign-in, with administrator rights, without asking.", "Turn off")
                : startup
                    ? new Check("startup", "Start with Windows", CheckState.NeedsAction, $"On, but for a copy in another folder ({Path.GetDirectoryName(taskCommand)}).", "Use this copy")
                    : new Check("startup", "Start with Windows", CheckState.NeedsAction, "Off. Opens Lurkout at sign-in with administrator rights, without a prompt each time.", "Turn on"),
            PawnIoInstaller.Installed()
                ? new Check("pawnio", "CPU temperature driver", CheckState.Ready, "PawnIO is installed.", null)
                : new Check("pawnio", "CPU temperature driver", CheckState.NeedsAction,
                    "Not installed. PawnIO is the signed driver tools like this use to read CPU temperature. Install downloads it from its official page.", "Install"),
            FrameRate.CounterPath is { } counter
                ? new Check("presentmon", "Frame counter", CheckState.Ready, Path.GetDirectoryName(counter) == Path.Combine(AppContext.BaseDirectory, "tools") ? "PresentMon is included." : "Using PresentMon from CapFrameX.", null)
                : new Check("presentmon", "Frame counter", CheckState.NeedsAction, "PresentMon is missing from the tools folder, so frame rate can't be measured.", null),
            !claudeHere
                ? new Check("claude", "Claude", CheckState.NotInstalled, "Claude Code is not installed.", null)
                : ClaudeConnected()
                    ? new Check("claude", "Claude", CheckState.Ready, "Connected. Sessions and limits come from the Lurkout add-on.", null)
                    : new Check("claude", "Claude", CheckState.NeedsAction,
                        claudeCli is null ? "Claude is here, but Claude Code's program was not found to install the add-on. Open Claude Code once (the Code tab in the Claude app), then come back."
                                          : "Not connected. Installs the small Lurkout add-on in Claude, which reports sessions and limits to Lurkout.",
                        claudeCli is null ? null : "Connect"),
            Directory.Exists(CodexFolder)
                ? new Check("codex", "Codex", CheckState.Ready, "Found. Nothing to set up: Lurkout reads Codex's own files.", null)
                : CodexAppHere()
                    ? new Check("codex", "Codex", CheckState.Ready, "Installed, not used yet. Its sessions appear here once you start one.", null)
                    : new Check("codex", "Codex", CheckState.NotInstalled, "Codex is not installed.", null),
            Sonar.Installed
                ? new Check("sonar", "SteelSeries Sonar", CheckState.Ready, "Found. The Audio tile controls its mixer.", null)
                : new Check("sonar", "SteelSeries Sonar", CheckState.NotInstalled, "Not installed. The Audio tile needs it for now.", null),
        ];
    }

    public static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static bool ClaudeInstalled() => Directory.Exists(ClaudeFolder) || FindClaudeCli() is not null || ClaudeDesktopHere();

    public static bool CodexInstalled() => Directory.Exists(CodexFolder) || CodexAppHere();

    /// <summary>Whether the Lurkout add-on is switched on in the person's Claude settings.</summary>
    public static bool ClaudeConnected()
    {
        try
        {
            var path = Path.Combine(ClaudeFolder, "settings.json");
            if (!File.Exists(path)) return false;
            var plugins = JsonNode.Parse(File.ReadAllText(path))?["enabledPlugins"]?.AsObject();
            return plugins is not null && plugins.Any(p => p.Key.StartsWith("lurkout-bridge@", StringComparison.Ordinal) && p.Value?.GetValue<bool>() == true);
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>Claude Code's command-line program: on PATH, the standalone install, or the copy the desktop app keeps.</summary>
    static string? FindClaudeCli()
    {
        if (OnPath("claude.exe", "claude.cmd") is { } onPath) return onPath;

        // The usual places each way of installing Claude Code puts it, for when PATH does not have it
        // (PATH only changes for programs started after the install, and Lurkout may be older).
        string[] known =
        [
            Path.Combine(Home, ".local", "bin", "claude.exe"),                                      // Anthropic's own installer
            Path.Combine(SignedIn.LocalAppData, "Microsoft", "WinGet", "Links", "claude.exe"),      // winget
            Path.Combine(SignedIn.RoamingAppData, "npm", "claude.cmd"),                             // npm install -g
            Path.Combine(ClaudeFolder, "local", "node_modules", ".bin", "claude.cmd"),              // the older "local" install
            Path.Combine(Home, ".bun", "bin", "claude.exe"),                                        // bun
        ];
        if (known.FirstOrDefault(File.Exists) is { } found) return found;

        // The copy the desktop app keeps for itself, newest version first.
        try
        {
            return ClaudeDesktopData()
                .Select(data => new DirectoryInfo(Path.Combine(data, "claude-code")))
                .Where(dir => dir.Exists)
                .SelectMany(dir => dir.EnumerateFiles("claude.exe", SearchOption.AllDirectories))
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Where the Claude desktop app keeps its data: the ordinary install, and the Microsoft Store
    /// kind, which Windows gives a private copy of the same folder under Packages.
    /// </summary>
    static IEnumerable<string> ClaudeDesktopData()
    {
        var folders = new List<string> { Path.Combine(SignedIn.RoamingAppData, "Claude") };
        try
        {
            var packages = Path.Combine(SignedIn.LocalAppData, "Packages");
            if (Directory.Exists(packages))
                foreach (var package in Directory.EnumerateDirectories(packages, "*Claude*"))
                    folders.Add(Path.Combine(package, "LocalCache", "Roaming", "Claude"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return folders.Where(Directory.Exists);
    }

    /// <summary>The Claude desktop app is on this PC, even if Claude Code has never been opened in it.</summary>
    static bool ClaudeDesktopHere() =>
        Directory.Exists(Path.Combine(SignedIn.LocalAppData, "AnthropicClaude")) || ClaudeDesktopData().Any();

    /// <summary>The Codex app or command-line program is on this PC, even if it has never been used (so has no folder yet).</summary>
    static bool CodexAppHere()
    {
        if (OnPath("codex.exe", "codex.cmd") is not null) return true;
        if (File.Exists(Path.Combine(SignedIn.RoamingAppData, "npm", "codex.cmd"))) return true;
        try
        {
            var packages = Path.Combine(SignedIn.LocalAppData, "Packages");
            return Directory.Exists(packages) && Directory.EnumerateDirectories(packages, "OpenAI.Codex*").Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The first of these program names found on PATH: the running account's, then the person's own when that is someone else.</summary>
    static string? OnPath(params string[] names)
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "") + Path.PathSeparator + (SignedIn.OtherAccount ? SignedIn.Env("Path") ?? "" : "");
        foreach (var dir in paths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var name in names)
            {
                try { if (File.Exists(Path.Combine(dir.Trim('"'), name))) return Path.Combine(dir.Trim('"'), name); }
                catch (ArgumentException) { }   // a PATH entry that is not a usable folder name
            }
        return null;
    }

    /// <summary>The add-on's catalog folder: next to Lurkout.exe when installed, or the project's when run from a build.</summary>
    static string? IntegrationsFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var catalog = Path.Combine(dir.FullName, "integrations", ".claude-plugin", "marketplace.json");
            if (File.Exists(catalog)) return Path.Combine(dir.FullName, "integrations");
        }
        return null;
    }

    // ------------------------------------------------------------------ the fixes (each one starts from a button)

    /// <summary>
    /// Starts a fresh copy, which takes over from this one, so newly installed parts (a driver)
    /// are picked up. Keeps administrator rights when this copy has them; asks Windows otherwise.
    /// </summary>
    public static bool RestartLurkout()
    {
        if (!IsAdmin()) return RestartAsAdmin();
        try
        {
            Process.Start(new ProcessStartInfo(ExePath, $"--replace {Environment.ProcessId}") { UseShellExecute = false });
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Starts a second copy with administrator rights (Windows asks), and reports whether it started.</summary>
    public static bool RestartAsAdmin()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ExePath, $"--replace {Environment.ProcessId}") { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }   // the person said no
    }

    /// <summary>The program the sign-in task opens, or null when there is no task.</summary>
    public static string? StartupCommand()
    {
        // Asked through Windows' Task Scheduler interface rather than schtasks, whose printed
        // output mangles folder names with accents. Late-bound calls keep this light: no
        // generated interop and no dynamic-language machinery loaded for one question.
        object? service = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;
            service = Activator.CreateInstance(type)!;
            Call(service, "Connect");
            var folder = Call(service, "GetFolder", "\\")!;
            var task = Call(folder, "GetTask", TaskName)!;
            var xml = (string)task.GetType().InvokeMember("Xml", System.Reflection.BindingFlags.GetProperty, null, task, null)!;
            var m = System.Text.RegularExpressions.Regex.Match(xml, "<Command>([^<]+)</Command>");
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value.Trim().Trim('"')) : null;
        }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or System.Runtime.InteropServices.COMException
                                      or IOException or UnauthorizedAccessException or MissingMethodException)
        {
            return null;   // no such task (or not allowed to read it)
        }
        finally
        {
            if (service is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(service);
        }

        static object? Call(object target, string method, params object[] args) =>
            target.GetType().InvokeMember(method, System.Reflection.BindingFlags.InvokeMethod, null, target, args);
    }

    /// <summary>
    /// A sign-in task that opens Lurkout with administrator rights without prompting. Unlike Windows'
    /// defaults it also runs on battery, never times out, and runs at normal priority.
    /// Creating or removing it needs administrator rights, so Windows asks once if Lurkout lacks them.
    /// </summary>
    public static bool SetStartWithWindows(bool on)
    {
        if (!on) return RunHidden("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F", elevated: !IsAdmin()) == 0;

        // The person signed in, so the task opens Lurkout at their sign-in and not at the administrator's.
        string user = SignedIn.AccountName;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Opens Lurkout, the side-screen panel, when you sign in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{System.Security.SecurityElement.Escape(user)}</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{System.Security.SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{System.Security.SecurityElement.Escape(ExePath)}</Command><WorkingDirectory>{System.Security.SecurityElement.Escape(AppContext.BaseDirectory)}</WorkingDirectory></Exec></Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), "lurkout-task.xml");
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        try { return RunHidden("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", elevated: !IsAdmin()) == 0; }
        finally { try { File.Delete(file); } catch (IOException) { } }
    }

    public static void OpenPawnIoSite() => Process.Start(new ProcessStartInfo("https://pawnio.eu/") { UseShellExecute = true });

    /// <summary>
    /// Installs the Lurkout add-on in Claude. The add-on is first copied to Lurkout's own data folder,
    /// so Claude keeps finding it if this folder is moved or deleted; then Claude is told about that
    /// catalog and installs the add-on from it, for this Windows user only.
    /// </summary>
    public static (bool Ok, string Message) ConnectClaude()
    {
        var cli = FindClaudeCli();
        var shipped = IntegrationsFolder();
        if (cli is null) return (false, "Claude's command-line program was not found.");
        if (shipped is null) return (false, "The add-on is missing from Lurkout's folder.");
        var catalog = Path.Combine(DataFolder, "integrations");
        try { CopyFolder(shipped, catalog); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, $"Could not copy the add-on: {e.Message}"); }

        // Claude keeps its add-ons per Windows account, so this must run as the person signed in:
        // run as the administrator account it would install into that account's Claude instead.
        (int, string) Claude(string arguments)
        {
            if (!SignedIn.OtherAccount) return RunCapture(cli, arguments);
            var asPerson = SignedIn.Run(cli, arguments, 60_000);
            if (asPerson.Code != SignedIn.CouldNotStart) return asPerson;
            // Windows would not start it as the person (its "Secondary Logon" service can be switched
            // off). Second best: run it as this account, pointed at the person's folders.
            Log.Write("setup", $"could not run Claude as {SignedIn.AccountName} ({Short(asPerson.Output)}); running it with their folders instead");
            return RunCapture(cli, arguments, new()
            {
                ["USERPROFILE"] = SignedIn.Home,
                ["HOME"] = SignedIn.Home,
                ["APPDATA"] = SignedIn.RoamingAppData,
                ["LOCALAPPDATA"] = SignedIn.LocalAppData,
                ["CLAUDE_CONFIG_DIR"] = ClaudeFolder,
            });
        }
        var (added, addOut) = Claude($"plugin marketplace add \"{catalog}\"");   // fails harmlessly if already added
        var (installed, installOut) = Claude("plugin install lurkout-bridge@lurkout --scope user");
        Log.Write("setup", $"connect Claude: catalog {added} ({Short(addOut)}), install {installed} ({Short(installOut)})");
        return ClaudeConnected()
            ? (true, "Claude connected. Sessions started from now on report to Lurkout.")
            : (false, "Claude did not confirm the add-on. Details are in lurkout.log.");
    }

    static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true);
    }

    /// <summary>Runs a program without a window and returns its exit code and what it printed.</summary>
    static (int Code, string Output) RunCapture(string file, string arguments, Dictionary<string, string>? environment = null)
    {
        try
        {
            var info = new ProcessStartInfo(file, arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            if (environment is not null)
                foreach (var (name, value) in environment) info.Environment[name] = value;
            using var p = Process.Start(info);
            if (p is null) return (-1, "");
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60_000))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (-2, "timed out");
            }
            return (p.ExitCode, output.Result + errors.Result);
        }
        catch (System.ComponentModel.Win32Exception e) { return (-3, e.Message); }
    }

    static int RunHidden(string file, string arguments, bool elevated)
    {
        try
        {
            var info = new ProcessStartInfo(file, arguments) { CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = elevated };
            if (elevated) info.Verb = "runas";
            using var p = Process.Start(info);
            if (p is null) return -1;
            return p.WaitForExit(30_000) ? p.ExitCode : -2;
        }
        catch (System.ComponentModel.Win32Exception) { return -3; }   // not found, or the person declined the prompt
    }

    // ------------------------------------------------------------------ first start

    /// <summary>What Lurkout remembers between starts. Missing fields read as false (or nothing).</summary>
    sealed record Settings(bool SetupSeen = false, bool TrayTipShown = false, PanelPlace? Place = null);

    static Settings LoadSettings()
    {
        try { return File.Exists(SettingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new() : new(); }
        catch (Exception e) when (e is IOException or JsonException) { return new(); }
    }

    static void SaveSettings(Settings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
        }
        catch (IOException) { }
    }

    public static bool SetupSeen() => LoadSettings().SetupSeen;

    public static void MarkSetupSeen() => SaveSettings(LoadSettings() with { SetupSeen = true });

    /// <summary>Whether the "still running in the tray" notice has been shown once already.</summary>
    public static bool TrayTipShown() => LoadSettings().TrayTipShown;

    public static void MarkTrayTipShown() => SaveSettings(LoadSettings() with { TrayTipShown = true });

    /// <summary>Where the panel was left, or null before it was ever moved or made full screen.</summary>
    public static PanelPlace? Place() => LoadSettings().Place;

    /// <summary>Remembers where the panel is. Writes only when that changed.</summary>
    public static void SavePlace(PanelPlace place)
    {
        var settings = LoadSettings();
        if (settings.Place != place) SaveSettings(settings with { Place = place });
    }
}

/// <summary>
/// Where the panel was left: the screen (see <see cref="Screens"/>), whether it was full screen, and
/// the ordinary window's spot and size in pixels, counted from that screen's top-left corner.
/// </summary>
sealed record PanelPlace(string ScreenPath, string ScreenName, bool FullScreen, int X, int Y, int Width, int Height);
