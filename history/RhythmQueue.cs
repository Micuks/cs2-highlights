using System.Text.Json;
using CsHighlights.Player;
using static CsHighlights.History.EditQueue;

namespace CsHighlights.History;

internal static class RhythmQueue
{
    private enum Stage { Input, Render, Validate, Publish, Decode, Analysis, Timeline }
    private readonly record struct Retry(long At, Stage Stage, int Code);

    public static void Run(string root, string music, Action check, Action<string[], string> run,
        IReadOnlySet<string>? moments = null, string? selectionFolder = null)
    {
        var tracks = SoundtrackPlan.Available(music);
        if (tracks.Count == 0) return;
        check();
        root = Path.GetFullPath(root);
        string input = Path.Combine(root, "集锦");
        if (!Directory.Exists(input)) return;
        CheckDirectory(input);
        string output = ChildDirectory(input, "节奏版");
        string scratch = ChildDirectory(ChildDirectory(root, ".work"), "rhythm");
        string status = Path.Combine(output, "status.json");
        string cache = Path.Combine(scratch, "retry-v1.json");
        var previous = ReadRetries(cache);
        var next = new Dictionary<string, Retry>();
        var originals = new Library(root, "");
        var edits = new Library(input, "");
        var finished = new Library(output, "");
        var queue = new List<(Movie Movie, string Key)>();
        int ready = 0, failed = 0;
        string? lastError = null;

        var movies = edits.List().Where(m => m.Rounds.Length > 0).ToArray();
        var plan = SoundtrackPlan.Plan(movies, tracks.Keys.ToArray(), selectionFolder ?? scratch,
            partial: selectionFolder != null);
        string Track(string name) => tracks[plan[name]];
        string CacheKey(string path)
        {
            string name = Path.GetFileName(path);
            var track = new FileInfo(Track(name));
            return Store.Hash(Fingerprint(path) + $"|{track.Name}|{track.Length}|{track.LastWriteTimeUtc.Ticks}" +
                (moments?.Contains(name) == true ? "|pw-aac-v1" : ""));
        }

        foreach (var movie in movies)
        {
            check();
            try
            {
                string final = Path.Combine(output, movie.Name);
                if (SameIndex(movie, finished.Find(movie.Name))) ready++;
                else if (Path.Exists(final) || Path.Exists(Path.ChangeExtension(final, ".json")))
                {
                    failed++;
                    lastError = "DestinationConflict";
                }
                else
                {
                    string key = CacheKey(edits.FileFor(movie.Name));
                    if (previous.TryGetValue(key, out var retry) && retry.At > DateTime.UtcNow.Ticks)
                    {
                        failed++;
                        next[key] = retry;
                        lastError ??= $"{retry.Stage} 0x{retry.Code:X8}";
                    }
                    else queue.Add((movie, key));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
                lastError = $"Scan 0x{e.HResult:X8}";
            }
        }

        var batch = new List<Rhythm.Effects>();
        int pending = queue.Count;
        void Status(bool active) => AtomicJson(status, new { pending, ready, failed, active, lastError });
        try
        {
            if (pending != 0) Status(true);
            foreach (var (movie, key) in queue)
            {
                check();
                var stage = Stage.Input;
                try
                {
                    string source = edits.FileFor(movie.Name);
                    if (CacheKey(source) != key) throw new IOException();
                    using var media = File.OpenRead(source);
                    using var index = File.OpenRead(Path.ChangeExtension(source, ".json"));
                    if (!SameIndex(movie, edits.Find(movie.Name))) throw new InvalidDataException();
                    Verify(source, movie);
                    var chapters = movie.Rounds.Select(ToChapter).ToArray();
                    var cuts = Boundaries(originals, movie);
                    check();
                    string work = ChildDirectory(scratch, Guid.NewGuid().ToString("N"));
                    try
                    {
                        string temp = Path.Combine(work, movie.Name);
                        string side = Path.ChangeExtension(temp, ".json");
                        stage = Stage.Decode;
                        void RunStage(string[] args)
                        {
                            check();
                            bool decoding = stage == Stage.Decode;
                            if (!decoding) stage = Stage.Render;
                            run(args, work);
                            check();
                            stage = decoding ? Stage.Analysis : Stage.Timeline;
                        }
                        var effects = Rhythm.Encode(source, Track(movie.Name), chapters, cuts, temp, RunStage, check,
                            platformClip: moments?.Contains(movie.Name) == true);
                        check();
                        stage = Stage.Validate;
                        CheckDirectory(work);
                        Verify(temp, movie);
                        // Rhythm changes no frame positions. Preserve the locked v1 index byte for byte.
                        using (var stream = File.Open(side, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            index.CopyTo(stream);
                        if (!SameIndex(movie, new Library(work, "").Find(movie.Name))) throw new InvalidDataException();

                        check();
                        stage = Stage.Publish;
                        CheckDirectory(output);
                        if (CacheKey(source) != key) throw new IOException();
                        string final = Path.Combine(output, movie.Name);
                        string targetIndex = Path.ChangeExtension(final, ".json");
                        File.Move(side, targetIndex);
                        try { File.Move(temp, final); }
                        catch { File.Delete(targetIndex); throw; }
                        batch.Add(effects);
                    }
                    finally { Directory.Delete(work, recursive: true); }
                    ready++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    failed++;
                    lastError = $"{stage} 0x{e.HResult:X8}";
                    next[key] = new Retry(DateTime.UtcNow.AddDays(1).Ticks, stage, e.HResult);
                }
                pending--;
                if (pending != 0) Status(true);
            }
        }
        finally
        {
            Status(false);
            // Keep anonymous totals for the last completed batch, never paths or playback data.
            if (batch.Count > 0) AtomicJson(Path.Combine(scratch, "last-render.json"), new
            {
                movies = batch.Count, hits = batch.Sum(b => b.Hits), alignedHits = batch.Sum(b => b.AlignedHits),
                cuts = batch.Sum(b => b.Cuts), alignedCuts = batch.Sum(b => b.AlignedCuts),
                transitions = batch.Sum(b => b.Transitions), swipes = batch.Sum(b => b.Swipes)
            });
            if (next.Count != previous.Count || next.Any(kv => !previous.Contains(kv))) AtomicJson(cache, next);
        }
    }

    internal static Chapter ToChapter(Player.Chapter c) =>
        new(c.Round, c.Kills, c.StartFrame, c.Frames, c.KillFrames);

    internal static bool SameIndex(Movie source, Movie? other) => other != null && source.Map == other.Map &&
        source.TotalFrames == other.TotalFrames && source.Rounds.Length == other.Rounds.Length &&
        source.Rounds.Zip(other.Rounds).All(pair =>
        {
            var (a, b) = pair;
            return a.Round == b.Round && a.Kills == b.Kills && a.StartFrame == b.StartFrame &&
                a.Frames == b.Frames && a.KillFrames.SequenceEqual(b.KillFrames);
        });

    internal static double[] Verify(string path, Movie movie)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        var video = Mp4.Video(path);
        if (video.Frames != movie.TotalFrames || Math.Abs(video.Duration * movie.Fps - movie.TotalFrames) > .01)
            throw new InvalidDataException();
        return video.Keys;
    }

    // Replay QuickCut's plan only when it explains the entire edited timeline.
    // Otherwise the edited index alone still identifies every change of round.
    internal static int[] Boundaries(Library originals, Movie edit)
    {
        int[] fallback = edit.Rounds.Skip(1).Select(c => c.StartFrame).ToArray();
        try
        {
            var original = originals.Find(edit.Name);
            if (original == null || original.Map != edit.Map || original.Rounds.Length != edit.Rounds.Length)
                return fallback;
            int last = -1;
            int[] keys = Array.ConvertAll(Verify(originals.FileFor(edit.Name), original), time =>
            {
                int frame = (int)Math.Round(time * original.Fps);
                if (frame <= last || frame >= original.TotalFrames || Math.Abs(time * original.Fps - frame) > .01)
                    throw new InvalidDataException();
                return last = frame;
            });
            var cuts = new List<int>();
            int cursor = 0;
            foreach (var (source, target) in original.Rounds.Zip(edit.Rounds))
            {
                if (source.Round != target.Round || source.Kills != target.Kills || target.StartFrame != cursor)
                    return fallback;
                var marks = new List<int>();
                foreach (var (start, end) in QuickCut.Windows(ToChapter(source), keys))
                {
                    if (Array.BinarySearch(keys, start) < 0) return fallback;
                    if (cursor != 0) cuts.Add(cursor);
                    foreach (int hit in source.KillFrames)
                        if (hit >= start && hit < end) marks.Add(cursor + hit - start);
                    cursor += end - start;
                }
                if (cursor != target.StartFrame + target.Frames || !marks.SequenceEqual(target.KillFrames))
                    return fallback;
            }
            return cursor == edit.TotalFrames ? cuts.ToArray() : fallback;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return fallback;
        }
    }

    private static Dictionary<string, Retry> ReadRetries(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return [];
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        if (file.Length > 4 * 1024 * 1024) return [];
        try { return Store.Read<Dictionary<string, Retry>>(path); }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return []; }
    }
}
