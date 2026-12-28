using System.Globalization;

namespace CsHighlights.History;

internal static class Render
{
    private const int Fps = 60;
    private static string Seconds(double value) => value.ToString("F6", CultureInfo.InvariantCulture);
    private static int Frames(double seconds) => (int)Math.Round(seconds * Fps, MidpointRounding.AwayFromZero);

    public static Chapter[] Encode(Reel[] reels, string tempMp4, Action<string[]> run, bool native = false)
    {
        if (reels.Length is < 1 or > 10) throw new InvalidDataException("Invalid reel count");
        string output = Path.GetFullPath(tempMp4);
        if (native && reels.All(r => r.Cuts.Length is >= 1 and <= 5))
        {
            var inputs = new List<FileStream>();
            try
            {
                if (CanCopy(reels, inputs)) return Assemble(reels, output, run, copy: true);
            }
            catch (InvalidDataException) { /* Retry the entire timeline with normalized video. */ }
            finally { foreach (var file in inputs) file.Dispose(); }
        }
        return Assemble(reels, output, run, copy: false);
    }

    // Only complete clips from the validated local replay folder qualify.
    // Hold the inputs read-only through the last mux. Never mix encoding modes.
    private static bool CanCopy(Reel[] reels, List<FileStream> inputs)
    {
        byte[]? config = null;
        foreach (var cut in reels.SelectMany(r => r.Cuts))
        {
            if (cut.Start != 0 || cut.Duration is not (>= 1 and <= 36)) return false;
            var file = File.OpenRead(cut.Path);
            inputs.Add(file);
            var video = Mp4.Video(cut.Path);
            if (video.Keys[0] != 0 || video.Frames != Frames(cut.Duration) ||
                Math.Abs(video.Duration * Fps - video.Frames) > .0001 ||
                Mp4.NativeAvc(file) is not { } avc || (config != null && !config.SequenceEqual(avc))) return false;
            config = avc;
        }
        return true;
    }

    // Platform clips have a verified round and kill count but no per-kill clock.
    // Never invent timestamps to pass the normal replay encoder's checks.
    internal static Chapter[] JoinMoments((int Round, int Kills, string Path, double Duration)[] clips,
        string output, Action<string[]> run)
    {
        if (clips.Length is < 1 or > 10 || clips.Any(c => c.Kills is < 3 or > 5))
            throw new InvalidDataException();
        var reels = clips.Select(c => new Reel(c.Round, [new Cut(c.Path, 0, c.Duration, [])])).ToArray();
        return Assemble(reels, output, run, false, clips.Select(c => c.Kills).ToArray());
    }

    private static Chapter[] Assemble(Reel[] reels, string output, Action<string[]> run, bool copy,
        int[]? reportedKills = null)
    {
        string work = Path.Combine(Path.GetDirectoryName(output)!, "cuts-" + Guid.NewGuid().ToString("N"));
        var chapters = new List<Chapter>();
        var manifest = new List<string>();
        int cursor = 0;
        Directory.CreateDirectory(work);
        try
        {
            // Preserve full HD across the fallback path too. Small source clips
            // and older platform videos must not be advertised as 1080p.
            bool hd = !copy && reels.SelectMany(r => r.Cuts).Select(c => c.Path).Distinct()
                .All(p => Mp4.Resolution(p) is (>= 1920, >= 1080));
            foreach (var reel in reels)
            {
                if (reel.Round is < 1 or > 1000 || (chapters.Count > 0 && reel.Round <= chapters[^1].Round)
                    || reel.Cuts.Length is < 1 or > 5)
                    throw new InvalidDataException("Invalid round");
                var marks = new List<int>();
                int start = cursor;
                foreach (var cut in reel.Cuts)
                {
                    if (!double.IsFinite(cut.Start) || cut.Start < 0 ||
                        !double.IsFinite(cut.Duration) || cut.Duration < 1 || cut.Duration > (reportedKills == null ? 36 : 180))
                        throw new InvalidDataException("Invalid source interval");
                    int frames = Frames(cut.Duration);
                    foreach (double mark in cut.Marks)
                    {
                        if (!double.IsFinite(mark) || mark < 0 || mark > cut.Duration)
                            throw new InvalidDataException("Kill outside interval");
                        marks.Add(cursor + Math.Min(Frames(mark), frames - 1));
                    }

                    string name = $"clip{cursor}.mov";
                    EncodeCut(cut, frames, Path.Combine(work, name), run, copy, hd);
                    manifest.Add("file " + name);
                    manifest.Add("duration " + Seconds(frames / (double)Fps));
                    cursor += frames;
                }
                int kills = reportedKills?[chapters.Count] ?? marks.Count;
                if (kills is < 3 or > 32) throw new InvalidDataException("Invalid kill count");
                marks.Sort();
                chapters.Add(new Chapter(reel.Round, kills, start, cursor - start, marks.ToArray()));
            }

            // Encode AAC once to avoid adding encoder delay at every join.
            string list = Path.Combine(work, "clips.ffconcat");
            File.WriteAllLines(list, manifest);
            string movie = copy ? Path.Combine(work, "joined.mp4") : output;
            run(["-nostdin", "-n", "-v", "error", "-xerror", "-filter_threads", "1", "-threads", "1",
                "-protocol_whitelist", "file", "-f", "concat", "-safe", "1", "-i", list,
                "-map", "0:v:0", "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
                "-c:v", "copy", "-video_track_timescale", "60000", "-af", "asettb=1/48000,asetpts=N",
                "-c:a", "aac", "-threads:a", "1", "-b:a", "160k", "-movflags", "+faststart", "-f", "mp4", movie]);
            var video = Mp4.Video(movie);
            if (video.Frames != cursor || Math.Abs(video.Duration * Fps - cursor) > .01 ||
                !Mp4.HasAudio(movie) ||
                chapters.Any(c => !video.Keys.Any(t => Math.Abs(t * Fps - c.StartFrame) < .01)))
                throw new InvalidDataException("Chapter boundaries do not match the rendered timeline");
            if (copy) File.Move(movie, output);
            return chapters.ToArray();
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    // One decoder at a time. Each cut starts with a closed IDR and has exactly
    // 800 PCM samples per frame. Pad short audio tails, reject missing tracks.
    private static void EncodeCut(Cut cut, int frames, string part, Action<string[]> run, bool copy, bool hd)
    {
        int samples = frames * (48000 / Fps);
        string videoGraph = copy ? "" : $"[0:v:0]fps=60:start_time=0,tpad=stop_mode=clone:stop=4,trim=end_frame={frames}," +
            "setpts=N/(60*TB),scale=" + (hd ? "1920:1080" : "1280:720") + ",setsar=1[v];";
        string graph = videoGraph + $"[0:a:0]aresample=48000:async=1:first_pts=0,apad=whole_len={samples}," +
            $"atrim=end_sample={samples},asettb=1/48000,asetpts=N[a]";
        string[] videoArgs = copy ? ["-c:v", "copy"] :
            ["-c:v", "libx264", "-threads:v", "2", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
             "-bf", "0", "-g", "60", "-sc_threshold", "0", "-forced-idr", "1", "-force_key_frames", "0"];
        run(["-nostdin", "-n", "-v", "error", "-xerror", "-filter_threads", "1", "-filter_complex_threads", "1",
            "-threads", "1", "-hwaccel", "none", "-ss", Seconds(cut.Start), "-t", Seconds(frames / (double)Fps),
            "-protocol_whitelist", "file", "-f", "mov", "-i", Path.GetFullPath(cut.Path),
            "-filter_complex", graph, "-map", copy ? "0:v:0" : "[v]", "-map", "[a]", "-map_metadata", "-1", "-map_chapters", "-1",
            .. videoArgs,
            "-video_track_timescale", "60", "-c:a", "pcm_s16le", "-threads:a", "1", "-ac", "2", "-ar", "48000",
            "-f", "mov", part]);
        var video = Mp4.Video(part);
        if (video.Frames != frames || video.Keys[0] != 0)
            throw new InvalidDataException("Missing video frames or keyframe at cut start");
    }
}
