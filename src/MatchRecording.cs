using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CsHighlights;

public sealed class MatchRecording
{
    private Replay replay = new();
    private readonly Queue<(int Round, double[] Kills)> pending = new();
    private readonly string basename;
    private readonly string output;
    private readonly Action<string> log;
    private readonly Action<string>? onReady;
    private readonly HighlightIndex index;
    private int attempts, best;
    private double retryAfter;
    private Capture? capture;
    private bool enabled = true;
    private bool ended;
    internal NotchState Status => capture?.Receiving == true ? NotchState.Recording :
        attempts >= 3 && capture == null ? NotchState.Unavailable : NotchState.Starting;
    public MatchRecording(string map, string output, Action<string> log, Action<string>? onReady = null)
    {
        this.log = log;
        this.output = output;
        this.onReady = onReady;
        index = new HighlightIndex(map);
        var name = Regex.Replace(map, "[^a-zA-Z0-9_-]", "_");
        name = name[..Math.Min(56, name.Length)];
        basename = $"{DateTime.Now:yyyy-MM-dd HH-mm-ss-fff}_{name}";
        log("Live match " + basename);
    }

    public void Add(int round, double[] kills)
    {
        if (!enabled || kills.Length < 3) return;
        pending.Enqueue((round, kills));
        log($"Qualified round {round}: {kills.Length} kills");
    }
    public void End() => ended = true;

    public void SetEnabled(bool value)
    {
        if (enabled == value) return;
        enabled = value;
        attempts = 0;
        retryAfter = 0;
        if (enabled) return;
        capture?.Dispose();
        capture = null;
        SavePending(double.PositiveInfinity);
        // Late callbacks can only see the old ring. Keep the match index
        // and selected footage, but never reuse a paused stream on resume.
        replay.Clear();
        replay = new Replay();
    }

    private static bool Space(string output) =>
        new DriveInfo(Path.GetPathRoot(output)!).AvailableFreeSpace > 8L * 1024 * 1024 * 1024;

    // Called on the event loop. The encoder and loopback reader run independently.
    public bool Tick(double now, int pid, nint hwnd)
    {
        if (capture?.Stable == true) attempts = 0;
        if (capture != null && (capture.Failed || (hwnd != 0 && hwnd != capture.Window)))
        {
            log("Encoder exited, stalled or game window changed");
            capture.Dispose();
            capture = null;
            retryAfter = now + (attempts == 0 ? 0 : 6);
            replay.BreakStream();
        }
        if (enabled && !ended && pid > 0 && hwnd != 0 && capture == null && attempts < 3 && now >= retryAfter)
        {
            attempts++;
            retryAfter = now + 6;
            try
            {
                if (Space(output)) capture = new Capture(pid, hwnd, replay, log);
                else { log("Not recording: less than 8 GiB free"); attempts = 3; }
            }
            catch (Exception ex) { log("Start failed: " + ex.Message); }
        }

        SavePending(pid == 0 ? double.PositiveInfinity : now);
        return FinishIfReady();
    }

    private void SavePending(double now)
    {
        while (pending.TryPeek(out var round) && now >= round.Kills[^1] + 3.35)
        {
            pending.Dequeue();
            try
            {
                if (!Space(output)) { log("Skipped round: less than 8 GiB free"); continue; }
                var folder = Path.Combine(output, ".work", basename);
                Directory.CreateDirectory(folder);
                int n;
                int[] markers;
                using (var v = new FileStream(Path.Combine(folder, "video.h264"), FileMode.Append, FileAccess.Write))
                using (var a = new FileStream(Path.Combine(folder, "audio.pcm"), FileMode.Append, FileAccess.Write))
                    n = replay.Append(round.Kills, v, a, out markers);
                if (n == 0) { log("Missed round: no matching video frames"); continue; }
                index.AddRound(round.Round, round.Kills.Length, n, markers);
                best = Math.Max(best, round.Kills.Length);
                log($"Saved round {round.Round} ({n} frames)");
            }
            catch (Exception ex) { log("Save failed: " + ex.Message); }
        }
    }

    private bool FinishIfReady()
    {
        if (!ended || pending.Count > 0) return false;
        capture?.Dispose();
        capture = null;
        replay.Clear();
        string path = Path.Combine(output, ".work", basename);
        if (index.Rounds.Count > 0)
        {
            string target = Path.Combine(output, $"{basename}_{best}K_{index.Rounds.Count}R.mp4");
            log($"Finalizing {index.TotalFrames} frames");
            _ = Mux(path, target, log, index, onReady);
        }
        else
        {
            log("Match ended without saved highlights");
            onReady?.Invoke(string.Empty);
        }
        return true;
    }

    public static async Task Mux(string path, string target, Action<string> log,
        HighlightIndex? index = null, Action<string>? onReady = null)
    {
        // Only the selected rounds are present. Preserve the raw parts if export fails.
        try
        {
            string video = Path.Combine(path, "video.h264"), audio = Path.Combine(path, "audio.pcm");
            var tmp = Path.Combine(path, "export.mp4");
            var info = Capture.Ffmpeg("-nostdin", "-loglevel", "error", "-y", "-fflags", "+genpts",
                "-r", Replay.Fps.ToString(), "-f", "h264", "-i", video,
                "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", audio,
                "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac", "-b:a", "160k",
                "-movflags", "+faststart", tmp);
            using var process = Process.Start(info)!;
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(); throw; }
            string error = await errors;
            if (process.ExitCode != 0 || error.Length > 0 || new FileInfo(tmp).Length < 1000)
            {
                log($"Mux failed ({process.ExitCode}): {error[..Math.Min(error.Length, 500)]}");
                return;
            }
            File.Move(tmp, target);
            try { index?.Write(target); }
            catch (Exception ex) { log("Highlight index unavailable: " + ex.Message); }
            log("Ready: " + Path.GetFileName(target));
            try { onReady?.Invoke(Path.GetFullPath(target)); }
            catch (Exception ex) { log("Player notification failed: " + ex.Message); }
            File.Delete(video);
            File.Delete(audio);
            Directory.Delete(path);
        }
        catch (Exception ex) { log("Export failed: " + ex.Message); }
    }
}
