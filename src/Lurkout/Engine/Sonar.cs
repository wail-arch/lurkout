using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Lurkout.Engine;

enum SonarStatus { Starting, NotInstalled, NotRunning, StreamerMode, Live }

/// <summary>One Sonar mixer channel, as Sonar reports it. Volume is 0 to 1.</summary>
sealed record SonarChannel(string Key, string Name, double Volume, bool Muted);

/// <summary>
/// Everything the Audio tile shows, handed to the screen in one piece. MicMuted is the truth that
/// matters: every microphone is muted in Windows, so no app hears you. MicSonarMuted is Sonar's own
/// mic mute, which alone leaves apps that use the headset mic directly still hearing you.
/// </summary>
sealed record SonarPicture(SonarStatus Status, IReadOnlyList<SonarChannel> Channels, bool MicMuted, bool MicSonarMuted = false);

/// <summary>
/// Reads and drives the SteelSeries Sonar mixer, so a slider moved in Lurkout is the same slider
/// as in SteelSeries GG, and the other way round.
///
/// Sonar has no published interface. This uses the local one that SteelSeries GG itself and
/// several open-source tools use: GG writes its address to coreProps.json, GG's /subApps names
/// Sonar's own address, and Sonar answers plain requests such as
/// PUT /volumeSettings/classic/game/Volume/0.80. Every address is checked to be this PC before
/// anything is sent, and if Sonar changes or disappears the tile says so and nothing else breaks.
/// </summary>
sealed class Sonar : IDisposable
{
    /// <summary>The channels shown as sliders, in order. The mic ("chatCapture") is the big button instead.</summary>
    static readonly (string Key, string Name)[] Shown =
        [("master", "Master"), ("game", "Game"), ("chatRender", "Chat"), ("media", "Media"), ("aux", "Aux")];

    const string Mic = "chatCapture";

    static readonly string[] PropsFiles =
    [
        @"C:\ProgramData\SteelSeries\SteelSeries Engine 3\coreProps.json",
        @"C:\ProgramData\SteelSeries\GG\coreProps.json",
    ];

    /// <summary>Whether SteelSeries GG (which carries Sonar) is installed on this PC.</summary>
    public static bool Installed => PropsFiles.Any(File.Exists);

    public event Action<SonarPicture>? Changed;

    readonly HttpClient http;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim wake = new(0);
    readonly object gate = new();

    // What the person asked for and Sonar has not confirmed yet: sent, and shown meanwhile so a
    // slider does not jump back while Sonar catches up.
    readonly Dictionary<string, double> wantVolume = new();
    readonly Dictionary<string, bool> wantMute = new();
    readonly Dictionary<string, DateTime> holdUntil = new();

    string? sonarBase;
    SonarPicture last = new(SonarStatus.Starting, [], false);

    public Sonar()
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            // GG's local address uses a certificate it made itself. That is accepted for this PC
            // alone; any other host must have a valid certificate (and is never asked anyway).
            ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
                errors == System.Net.Security.SslPolicyErrors.None || (request.RequestUri is { } uri && IsThisPc(uri.ToString())),
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
    }

    public void Start() => _ = Task.Run(Loop);

    public void Dispose()
    {
        stop.Cancel();
        http.Dispose();
    }

    // ------------------------------------------------------------------ what the panel asks for

    public void SetVolume(string key, double volume) => Want(key, volume, null);

    public void SetMute(string key, bool muted) => Want(key, null, muted);

    /// <summary>Mutes or unmutes you everywhere: Sonar's mic and every microphone in Windows.</summary>
    public void ToggleMic()
    {
        bool muted = Microphones.AllMuted();
        try
        {
            if (muted) Microphones.Unmute();
            else Microphones.MuteAll();
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            Log.Write("mic", $"Windows refused: {e.Message}");
        }
        SetMute(Mic, !muted);
    }

    public void ToggleMute(string key)
    {
        bool muted;
        lock (gate) muted = last.Channels.FirstOrDefault(c => c.Key == key)?.Muted ?? false;
        SetMute(key, !muted);
    }

    void Want(string key, double? volume, bool? muted)
    {
        Log.Write("sonar", $"asked: {key}{(volume is { } lv ? $" volume {lv:0.00}" : "")}{(muted is { } lm ? $" mute {lm}" : "")}");
        lock (gate)
        {
            if (volume is { } v) wantVolume[key] = Math.Round(Math.Clamp(v, 0, 1), 2);
            if (muted is { } m) wantMute[key] = m;
            holdUntil[key] = DateTime.UtcNow.AddSeconds(2.5);
            last = Overlay(last);
        }
        Changed?.Invoke(last);
        wake.Release();
    }

    // ------------------------------------------------------------------ the loop

    async Task Loop()
    {
        while (!stop.IsCancellationRequested)
        {
            SonarStatus status;
            try
            {
                sonarBase ??= await Discover();
                if (sonarBase is null)
                    status = PropsFiles.Any(File.Exists) ? SonarStatus.NotRunning : SonarStatus.NotInstalled;
                else
                {
                    await SendWanted();
                    status = Publish(await Read());
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException or InvalidOperationException or KeyNotFoundException)
            {
                if (!stop.IsCancellationRequested) Log.Write("sonar", $"{e.GetType().Name}: {e.Message}");
                // Sonar or GG restarted (its port changes each time) or closed: find it again next round.
                sonarBase = null;
                status = PropsFiles.Any(File.Exists) ? SonarStatus.NotRunning : SonarStatus.NotInstalled;
            }
            if (status is not SonarStatus.Live)
            {
                // The mic mute works through Windows with or without Sonar, so its state is still reported.
                lock (gate) last = new SonarPicture(status, [], Microphones.AllMuted());
                Changed?.Invoke(last);
            }

            // Re-read every 1.5 s so changes made in GG or on the headset show up; sooner when asked to change something.
            try { await wake.WaitAsync(sonarBase is null ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1.5), stop.Token); }
            catch (OperationCanceledException) { return; }
            while (wake.CurrentCount > 0) await wake.WaitAsync(0);   // several clicks in a row: one round
        }
    }

    async Task<string?> Discover()
    {
        var props = PropsFiles.FirstOrDefault(File.Exists);
        if (props is null) return null;
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(props, stop.Token));
        if (!doc.RootElement.TryGetProperty("ggEncryptedAddress", out var gg) || gg.GetString() is not { Length: > 0 } ggAddress) return null;
        var ggBase = "https://" + ggAddress;
        if (!IsThisPc(ggBase)) return null;

        using var sub = JsonDocument.Parse(await http.GetStringAsync(ggBase + "/subApps", stop.Token));
        if (!sub.RootElement.TryGetProperty("subApps", out var apps) || !apps.TryGetProperty("sonar", out var sonar)) return null;
        if (sonar.TryGetProperty("isRunning", out var running) && running.ValueKind == JsonValueKind.False) return null;
        if (!sonar.TryGetProperty("metadata", out var meta) || !meta.TryGetProperty("webServerAddress", out var addr)) return null;
        var address = addr.GetString()?.TrimEnd('/');
        return address is not null && IsThisPc(address) ? address : null;
    }

    static bool IsThisPc(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Host == "127.0.0.1" || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>Sends what was asked for since the last round: only the latest value per channel, so a drag is a few requests, not hundreds.</summary>
    async Task<bool> SendWanted()
    {
        List<(string Key, double? Volume, bool? Muted)> todo;
        lock (gate)
        {
            todo = wantVolume.Keys.Union(wantMute.Keys)
                .Select(k => (k, wantVolume.TryGetValue(k, out var v) ? v : (double?)null, wantMute.TryGetValue(k, out var m) ? m : (bool?)null))
                .ToList();
            wantVolume.Clear();
            wantMute.Clear();
            foreach (var (key, volume, muted) in todo)
            {
                // keep showing them until Sonar has confirmed
                if (volume is { } v) pendingVolume[key] = v;
                if (muted is { } m) pendingMute[key] = m;
            }
        }
        foreach (var (key, volume, muted) in todo)
        {
            if (volume is { } v) await Put($"{key}/Volume/{v.ToString("0.00", CultureInfo.InvariantCulture)}");
            if (muted is { } m) await Put($"{key}/Mute/{(m ? "true" : "false")}");
        }
        return todo.Count > 0;
    }

    async Task Put(string path)
    {
        using var response = await http.PutAsync($"{sonarBase}/volumeSettings/classic/{path}", new StringContent(""), stop.Token);
        Log.Write("sonar", $"PUT {path} -> {(int)response.StatusCode}");
        response.EnsureSuccessStatusCode();
    }

    readonly Dictionary<string, double> pendingVolume = new();
    readonly Dictionary<string, bool> pendingMute = new();

    async Task<SonarPicture> Read()
    {
        var mode = (await http.GetStringAsync(sonarBase + "/mode", stop.Token)).Trim().Trim('"');
        if (mode != "classic") return new SonarPicture(SonarStatus.StreamerMode, [], false);

        using var doc = JsonDocument.Parse(await http.GetStringAsync(sonarBase + "/volumeSettings/classic", stop.Token));
        var root = doc.RootElement;
        (double Volume, bool Muted) Of(JsonElement e) =>
            e.TryGetProperty("classic", out var c) ? (c.GetProperty("volume").GetDouble(), c.GetProperty("muted").GetBoolean()) : (e.GetProperty("volume").GetDouble(), e.GetProperty("muted").GetBoolean());

        var channels = new List<SonarChannel>();
        foreach (var (key, name) in Shown)
        {
            var element = key == "master" ? root.GetProperty("masters") : root.GetProperty("devices").GetProperty(key);
            var (volume, muted) = Of(element);
            channels.Add(new SonarChannel(key, name, volume, muted));
        }
        var (_, sonarMicMuted) = Of(root.GetProperty("devices").GetProperty(Mic));
        return new SonarPicture(SonarStatus.Live, channels, Microphones.AllMuted(), sonarMicMuted);
    }

    SonarStatus Publish(SonarPicture read)
    {
        lock (gate)
        {
            // Once Sonar reports what was asked for, or the hold time has passed, Sonar's figure wins.
            var now = DateTime.UtcNow;
            foreach (var key in holdUntil.Keys.ToList())
            {
                var channel = read.Channels.FirstOrDefault(c => c.Key == key);
                double reportedVolume = channel?.Volume ?? 1.0;
                bool reportedMute = key == Mic ? read.MicSonarMuted : channel?.Muted ?? false;
                bool volumeDone = !pendingVolume.TryGetValue(key, out var v) || Math.Abs(v - reportedVolume) < 0.011;
                bool muteDone = !pendingMute.TryGetValue(key, out var m) || m == reportedMute;
                if ((volumeDone && muteDone && !wantVolume.ContainsKey(key) && !wantMute.ContainsKey(key)) || now > holdUntil[key])
                {
                    holdUntil.Remove(key);
                    pendingVolume.Remove(key);
                    pendingMute.Remove(key);
                }
            }
            last = Overlay(read);
        }
        Changed?.Invoke(last);
        return read.Status;
    }

    /// <summary>Sonar's figures with anything still on its way laid over them.</summary>
    SonarPicture Overlay(SonarPicture read)
    {
        double V(string key, double reported) => wantVolume.TryGetValue(key, out var w) ? w : pendingVolume.TryGetValue(key, out var p) ? p : reported;
        bool M(string key, bool reported) => wantMute.TryGetValue(key, out var w) ? w : pendingMute.TryGetValue(key, out var p) ? p : reported;
        return read with
        {
            Channels = [.. read.Channels.Select(c => c with { Volume = V(c.Key, c.Volume), Muted = M(c.Key, c.Muted) })],
            MicMuted = read.Status == SonarStatus.Live && Microphones.AllMuted(),
            MicSonarMuted = M(Mic, read.MicSonarMuted),
        };
    }
}
