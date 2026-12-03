using System.IO;
using System.Text;
using System.Text.Json;

namespace Lurkout.Engine;

/// <summary>
/// Follows Codex sessions from the files Codex itself writes (~/.codex/sessions/**/rollout-*.jsonl).
/// Nothing is configured in Codex and nothing is sent anywhere: this only reads.
///
/// Every few seconds it reads what was added to each recent file since last time, so even a
/// 60 MB session costs almost nothing. From that it knows whether a turn is running, the step,
/// how full the context is, and the 5-hour and weekly limits Codex last received.
/// Codex's own helper sessions (reviews, sub-agents) are left out.
/// </summary>
sealed class CodexWatcher : IDisposable
{
    /// <summary>A request to run outside the sandbox with no result after this long is treated as waiting for you.</summary>
    static readonly TimeSpan ApprovalWait = TimeSpan.FromSeconds(6);   // Codex's automatic reviewer often answers within a few seconds
    static readonly TimeSpan Recent = TimeSpan.FromHours(2);
    const int FirstRead = 512 * 1024;

    public event Action<IReadOnlyList<AgentSession>, LimitWindow?, LimitWindow?, DateTime?>? Changed;

    // LURKOUT_CODEX_HOME points at another folder laid out like ~/.codex, for replaying recorded sessions in tests.
    // Otherwise the Codex folder of the person signed in, even when Lurkout runs as another (administrator) account.
    readonly string root = Environment.GetEnvironmentVariable("LURKOUT_CODEX_HOME") is { Length: > 0 } test ? test : Setup.CodexFolder;
    readonly Dictionary<string, Track> tracks = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> titles = new();
    readonly CancellationTokenSource stop = new();
    long titlesLength = -1;
    LimitWindow? fiveHour, weekly;
    DateTime limitsAt;

    sealed class Track
    {
        public long Position;
        public string Id = "", Cwd = "", Step = "", PendingCall = "", PendingStep = "";
        public bool Helper;
        public DateTime Started, Completed, PendingSince, StateSince, LastWrite;
        public AgentState LastState = AgentState.Done;
        public double? Context;
    }

    public void Start() => _ = Task.Run(Loop);

    public void Dispose() => stop.Cancel();

    async Task Loop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try { Scan(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Write("codex", $"{e.GetType().Name}: {e.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    void Scan()
    {
        var sessionsDir = Path.Combine(root, "sessions");
        if (!Directory.Exists(sessionsDir)) { Changed?.Invoke([], null, null, null); return; }
        ReadTitles();
        if (!seeded) SeedLimits(sessionsDir);

        var now = DateTime.UtcNow;
        foreach (var path in Directory.EnumerateFiles(sessionsDir, "rollout-*.jsonl", SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            if (now - info.LastWriteTimeUtc > Recent) continue;
            if (!tracks.TryGetValue(path, out var track))
            {
                track = new Track { Position = Math.Max(0, info.Length - FirstRead), StateSince = info.LastWriteTimeUtc };
                var name = Path.GetFileNameWithoutExtension(path);
                track.Id = name.Length >= 36 ? name[^36..] : name;
                tracks[path] = track;
            }
            track.LastWrite = info.LastWriteTimeUtc;
            if (info.Length != track.Position) ReadNew(path, track, info.Length);
        }
        foreach (var gone in tracks.Where(t => now - t.Value.LastWrite > Recent).Select(t => t.Key).ToList()) tracks.Remove(gone);

        var sessions = new List<AgentSession>();
        foreach (var t in tracks.Values.Where(t => !t.Helper))
        {
            bool running = t.Started > t.Completed;
            bool waiting = running && t.PendingCall.Length > 0 && now - t.PendingSince > ApprovalWait;
            bool silent = running && now - t.LastWrite > TimeSpan.FromMinutes(10);   // probably stopped without saying so
            var state = waiting ? AgentState.NeedsYou : silent ? AgentState.Quiet : running ? AgentState.Working : AgentState.Done;
            if (state != t.LastState) { t.LastState = state; t.StateSince = waiting ? t.PendingSince : now; }
            string step = waiting ? t.PendingStep : state == AgentState.Done ? "Finished" : t.Step;
            string project = titles.TryGetValue(t.Id, out var title) && title.Length > 0 ? title : FolderName(t.Cwd);
            sessions.Add(new AgentSession("codex:" + t.Id, "Codex", Clip(project, 60), state, Clip(step, 120), t.StateSince, t.LastWrite, t.Context));
        }

        // A window whose reset time has passed is shown as reset by the Usage tile, not as its old figure.
        Changed?.Invoke(sessions, fiveHour, weekly, fiveHour is null && weekly is null ? null : limitsAt);
    }

    bool seeded;

    /// <summary>
    /// The limits from the newest Codex file, however old: the weekly window is still meaningful
    /// days later. That session is not listed unless it is recent.
    /// </summary>
    void SeedLimits(string sessionsDir)
    {
        seeded = true;
        var newest = new DirectoryInfo(sessionsDir).EnumerateFiles("rollout-*.jsonl", SearchOption.AllDirectories)
            .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        if (newest is null) return;
        var scratch = new Track { Position = Math.Max(0, newest.Length - FirstRead) };
        ReadNew(newest.FullName, scratch, newest.Length);
    }

    void ReadNew(string path, Track track, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (length < track.Position) track.Position = 0;           // the file was rewritten
        stream.Seek(track.Position, SeekOrigin.Begin);
        var bytes = new byte[length - track.Position];
        int read = 0;
        while (read < bytes.Length) { int n = stream.Read(bytes, read, bytes.Length - read); if (n == 0) break; read += n; }

        // Only whole lines: a line Codex is still writing is read next time.
        int end = Array.LastIndexOf(bytes, (byte)'\n', Math.Max(0, read - 1));
        if (end < 0) return;
        int start = 0;
        if (track.Position > 0 && track.Started == default && track.Completed == default && track.Step.Length == 0)
        {
            int first = Array.IndexOf(bytes, (byte)'\n');            // first read began mid-line
            start = first < 0 ? end + 1 : first + 1;
        }
        foreach (var line in Encoding.UTF8.GetString(bytes, start, end + 1 - start).Split('\n'))
            if (line.Length > 1) Apply(track, line);
        track.Position += end + 1;
    }

    void Apply(Track t, string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return; }
        using (doc)
        {
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
            string type = Str(o, "type"), kind = Str(p, "type");
            var at = o.TryGetProperty("timestamp", out var ts) && ts.TryGetDateTime(out var when) ? when.ToUniversalTime() : DateTime.UtcNow;

            if (type == "session_meta")
            {
                if (Str(p, "id") is { Length: > 0 } id) t.Id = id;
                if (Str(p, "cwd") is { Length: > 0 } cwd) t.Cwd = cwd;
                t.Helper = p.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _);
            }
            else if (type == "turn_context" && Str(p, "cwd") is { Length: > 0 } cwd) t.Cwd = cwd;
            else if (type == "event_msg" && kind == "task_started") { t.Started = at; t.Step = "Thinking"; t.PendingCall = ""; }
            else if (type == "event_msg" && kind == "task_complete") { t.Completed = at; t.PendingCall = ""; }
            else if (type == "event_msg" && kind == "token_count")
            {
                if (p.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                    && info.TryGetProperty("last_token_usage", out var last) && Num(info, "model_context_window") is > 0 and var window)
                    t.Context = Math.Clamp(Num(last, "total_tokens") / window * 100, 0, 100);
                if (p.TryGetProperty("rate_limits", out var limits) && limits.ValueKind == JsonValueKind.Object && at >= limitsAt)
                {
                    LimitWindow? Window(string name) => limits.TryGetProperty(name, out var w) && w.ValueKind == JsonValueKind.Object
                        ? new LimitWindow(Num(w, "used_percent"), Num(w, "resets_at") is > 0 and var r ? DateTimeOffset.FromUnixTimeSeconds((long)r).UtcDateTime : null)
                        : null;
                    fiveHour = Window("primary") ?? fiveHour;
                    weekly = Window("secondary") ?? weekly;
                    limitsAt = at;
                }
            }
            else if (type == "response_item" && kind is "function_call" or "custom_tool_call")
            {
                var (step, escalated, reason) = Describe(Str(p, "name"), Str(p, "arguments") is { Length: > 0 } a ? a : Str(p, "input"));
                t.Step = step;
                if (escalated)
                {
                    t.PendingCall = Str(p, "call_id");
                    t.PendingSince = at;
                    t.PendingStep = reason.Length > 0 ? reason : "Asks to " + char.ToLowerInvariant(step[0]) + step[1..];
                }
            }
            else if (type == "response_item" && kind is "function_call_output" or "custom_tool_call_output" && Str(p, "call_id") == t.PendingCall)
                t.PendingCall = "";
            else if (type == "response_item" && kind == "web_search_call") t.Step = "Search the web";
        }
    }

    /// <summary>A few words for a Codex step, whether it needs the person's approval, and Codex's own reason when it does.</summary>
    static (string Step, bool Escalated, string Reason) Describe(string tool, string arguments)
    {
        string command = "", reason = "";
        bool escalated = false;
        if (!arguments.StartsWith('{'))
        {
            // The Codex app's "code" tool: a small script whose shell calls carry the same flag and
            // reason inside the script text, e.g. tools.exec_command({ ..., sandbox_permissions:
            // "require_escalated", justification: "May I create …?" }).
            escalated = arguments.Contains("require_escalated", StringComparison.Ordinal);
            var match = System.Text.RegularExpressions.Regex.Match(arguments, "justification[\"']?\\s*:\\s*[\"'`]([^\"'`]{1,200})");
            if (match.Success) reason = match.Groups[1].Value;
        }
        else
        {
            try
            {
                using var a = JsonDocument.Parse(arguments);
                var r = a.RootElement;
                command = Str(r, "command") is { Length: > 0 } c ? c : Str(r, "cmd");
                escalated = Str(r, "sandbox_permissions") == "require_escalated";
                reason = Str(r, "justification");
            }
            catch (JsonException) { }
        }
        string word = command.TrimStart().Split([' ', '\n', '\r', '\t'], 2)[0].Trim('"', '\'', '&', '(');
        string step = tool switch
        {
            "shell_command" or "exec_command" or "shell" => word.Length > 0 && !word.StartsWith('$') ? $"Run {word}" : "Run a command",
            "exec" or "js" => "Run code",
            "update_plan" => "Update its plan",
            "apply_patch" => "Edit files",
            _ => tool.TrimStart('_').Replace('_', ' ') is { Length: > 0 } t ? char.ToUpperInvariant(t[0]) + t[1..] : "Work",
        };
        return (step, escalated, reason.Length > 0 ? reason : "");
    }

    void ReadTitles()
    {
        var index = Path.Combine(root, "session_index.jsonl");
        if (!File.Exists(index)) return;
        long length = new FileInfo(index).Length;
        if (length == titlesLength) return;
        titlesLength = length;
        using var stream = new FileStream(index, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length < 2) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (Str(doc.RootElement, "id") is { Length: > 0 } id) titles[id] = Str(doc.RootElement, "thread_name");
            }
            catch (JsonException) { }
        }
    }

    static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static double Num(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    static string FolderName(string path)
    {
        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : "Codex session";
    }

    static string Clip(string s, int max)
    {
        s = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
