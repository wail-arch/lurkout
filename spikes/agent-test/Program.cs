// Throwaway test: list recent Claude Code and Codex sessions using only the files each tool
// already writes. Nothing is configured or changed in either tool.
//
// Reads labels and numbers (state markers, tool names, token counts, limits). The text of
// conversations is never printed; titles are cut short.
using System.Diagnostics;
using System.Text;
using System.Text.Json;

var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var now = DateTime.UtcNow;
var since = now.AddHours(args.Length > 0 ? -double.Parse(args[0]) : -48);
var clock = Stopwatch.StartNew();
var rows = new List<Session>();
Limits? codexLimits = null;

// ---------- Claude Code: one .jsonl transcript per session under ~/.claude/projects ----------
var claudeRoot = Path.Combine(home, ".claude", "projects");
if (Directory.Exists(claudeRoot))
    foreach (var path in Directory.EnumerateFiles(claudeRoot, "*.jsonl", SearchOption.AllDirectories))
    {
        if (path.Contains("subagents") || path.Contains("tool-results")) continue;
        var file = new FileInfo(path);
        if (file.LastWriteTimeUtc < since) continue;
        rows.Add(ReadClaude(file));
    }

// ---------- Codex: one rollout .jsonl per live session under ~/.codex/sessions ----------
var codexRoot = Path.Combine(home, ".codex", "sessions");
var codexNames = ReadCodexNames(Path.Combine(home, ".codex", "session_index.jsonl"));
DateTime newestLimits = DateTime.MinValue;
if (Directory.Exists(codexRoot))
    foreach (var path in Directory.EnumerateFiles(codexRoot, "*.jsonl", SearchOption.AllDirectories))
    {
        var file = new FileInfo(path);
        if (file.LastWriteTimeUtc < since) continue;
        var (session, limits) = ReadCodex(file, codexNames);
        rows.Add(session);
        if (limits != null && file.LastWriteTimeUtc > newestLimits) { codexLimits = limits; newestLimits = file.LastWriteTimeUtc; }
    }

// ---------- report ----------
Console.WriteLine($"{"tool",-7} {"state",-26} {"quiet for",-10} {"context",-9} {"title",-24} last step");
foreach (var s in rows.OrderBy(r => r.Quiet))
    Console.WriteLine($"{s.Tool,-7} {s.State,-26} {Ago(s.Quiet),-10} {s.Context,-9} {Cut(s.Title, 22),-24} {Cut(s.Step, 44)}");
Console.WriteLine();
Console.WriteLine(codexLimits is { } l
    ? $"Codex limits ({l.Plan}): 5-hour {l.FiveHour:0}% used, resets {Until(l.FiveHourReset)}; weekly {l.Weekly:0}% used, resets {Until(l.WeeklyReset)}"
    : "Codex limits: not found");
Console.WriteLine("Claude limits: not present in the transcript files");
Console.WriteLine();
using (var me = Process.GetCurrentProcess())
    Console.WriteLine($"Scanned {rows.Count} sessions in {clock.ElapsedMilliseconds} ms; this test's memory: {me.PrivateMemorySize64 / 1048576.0:0} MB private");

// ====================================================================================

Session ReadClaude(FileInfo file)
{
    string title = "", cwd = "", step = "", stop = "", lastKind = "";
    long contextTokens = 0;
    foreach (var line in Tail(file, 3_000_000))
    {
        if (!TryParse(line, out var doc)) continue;
        using (doc)
        {
            var o = doc.RootElement;
            string type = Str(o, "type");
            if (type == "custom-title") title = Str(o, "customTitle");
            else if (type == "ai-title" && title == "") title = Str(o, "aiTitle");
            if (Str(o, "cwd") is { Length: > 0 } c) cwd = c;
            if (type == "user") lastKind = "user";
            if (type != "assistant" || !o.TryGetProperty("message", out var m)) continue;
            lastKind = "assistant";
            stop = Str(m, "stop_reason");
            if (m.TryGetProperty("usage", out var u))
                contextTokens = Num(u, "input_tokens") + Num(u, "cache_read_input_tokens") + Num(u, "cache_creation_input_tokens");
            if (m.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
                foreach (var part in parts.EnumerateArray())
                    if (Str(part, "type") == "tool_use") step = DescribeClaudeStep(part);
        }
    }
    var quiet = DateTime.UtcNow - file.LastWriteTimeUtc;
    // The transcript says when a turn ended, but not when Claude is paused on a permission prompt:
    // a tool that was started and has been silent could be running or could be waiting on you.
    string state = lastKind == "assistant" && stop == "end_turn" ? "done"
        : quiet.TotalSeconds < 30 ? "working"
        : lastKind == "assistant" && stop == "tool_use" ? "working or waiting on you"
        : "stopped mid-turn?";
    // The file does not say how large the context window is; over 200k tokens it must be the 1M one.
    long window = contextTokens > 200_000 ? 1_000_000 : 200_000;
    return new Session("Claude", state, quiet, contextTokens == 0 ? "-" : $"{100.0 * contextTokens / window:0}%", title != "" ? title : Path.GetFileName(cwd), step);
}

string DescribeClaudeStep(JsonElement toolUse)
{
    string name = Str(toolUse, "name");
    if (!toolUse.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object) return name;
    if (Str(input, "file_path") is { Length: > 0 } p) return $"{name} {Path.GetFileName(p)}";
    if (Str(input, "command") is { Length: > 0 } cmd) return $"{name} {FirstWord(cmd)}";
    if (Str(input, "pattern") is { Length: > 0 }) return $"{name} (search)";
    return name.StartsWith("mcp__") ? name[(name.LastIndexOf("__") + 2)..] : name;
}

(Session, Limits?) ReadCodex(FileInfo file, Dictionary<string, string> names)
{
    string cwd = "", step = "", plan = "";
    DateTime started = DateTime.MinValue, completed = DateTime.MinValue;
    long lastTokens = 0, window = 0;
    Limits? limits = null;
    foreach (var line in Tail(file, 3_000_000))
    {
        if (!TryParse(line, out var doc)) continue;
        using (doc)
        {
            var o = doc.RootElement;
            if (!o.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) continue;
            string type = Str(o, "type"), kind = Str(p, "type");
            DateTime at = o.TryGetProperty("timestamp", out var ts) && ts.TryGetDateTime(out var t) ? t.ToUniversalTime() : DateTime.MinValue;
            if (Str(p, "cwd") is { Length: > 0 } c) cwd = c;
            if (p.TryGetProperty("thread_settings", out var settings) && Str(settings, "cwd") is { Length: > 0 } c2) cwd = c2;
            if (type == "event_msg" && kind == "task_started") started = at;
            else if (type == "event_msg" && kind == "task_complete") completed = at;
            else if (type == "event_msg" && kind == "token_count")
            {
                if (p.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
                {
                    window = Num(info, "model_context_window");
                    if (info.TryGetProperty("last_token_usage", out var last)) lastTokens = Num(last, "total_tokens");
                }
                if (p.TryGetProperty("rate_limits", out var rl) && rl.ValueKind == JsonValueKind.Object
                    && rl.TryGetProperty("primary", out var pri) && pri.ValueKind == JsonValueKind.Object
                    && rl.TryGetProperty("secondary", out var sec) && sec.ValueKind == JsonValueKind.Object)
                {
                    plan = Str(rl, "plan_type");
                    limits = new Limits(plan, Dbl(pri, "used_percent"), DateTimeOffset.FromUnixTimeSeconds(Num(pri, "resets_at")).UtcDateTime,
                        Dbl(sec, "used_percent"), DateTimeOffset.FromUnixTimeSeconds(Num(sec, "resets_at")).UtcDateTime);
                }
            }
            else if (type == "response_item" && kind is "function_call" or "custom_tool_call")
            {
                string name = Str(p, "name"), argText = Str(p, "arguments");
                step = name;
                if (argText.Length > 0 && TryParse(argText, out var argDoc))
                    using (argDoc)
                        if (argDoc.RootElement.ValueKind == JsonValueKind.Object && Str(argDoc.RootElement, "command") is { Length: > 0 } cmd) step = $"{name} {FirstWord(cmd)}";
            }
        }
    }
    var quiet = DateTime.UtcNow - file.LastWriteTimeUtc;
    // Codex marks the start and end of every turn, so working and done are certain.
    // An approval prompt leaves no marker in these files.
    string state = started > completed ? (quiet.TotalMinutes < 10 ? "working" : "stopped mid-turn?") : completed > DateTime.MinValue ? "done" : "no turns yet";
    string id = Path.GetFileNameWithoutExtension(file.Name);
    id = id.Length >= 36 ? id[^36..] : id;
    string title = names.TryGetValue(id, out var n) && n != "" ? n : Path.GetFileName(cwd);
    return (new Session("Codex", state, quiet, window > 0 && lastTokens > 0 ? $"{100.0 * lastTokens / window:0}%" : "-", title, step), limits);
}

Dictionary<string, string> ReadCodexNames(string indexPath)
{
    var map = new Dictionary<string, string>();
    if (!File.Exists(indexPath)) return map;
    foreach (var line in Tail(new FileInfo(indexPath), 2_000_000))
        if (TryParse(line, out var doc))
            using (doc) map[Str(doc.RootElement, "id")] = Str(doc.RootElement, "thread_name");
    return map;
}

// Reads only the end of a file, and opens it in a way that never blocks the tool writing it.
IEnumerable<string> Tail(FileInfo file, int maxBytes)
{
    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    bool cut = stream.Length > maxBytes;
    if (cut) stream.Seek(-maxBytes, SeekOrigin.End);
    using var reader = new StreamReader(stream, Encoding.UTF8);
    if (cut) reader.ReadLine();   // the first line is probably incomplete
    while (reader.ReadLine() is { } line)
        if (line.Length > 0) yield return line;
}

bool TryParse(string json, out JsonDocument doc)
{
    try { doc = JsonDocument.Parse(json); return true; }
    catch (JsonException) { doc = null!; return false; }
}

string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
long Num(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;
double Dbl(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
string FirstWord(string command) => command.TrimStart().Split(new[] { ' ', '\n', '\r', '\t' }, 2)[0].Trim('"', '\'', '&', '(');
string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
string Ago(TimeSpan t) => t.TotalSeconds < 90 ? $"{t.TotalSeconds:0} s" : t.TotalMinutes < 90 ? $"{t.TotalMinutes:0} min" : t.TotalHours < 48 ? $"{t.TotalHours:0} h" : $"{t.TotalDays:0} d";
string Until(DateTime utc) { var t = utc - DateTime.UtcNow; return t.TotalSeconds <= 0 ? "already passed" : t.TotalHours < 2 ? $"in {t.TotalMinutes:0} min" : t.TotalHours < 48 ? $"in {t.TotalHours:0} h" : $"in {t.TotalDays:0} d"; }

record Session(string Tool, string State, TimeSpan Quiet, string Context, string Title, string Step);
record Limits(string Plan, double FiveHour, DateTime FiveHourReset, double Weekly, DateTime WeeklyReset);
