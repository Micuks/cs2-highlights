using System.Globalization;

namespace CsHighlights.History;

internal static class QuickCut
{
    private const int Fps = 60, Samples = 48000 / Fps, Fade = 576; // 12 ms
    private static string Time(int frame) => (frame / (double)Fps).ToString("F6", CultureInfo.InvariantCulture);

    // All coordinates refer to the source movie. The end is exclusive, so the
    // kill frame itself precedes the 90 or 120 frames of follow-through.
    public static (int Start, int End)[] Windows(Chapter chapter, int[] keys)
    {
        if (chapter is not { Round: >= 1 and <= 1000, Kills: >= 3 and <= 32, StartFrame: >= 0,
                Frames: >= 1 and <= 180 * Fps, KillFrames: not null } ||
            chapter.StartFrame > int.MaxValue - chapter.Frames || chapter.KillFrames.Length > chapter.Kills)
            throw new InvalidDataException("Invalid chapter");
        int first = chapter.StartFrame, end = first + chapter.Frames;
        int previous = first;
        foreach (int hit in chapter.KillFrames)
        {
            if (hit < previous || hit >= end) throw new InvalidDataException("Invalid kill frame");
            previous = hit;
        }
        if (chapter.KillFrames.Length < chapter.Kills) return [(first, end)];

        var cuts = new List<(int Start, int End)>();
        for (int i = 0; i < chapter.Kills; i++)
        {
            int hit = chapter.KillFrames[i];
            int index = Array.BinarySearch(keys, Math.Max(first, hit - 150));
            if (index < 0) index = ~index - 1;
            if (index < 0 || keys[index] < first) return [(first, end)];
            int start = keys[index];
            int stop = hit + Math.Min(end - hit, i == chapter.Kills - 1 ? 121 : 91);
            if (cuts.Count > 0 && start - cuts[^1].End < Fps)
                cuts[^1] = (cuts[^1].Start, stop);
            else cuts.Add((start, stop));
        }
        return cuts.ToArray();
    }

    private static int[] Keys(string path, int frames)
    {
        var movie = Mp4.Video(path);
        if (movie.Frames != frames || Math.Abs(movie.Duration * Fps - frames) > .01)
            throw new InvalidDataException("Expected a 60 fps recording");
        int last = -1;
        return Array.ConvertAll(movie.Keys, time =>
        {
            int frame = (int)Math.Round(time * Fps);
            if (frame <= last || frame >= frames || Math.Abs(time * Fps - frame) > .01)
                throw new InvalidDataException("Invalid keyframe timeline");
            return last = frame;
        });
    }

    public static Chapter[] Encode(string input, int totalFrames, Chapter[] chapters, string tempMp4, Action<string[]> run)
    {
        if (chapters.Length is < 1 or > 1000) throw new InvalidDataException("Invalid chapter count");
        var keys = Keys(input, totalFrames);
        var expected = new List<int>();
        var cuts = new List<(int Start, int End)>();
        var result = new List<Chapter>();
        int next = 0, cursor = 0;
        foreach (var chapter in chapters)
        {
            if (chapter == null || chapter.StartFrame != next || result.Count > 0 && chapter.Round <= result[^1].Round)
                throw new InvalidDataException("Invalid chapter order");
            int start = cursor;
            var marks = new List<int>();
            foreach (var cut in Windows(chapter, keys))
            {
                int key = Array.BinarySearch(keys, cut.Start);
                if (key < 0) throw new InvalidDataException("Chapter cannot start on a keyframe");
                for (; key < keys.Length && keys[key] < cut.End; key++)
                    expected.Add(cursor + keys[key] - cut.Start);
                foreach (int hit in chapter.KillFrames)
                    if (hit >= cut.Start && hit < cut.End) marks.Add(cursor + hit - cut.Start);
                cuts.Add(cut);
                cursor += cut.End - cut.Start;
            }
            next += chapter.Frames;
            result.Add(chapter with { StartFrame = start, Frames = cursor - start, KillFrames = marks.ToArray() });
        }
        if (next != totalFrames) throw new InvalidDataException("Incomplete chapter index");
        if (cursor == totalFrames) throw new InvalidOperationException("No cuts needed");

        string output = Path.GetFullPath(tempMp4);
        string work = Path.Combine(Path.GetDirectoryName(output)!, "edit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var lines = new List<string>();
            for (int i = 0; i < cuts.Count; i++)
            {
                var (start, end) = cuts[i];
                string name = $"part{i}.mov";
                int count = (end - start) * Samples;
                string audio = $"aresample=48000:async=1:first_pts=0,atrim=end_sample={count},asettb=1/48000,asetpts=N";
                // Do not fade across untouched chapter boundaries.
                if (start != (i == 0 ? 0 : cuts[i - 1].End)) audio += $",afade=t=in:ns={Fade}";
                if (end != (i + 1 == cuts.Count ? totalFrames : cuts[i + 1].Start))
                    audio += $",afade=t=out:ss={count - Fade}:ns={Fade}";
                run(["-nostdin", "-n", "-v", "error", "-xerror", "-filter_threads", "1", "-threads", "1",
                    "-ss", Time(start), "-protocol_whitelist", "file", "-f", "mov", "-i", Path.GetFullPath(input),
                    "-map", "0:v:0", "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
                    "-t", Time(end - start), "-c:v", "copy", "-video_track_timescale", "60",
                    "-af", audio, "-c:a", "pcm_f32le", "-threads:a", "1", "-ac", "2", "-ar", "48000",
                    "-f", "mov", Path.Combine(work, name)]);
                lines.Add("file " + name);
                lines.Add("duration " + Time(end - start));
            }

            // Encode AAC just once. Count the original stereo float bytes before
            // AAC priming and padding to reject truncated audio at any join.
            string list = Path.Combine(work, "parts.ffconcat"), pcm = Path.Combine(work, "samples.txt");
            File.WriteAllLines(list, lines);
            run(["-nostdin", "-n", "-v", "error", "-xerror", "-filter_threads", "1", "-threads", "1",
                "-protocol_whitelist", "file", "-f", "concat", "-safe", "1", "-i", list,
                "-map", "0:a:0", "-c:a", "copy", "-f", "framecrc", pcm,
                "-map", "0:v:0", "-map", "0:a:0", "-map_metadata", "-1", "-map_chapters", "-1",
                "-c:v", "copy", "-bsf:v", "h264_mp4toannexb", "-video_track_timescale", "60000",
                "-af", "asettb=1/48000,asetpts=N", "-c:a", "aac", "-threads:a", "1", "-b:a", "160k",
                "-movflags", "+faststart", "-f", "mp4", output]);
            long bytes = File.ReadLines(pcm).Where(line => !line.StartsWith('#'))
                .Sum(line => long.Parse(line.Split(',')[4], CultureInfo.InvariantCulture));
            if (bytes != (long)cursor * Samples * 2 * sizeof(float) || !Keys(output, cursor).SequenceEqual(expected))
                throw new InvalidDataException("Cut timeline mismatch");
            return result.ToArray();
        }
        finally { Directory.Delete(work, true); }
    }
}
