using System.Text.Json;

namespace CsHighlights;

public static class IndexTests
{
    public static void Run()
    {
        var replay = new Replay();
        for (int i = 0; i < 45 * Replay.Fps; i++)
        {
            if (i == 38 * Replay.Fps) replay.BreakStream();
            double time = i / (double)Replay.Fps + (i >= 38 * Replay.Fps ? 10 : 0);
            replay.Video(time, i % Replay.Fps == 0, BitConverter.GetBytes(i));
        }

        using var video = new MemoryStream();
        var index = new HighlightIndex("de_dust2");
        void Append(int round, double[] kills, int[] sourceFrames)
        {
            int frames = replay.Append(kills, video, Stream.Null, out int[] markers);
            index.AddRound(round, kills.Length, frames, markers);
            var saved = index.Rounds[^1];
            if (saved.KillFrames.Length != sourceFrames.Length)
                throw new Exception($"Unexpected marker count in round {round}");
            for (int i = 0; i < sourceFrames.Length; i++)
            {
                int at = saved.KillFrames[i];
                if (at < saved.StartFrame || at >= saved.StartFrame + saved.Frames ||
                    BitConverter.ToInt32(video.GetBuffer(), at * sizeof(int)) != sourceFrames[i])
                    throw new Exception($"Marker {i} does not point to the saved source frame in round {round}");
            }
        }

        // Overlapping windows, a jump of two kills and a trimmed middle section.
        Append(10, [6.2, 8.2, 8.2, 23.25], [372, 492, 492, 1395]);
        // Short pre-roll due to the preceding clip, followed by a capture gap.
        Append(11, [29.75, 31, 45.5, 49.5], [1785, 1860, 2370]);
        if (index.TotalFrames * sizeof(int) != video.Length || index.TotalFrames != 1801)
            throw new Exception("Index length does not match encoded frame count");
        if (replay.Append([45.5], Stream.Null, Stream.Null, out int[] absent) != 0 || absent.Length != 0)
            throw new Exception("Unexpected marker for an uncaptured kill");

        string dir = Directory.CreateTempSubdirectory("highlight-index-").FullName;
        try
        {
            string movie = Path.Combine(dir, "example.clip.mp4");
            string sidecar = Path.ChangeExtension(movie, ".json");
            try { index.Write(movie); throw new Exception("Published index without a movie"); }
            catch (FileNotFoundException) { }
            if (File.Exists(sidecar)) throw new Exception("Orphaned index");
            File.Create(movie).Dispose();
            index.Write(movie);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(sidecar));
            var root = doc.RootElement;
            var rounds = root.GetProperty("rounds");
            if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("map").GetString() != "de_dust2"
                || root.GetProperty("fps").GetInt32() != 60 || root.GetProperty("totalFrames").GetInt32() != 1801
                || rounds.GetArrayLength() != 2)
                throw new Exception("Unexpected index header");
            CheckRound(rounds[0], 10, 0, 1109, [312, 432, 432, 928]);
            CheckRound(rounds[1], 11, 1109, 692, [1274, 1349, 1620]);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static void CheckRound(JsonElement item, int round, int start, int frames, int[] expected)
    {
        if (item.GetProperty("round").GetInt32() != round || item.GetProperty("kills").GetInt32() != 4
            || item.GetProperty("startFrame").GetInt32() != start || item.GetProperty("frames").GetInt32() != frames
            || !item.GetProperty("killFrames").EnumerateArray().Select(x => x.GetInt32()).SequenceEqual(expected))
            throw new Exception($"Unexpected index entry for round {round}");
    }
}
