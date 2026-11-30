using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Lurkout.Engine;

/// <summary>What an agent session is doing, as the panel shows it.</summary>
enum AgentState { Working, NeedsYou, Done, Stopped, Quiet }

/// <summary>One agent session. Immutable: the hub replaces it on every change.</summary>
sealed record AgentSession(
    string Id,
    string Tool,              // "Claude" or "Codex"
    string Project,           // the folder the session works in
    AgentState State,
    string Step,              // what it is doing or asking, in a few words
    DateTime StateSinceUtc,   // when the current state began
    DateTime LastHeardUtc,
    double? ContextPercent);

/// <summary>One usage-limit window, as the tool itself reported it.</summary>
sealed record LimitWindow(double PercentUsed, DateTime? ResetsAtUtc);

/// <summary>Everything the side column shows about agents, handed to the screen in one piece.</summary>
sealed record AgentPicture(
    IReadOnlyList<AgentSession> Sessions,
    LimitWindow? ClaudeFiveHour, LimitWindow? ClaudeWeekly, DateTime? ClaudeLimitsAtUtc,
    LimitWindow? CodexFiveHour, LimitWindow? CodexWeekly, DateTime? CodexLimitsAtUtc,
    bool BridgeListening);

/// <summary>
/// Receives what the Claude add-on reports and keeps the current picture of every session.
///
/// The add-on runs inside the Claude desktop app and posts small JSON messages to
/// http://127.0.0.1:47613/event. Only this PC can reach that address. Nothing here ever
/// talks to the internet, and nothing a message says is acted on: it is only shown.
/// </summary>
sealed class AgentHub : IDisposable
{
    public const int Port = 47613;
    const int MaxBody = 64 * 1024;

    /// <summary>Raised on the hub's thread whenever the picture changes, and every 15 s so ages stay right.</summary>
    public event Action<AgentPicture>? Changed;

    readonly object gate = new();
    readonly Dictionary<string, AgentSession> sessions = new();
    readonly CancellationTokenSource stop = new();
    LimitWindow? fiveHour, weekly;
    DateTime? limitsAt;
    bool listening;
    TcpListener? listener;

    public void Start()
    {
        Load();
        try
        {
            listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            listening = true;
            _ = Task.Run(AcceptLoop);
        }
        catch (SocketException)
        {
            // The port is taken, most likely by a second copy of Lurkout. Run without the bridge.
            listening = false;
        }
        _ = Task.Run(TickLoop);
        _ = Task.Run(SaveLoop);
        Publish();
    }

    // ------------------------------------------------------------------ remembering Claude across restarts

    /// <summary>
    /// Claude's sessions and limits only arrive as reports, so without this the Claude tile would be
    /// empty after every restart until Claude's next step. A few KB in Lurkout's own folder.
    /// Codex needs none of this: its files are re-read on start.
    /// </summary>
    static readonly string StatePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lurkout", "claude-state.json");

    sealed record SavedClaude(List<AgentSession> Sessions, LimitWindow? FiveHour, LimitWindow? Weekly, DateTime? LimitsAt);

    bool dirty;

    void Load()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var saved = JsonSerializer.Deserialize<SavedClaude>(File.ReadAllText(StatePath));
            if (saved is null) return;
            var now = DateTime.UtcNow;
            lock (gate)
            {
                foreach (var s in saved.Sessions.Where(s => s.Tool == "Claude" && now - s.LastHeardUtc < TimeSpan.FromHours(2)))
                    sessions[s.Id] = s.State == AgentState.Working && now - s.LastHeardUtc > TimeSpan.FromMinutes(10)
                        ? s with { State = AgentState.Quiet, StateSinceUtc = s.LastHeardUtc } : s;
                (fiveHour, weekly, limitsAt) = (saved.FiveHour, saved.Weekly, saved.LimitsAt);
            }
            Log.Write("claude", $"remembered {sessions.Count} session(s) and limits from {saved.LimitsAt?.ToLocalTime():HH:mm}");
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write("claude", $"could not read the saved state: {e.Message}");
        }
    }

    async Task SaveLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                SavedClaude state;
                lock (gate)
                {
                    // Only the copy that receives Claude's reports saves, so a second copy never overwrites it.
                    if (!dirty || !listening) continue;
                    dirty = false;
                    state = new SavedClaude([.. sessions.Values.Where(s => s.Tool == "Claude")], fiveHour, weekly, limitsAt);
                }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
                    var temp = StatePath + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(state));
                    File.Move(temp, StatePath, overwrite: true);   // whole file or nothing, even if Lurkout is closed mid-write
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Write("claude", $"could not save the state: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener?.Stop();
        stop.Dispose();
    }

    // ------------------------------------------------------------------ the bridge

    async Task AcceptLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener!.AcceptTcpClientAsync(stop.Token); }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }
            _ = Task.Run(() => Serve(client));
        }
    }

    /// <summary>A deliberately tiny HTTP reader: one POST with a JSON body, answered "204 No Content".</summary>
    async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 3000;
                var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(3000);

                var buffer = new byte[MaxBody + 4096];
                int filled = 0, headerEnd = -1;
                while (headerEnd < 0 && filled < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(filled), timeout.Token);
                    if (read == 0) return;
                    filled += read;
                    headerEnd = IndexOf(buffer, filled, "\r\n\r\n"u8);
                }
                if (headerEnd < 0) return;

                string head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                bool isEvent = head.StartsWith("POST /event ", StringComparison.Ordinal);
                int length = ContentLength(head);
                int bodyStart = headerEnd + 4;
                if (isEvent && length is > 0 and <= MaxBody)
                {
                    while (filled - bodyStart < length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(filled, bodyStart + length - filled), timeout.Token);
                        if (read == 0) break;
                        filled += read;
                    }
                    if (filled - bodyStart >= length) Receive(buffer.AsSpan(bodyStart, length));
                }

                var reply = isEvent ? "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray()
                                    : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
                await stream.WriteAsync(reply, timeout.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    static int IndexOf(byte[] data, int length, ReadOnlySpan<byte> pattern) => data.AsSpan(0, length).IndexOf(pattern);

    static int ContentLength(string head)
    {
        foreach (var line in head.Split("\r\n"))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) && int.TryParse(line.AsSpan(15).Trim(), out int n)) return n;
        return -1;
    }

    /// <summary>
    /// One message from the add-on. Its shape:
    /// { "session", "project", "kind": start | working | step | needs | done | stopped | end | measure,
    ///   "step", "context", "limits": [ { "kind": five_hour | seven_day, "percentUsed", "resetsAt" } ] }
    /// </summary>
    void Receive(ReadOnlySpan<byte> body)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body.ToArray()); }
        catch (JsonException) { return; }
        using (doc)
        {
            var m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object) return;
            string id = Clip(Str(m, "session"), 80), kind = Str(m, "kind");
            if (id.Length == 0 || kind.Length == 0) return;
            var now = DateTime.UtcNow;

            lock (gate)
            {
                if (m.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array)
                {
                    foreach (var w in limits.EnumerateArray())
                    {
                        if (!w.TryGetProperty("percentUsed", out var p) || p.ValueKind != JsonValueKind.Number) continue;
                        DateTime? resets = DateTime.TryParse(Str(w, "resetsAt"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var r) ? r : null;
                        var window = new LimitWindow(Math.Clamp(p.GetDouble(), 0, 200), resets);
                        if (Str(w, "kind") == "five_hour") fiveHour = window;
                        else if (Str(w, "kind") == "seven_day") weekly = window;
                    }
                    limitsAt = now;
                }

                if (kind == "end") { sessions.Remove(id); }
                else
                {
                    sessions.TryGetValue(id, out var old);
                    double? context = m.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.Number ? Math.Clamp(c.GetDouble(), 0, 100) : old?.ContextPercent;
                    string project = Clip(Str(m, "project"), 60) is { Length: > 0 } pj ? pj : old?.Project ?? "Claude session";
                    AgentState? state = kind switch
                    {
                        "start" => old?.State ?? AgentState.Done,
                        "working" or "step" => AgentState.Working,
                        "needs" => AgentState.NeedsYou,
                        "done" => AgentState.Done,
                        "stopped" => AgentState.Stopped,
                        _ => null,           // "measure" changes figures, not the state
                    };
                    var next = state ?? old?.State ?? AgentState.Done;
                    string step = Clip(Str(m, "step"), 120) is { Length: > 0 } s ? s
                        : kind is "start" or "measure" ? old?.Step ?? "" : kind == "done" ? "Finished" : kind == "stopped" ? "Stopped" : old?.Step ?? "";
                    var since = old is not null && old.State == next ? old.StateSinceUtc : now;
                    sessions[id] = new AgentSession(id, "Claude", project, next, step, since, now, context);
                }
                dirty = true;
            }
            Publish();
        }
    }

    // ------------------------------------------------------------------ Codex

    LimitWindow? codexFive, codexWeek;
    DateTime? codexAt;

    /// <summary>Replaces every Codex session with what the Codex watcher sees now. Redraws only when something changed.</summary>
    public void ReportCodex(IReadOnlyList<AgentSession> codex, LimitWindow? five, LimitWindow? week, DateTime? at)
    {
        bool changed;
        lock (gate)
        {
            var old = sessions.Values.Where(s => s.Tool == "Codex").OrderBy(s => s.Id).ToList();
            changed = !old.SequenceEqual(codex.OrderBy(s => s.Id)) || codexFive != five || codexWeek != week || codexAt != at;
            foreach (var s in old) sessions.Remove(s.Id);
            foreach (var s in codex) sessions[s.Id] = s;
            (codexFive, codexWeek, codexAt) = (five, week, at);
        }
        if (changed) Publish();
    }

    // ------------------------------------------------------------------ keeping the picture honest

    async Task TickLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                var now = DateTime.UtcNow;
                lock (gate)
                {
                    foreach (var s in sessions.Values.ToList())
                    {
                        if (s.Tool != "Claude") continue;   // Codex sessions are kept honest by their watcher
                        dirty = true;
                        // Working but silent for 10 minutes: probably stuck, or the app was closed mid-turn.
                        if (s.State == AgentState.Working && now - s.LastHeardUtc > TimeSpan.FromMinutes(10))
                            sessions[s.Id] = s with { State = AgentState.Quiet, StateSinceUtc = s.LastHeardUtc };
                        // Finished sessions fade out after two hours of nothing.
                        if (s.State is AgentState.Done or AgentState.Stopped or AgentState.Quiet && now - s.LastHeardUtc > TimeSpan.FromHours(2))
                            sessions.Remove(s.Id);
                    }
                }
                Publish();
            }
        }
        catch (OperationCanceledException) { }
    }

    void Publish()
    {
        AgentPicture picture;
        lock (gate)
        {
            var order = sessions.Values
                .OrderBy(s => s.State switch { AgentState.NeedsYou => 0, AgentState.Working => 1, AgentState.Quiet => 2, _ => 3 })
                .ThenByDescending(s => s.LastHeardUtc)
                .ToList();
            picture = new AgentPicture(order, fiveHour, weekly, limitsAt, codexFive, codexWeek, codexAt, listening);
        }
        Changed?.Invoke(picture);
    }

    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>Messages are shown on screen, so anything odd in them is trimmed and flattened.</summary>
    static string Clip(string s, int max)
    {
        s = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
