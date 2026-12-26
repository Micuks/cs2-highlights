using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace CsHighlights;

// Only the event loop owns match transitions. The muxer sends its result back from a worker.
internal sealed class PostMatch : IDisposable
{
    private readonly string home;
    private readonly Action<string> log;
    private readonly bool enabled;
    private readonly PlayerGate gate = new();
    private readonly ConcurrentQueue<(int Session, string File)> ready = new();
    private readonly EventWaitHandle? playing;
    private int session;
    private string map = "", date = "";
    private string? file;
    private double expires;
    private bool busy;
    public bool Waiting => expires > 0;
    public bool Fresh(double now) => gate.Fresh(now);
    public bool InMenu(double now) => gate.InMenu(now);

    public PostMatch(string home, bool enabled, Action<string> log)
    {
        this.home = home;
        this.log = log;
        this.enabled = enabled;
        if (enabled && OperatingSystem.IsWindows())
        {
            playing = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\CsHighlights.InMatch");
            playing.Reset();
        }
    }

    public void Observe(JsonElement payload, double time) => gate.Observe(payload, time);

    public Action<string> Begin(string name)
    {
        int id = ++session;
        map = name;
        date = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        file = null;
        expires = 0;
        return result => ready.Enqueue((id, Path.GetFileName(result)));
    }

    public void End() { if (enabled) expires = Clock.Now + 180; }

    public void Tick(double now, bool running, bool recordingEnabled = true)
    {
        gate.Tick(now, running);
        if (gate.InMatch != busy)
        {
            busy = gate.InMatch;
            if (busy) playing?.Set(); else playing?.Reset();
        }
        while (ready.TryDequeue(out var result))
            if (result.Session == session) file = result.File;
        if (!Waiting || !enabled) return;
        if (!recordingEnabled || now > expires) { expires = 0; return; }
        if (file == null || !gate.MayShow || (running && busy)) return;
        if (!running)
        {
            // A temporarily inaccessible process must not be mistaken for a confirmed exit.
            var processes = Process.GetProcessesByName("cs2");
            try { if (processes.Length != 0) return; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        expires = 0;
        try
        {
            string settings = Path.Combine(home, "player-mode.txt");
            string mode = File.Exists(settings) ? File.ReadAllText(settings).Trim() : "always";
            if (mode == "never" || (mode == "clips" && file.Length == 0)) return;
            var exe = Path.Combine(home, "player", "HighlightsPlayer.exe");
            if (!File.Exists(exe)) { log("Player missing"); return; }
            string state = Path.Combine(home, "latest.json");
            File.WriteAllBytes(state + ".tmp", JsonSerializer.SerializeToUtf8Bytes(new { file, map, date }));
            File.Move(state + ".tmp", state, true);
            using var player = Process.Start(new ProcessStartInfo(exe, "--after-match")
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!, CreateNoWindow = true, UseShellExecute = false
            });
            log("Post-match player requested");
        }
        catch (Exception e) { log("Could not launch player: " + e.Message); }
    }

    public void Dispose() { playing?.Reset(); playing?.Dispose(); }
}
