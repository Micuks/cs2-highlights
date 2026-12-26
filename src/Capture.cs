using System.Diagnostics;

namespace CsHighlights;

public sealed class Capture : IDisposable
{
    public const int Fps = Replay.Fps;
    private readonly Process encoder;
    private readonly GameAudio sound;
    private readonly Task reader;
    private readonly Action<string> log;
    private double lastFrame = Clock.Now;
    private int frames, keys;
    private volatile bool stopping;
    public nint Window { get; }
    public bool Stable => Volatile.Read(ref frames) >= 5 * Fps;
    public bool Receiving => Volatile.Read(ref frames) >= Fps / 2 && !reader.IsCompleted
        && Clock.Now - Volatile.Read(ref lastFrame) < 2;
    public bool Failed => reader.IsCompleted || Clock.Now - Volatile.Read(ref lastFrame) > 12;

    public static ProcessStartInfo Ffmpeg(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (string a in args) start.ArgumentList.Add(a);
        return start;
    }

    // Use an existing game HWND only. Never fall back to monitor capture or software encoding.
    public Capture(int pid, nint window, Replay replay, Action<string> log)
    {
        if (window == 0) throw new InvalidOperationException("Missing window");
        this.log = log;
        Window = window;
        var info = Ffmpeg("-nostdin", "-hide_banner", "-loglevel", "warning",
            "-init_hw_device", "d3d11va=dx:,vendor_id=0x1002", "-filter_hw_device", "dx",
            "-filter_complex", $"gfxcapture=hwnd={(nuint)window}:max_framerate={Fps}:width=1920:height=1080:" +
                $"resize_mode=scale_aspect:capture_cursor=0:display_border=0,fps={Fps},vpp_amf=format=nv12",
            "-an", "-c:v", "h264_amf", "-quality", "speed", "-usage", "lowlatency",
            "-rc", "cbr", "-b:v", "12M", "-maxrate", "12M", "-bufsize", "12M",
            "-fps_mode", "passthrough", "-forced_idr", "1", "-force_key_frames", $"expr:gte(n,n_forced*{Fps})",
            "-bf", "0", "-g", Fps.ToString(), "-header_spacing", Fps.ToString(),
            "-aud", "0", "-bsf:v", "h264_metadata=aud=insert", "-flush_packets", "1", "-f", "h264", "pipe:1");
        info.RedirectStandardOutput = true;
        encoder = Process.Start(info)!;
        int lines = 0;
        encoder.ErrorDataReceived += (_, e) =>
        {
            if (!stopping && !string.IsNullOrEmpty(e.Data) && lines++ < 10) log("Encoder: " + e.Data);
        };
        try
        {
            encoder.BeginErrorReadLine();
            sound = new GameAudio(pid, (at, pcm) => { if (!stopping) replay.Audio(at, pcm); }, log);
        }
        catch
        {
            stopping = true;
            StopEncoder();
            encoder.Dispose();
            throw;
        }
        reader = Task.Run(() => Receive(replay));
    }

    private async Task Receive(Replay replay)
    {
        double started = Clock.Now, origin = double.PositiveInfinity;
        var stream = new AnnexB();
        void Frame(byte[] bytes, bool isKey)
        {
            if (stopping) return;
            // WGC timestamps use QPC. fps=60 converts these to a continuous clock.
            // Estimate the origin from minimum pipe latency and two frames of lookahead.
            double now = Clock.Now;
            double index = frames / (double)Fps;
            origin = Math.Min(origin, now - index - 2.0 / Fps);
            if (isKey) keys++;
            if (frames == 5 * Fps && keys < 2) throw new InvalidDataException("No periodic IDRs");
            if (frames == Fps * 5 || frames == Fps * 60)
                log($"Hardware capture ready 1920x1080@{Fps} H264/AMF; frames={frames}, IDRs={keys}, elapsed={now - started:F2}s");
            replay.Video(origin + index, isKey, bytes);
            Volatile.Write(ref lastFrame, now);
            frames++;
        }
        try
        {
            var buf = new byte[65536];
            var pipe = encoder.StandardOutput.BaseStream;
            int n;
            while ((n = await pipe.ReadAsync(buf)) > 0) stream.Push(buf.AsSpan(0, n), Frame);
            if (!stopping) stream.Finish(Frame);
        }
        catch (Exception ex) { if (!stopping) log($"Video stopped: {ex.Message}"); }
    }

    private void StopEncoder()
    {
        try { if (!encoder.HasExited) encoder.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log($"Encoder stop failed, closing output: {e.Message}");
            encoder.StandardOutput.Dispose();
        }
    }

    public void Dispose()
    {
        stopping = true;
        StopEncoder();
        sound.Dispose();
        if (!reader.Wait(2000)) { encoder.StandardOutput.Dispose(); log("Video reader did not stop in time"); }
        encoder.Dispose();
        log($"Video stopped ({frames} frames, {keys} keyframes)");
    }
}
