using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CsHighlights;

internal static class Program
{
    private static readonly object logLock = new();
    private static string home = AppContext.BaseDirectory;
    private static string logName = "events.log";
    private static string HighlightsDirectory()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return Path.Combine(videos, "CS2 Highlights");
    }

    private static void Log(string message)
    {
        lock (logLock)
        {
            try
            {
                string path = Path.Combine(home, logName);
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                    File.Move(path, path + ".old", true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\r\n");
            }
            catch (IOException) { }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int pid);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
    private static int excludedPid;
    private static readonly int session = Process.GetCurrentProcess().SessionId;

    private static (int Pid, nint Window) FindGame(bool test, DateTime installed)
    {
        var processes = Process.GetProcessesByName(test ? "CsFixture" : "cs2");
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    if (session != p.SessionId) continue;
                    if (!test)
                    {
                        try { if (p.StartTime.ToUniversalTime() < installed) continue; }
                        catch (System.ComponentModel.Win32Exception)
                        {
                            // A higher-integrity game can restrict process information. Never
                            // attach to the instance that was playing during installation.
                            if (p.Id == excludedPid) continue;
                        }
                    }
                    var handle = p.MainWindowHandle;
                    if (handle != 0 && GetWindowThreadProcessId(handle, out int pid) != 0 && pid == p.Id)
                        return (p.Id, IsIconic(handle) ? 0 : handle);
                    return (p.Id, 0);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally { foreach (var p in processes) p.Dispose(); }
        return default;
    }

    public static async Task<int> Main(string[] args)
    {
        // Suppress system error dialogs in this process and its FFmpeg children.
        if (OperatingSystem.IsWindows()) SetErrorMode(0x0001 | 0x0002 | 0x8000);
        bool test = args.SequenceEqual(new[] { "--fixture" });
        if (test) logName = "fixture.log";
        using var mutex = new Mutex(false, test ? "Local\\CsHighlightsFixture" : "Local\\CsHighlights", out bool unique);
        if (!unique) return 0;
        try { return await Listen(test); }
        catch (Exception e) { Log($"Fatal: {e.GetType().Name} {e.Message}"); return 1; }
    }

    private static async Task<int> Listen(bool test)
    {
        int port = test ? 38574 : 38573;
        string config = Path.Combine(home, "route.txt");
        var installed = test ? DateTime.MinValue : File.GetLastWriteTimeUtc(config);
        string excluded = Path.Combine(home, "excluded.txt");
        if (!test && File.Exists(excluded)) int.TryParse(File.ReadAllText(excluded), out excludedPid);
        string route = test ? "fixture" : Guid.Parse(File.ReadAllText(config).Trim()).ToString("N");
        string output = test ? Path.Combine(home, "selftest") : HighlightsDirectory();
        Directory.CreateDirectory(output);
        var incoming = Channel.CreateBounded<(double Time, JsonElement Payload)>(128);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = home });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Loopback, port);
            k.Limits.MaxConcurrentConnections = 8;
            k.Limits.MaxRequestBodySize = 65536;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(3);
        });
        await using var app = builder.Build();
        app.MapPost("/" + route, async (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.ContainsKey("Origin")) return Results.BadRequest();
            try
            {
                var now = Clock.Now;
                using var json = await JsonDocument.ParseAsync(ctx.Request.Body,
                    new JsonDocumentOptions { MaxDepth = 24 }, ctx.RequestAborted);
                if (!incoming.Writer.TryWrite((now, json.RootElement.Clone()))) return Results.StatusCode(503);
                return Results.Ok();
            }
            catch (JsonException) { return Results.BadRequest(); }
        });
        await app.StartAsync();
        Log($"Listening on loopback {port}; waiting for a new session");
        var tracker = new MatchTracker();
        using var player = new PostMatch(home, !test, Log);
        using var notch = test ? null : new NotchLink(home, Log);
        var control = new RecordingSwitch(test ? output : home, Log);
        tracker.SetEnabled(control.Enabled);
        MatchRecording? active = null;
        var recordings = new List<MatchRecording>();
        tracker.Started += map =>
        {
            active = new MatchRecording(map, output, Log, player.Begin(map));
            active.SetEnabled(control.Enabled);
            recordings.Add(active);
        };
        tracker.Qualified += (number, kills) => active?.Add(number, kills);
        tracker.Ended += () => { active?.End(); active = null; player.End(); };

        double deadline = test ? Clock.Now + 50 : double.PositiveInfinity;
        double nextScan = 0;
        (int Pid, nint Window) game = default;
        bool seen = false, ignored = false;
        var testStart = DateTime.UtcNow;
        while (Clock.Now < deadline)
        {
            // Discover the game even if its GSI config is unavailable. A packet
            // wakes us immediately, otherwise poll slowly when CS2 isn't open.
            if (game.Pid == 0 && nextScan != 0 && recordings.Count == 0 && !test && !player.Waiting)
            {
                using var idle = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { if (!await incoming.Reader.WaitToReadAsync(idle.Token)) break; }
                catch (OperationCanceledException) { }
            }
            double now = Clock.Now;
            bool? request = notch?.ReadRequest();
            if (now >= nextScan || request != null || game.Pid == 0)
            {
                var found = FindGame(test, installed);
                if (found.Pid != game.Pid)
                {
                    request = null;
                    tracker.Tick(now, false);
                    seen = false;
                }
                game = found;
                nextScan = now + 1;
            }
            while (incoming.Reader.TryRead(out var packet))
            {
                if (game.Pid <= 0)
                {
                    if (!ignored && packet.Payload.ValueKind == JsonValueKind.Object && packet.Payload.TryGetProperty("provider", out _))
                    {
                        Log("Ignoring GSI without an eligible game process in this session");
                        ignored = true;
                    }
                    continue;
                }
                if (!seen) { Log($"Received GSI; game window present={game.Window != 0}"); seen = true; }
                player.Observe(packet.Payload, packet.Time);
                tracker.Accept(packet.Payload, packet.Time);
            }
            if (request is bool enable && control.Change(enable))
            {
                // Publish a completed 3K before discarding any unselected frames.
                tracker.SetEnabled(enable);
                foreach (var recording in recordings) recording.SetEnabled(enable);
            }
            tracker.Tick(now, game.Pid > 0);
            bool wasRecording = recordings.Count != 0;
            for (int i = recordings.Count - 1; i >= 0; --i)
                if (recordings[i].Tick(now, game.Pid, game.Window)) recordings.RemoveAt(i);
            // A quiet event loop can otherwise hold hundreds of MiB until the next match.
            if (wasRecording && recordings.Count == 0)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            player.Tick(now, game.Pid > 0, control.Enabled);
            // During the last seconds of post-roll the match tracker may have
            // closed, while a previously qualified round is still being recorded.
            var current = active ?? recordings.LastOrDefault();
            notch?.Update(game.Pid, control.Status(player.Fresh(now), current), player.InMenu(now));
            if (test && seen && recordings.Count == 0 && Directory.EnumerateFiles(output, "*.mp4").Any(f => File.GetLastWriteTimeUtc(f) >= testStart)) break;
            await Task.Delay(160);
        }
        await app.StopAsync();
        return 0;
    }
}
