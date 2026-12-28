using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CsHighlights.Player;

namespace CsHighlights.History;

internal static class EditQueue
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static void Run(string root, Action check, Action<string[], string> run,
        IReadOnlySet<string>? verifiedMatches = null)
    {
        check();
        root = Path.GetFullPath(root);
        CheckDirectory(root);
        var output = ChildDirectory(root, "集锦");
        var scratch = ChildDirectory(ChildDirectory(root, ".work"), "quickcut");
        var status = Path.Combine(output, "status.json");
        var cache = Path.Combine(scratch, "retry-v1.json");
        var previous = ReadCache(cache);
        var next = new Dictionary<string, long>();
        var originals = new Library(root, "");
        var edits = new Library(output, "").List().ToDictionary(m => m.Name);
        var queue = new List<(Movie Movie, string Key)>();
        int ready = 0, failed = 0, unchanged = 0;

        // Library validates the recorder's filename, map, index version and frame boundaries.
        // Single-directory enumeration also excludes our own edits and individual exports.
        foreach (var movie in originals.List())
        {
            bool unmarked = movie.Rounds.All(c => c.KillFrames.Length == 0);
            if (movie.Rounds.Length == 0 || unmarked && verifiedMatches?.Contains(movie.Name) != true) continue;
            check();
            try
            {
                if (edits.TryGetValue(movie.Name, out var edit) && SameRounds(movie, edit) &&
                    (!unmarked || SameTimeline(movie, edit)))
                {
                    ready++;
                    continue;
                }
                string final = Path.Combine(output, movie.Name);
                if (Path.Exists(final) || Path.Exists(Path.ChangeExtension(final, ".json")))
                {
                    failed++; // Partial, unrelated or invalid destination. Never replace it.
                    continue;
                }
                string key = Fingerprint(originals.FileFor(movie.Name));
                if (previous.TryGetValue(key, out long retry) && (retry == 0 || retry > DateTime.UtcNow.Ticks))
                {
                    next[key] = retry;
                    if (retry == 0) unchanged++;
                    else failed++;
                }
                else queue.Add((movie, key));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; }
        }

        int pending = queue.Count;
        void Status(bool active) => AtomicJson(status, new { pending, ready, failed, unchanged, active });
        try
        {
            if (pending != 0) Status(true);
            foreach (var (movie, key) in queue)
            {
                check();
                try
                {
                    if (Encode(originals.FileFor(movie.Name), movie, key, output, scratch, check, run)) ready++;
                    else
                    {
                        next[key] = 0; // Already as short as the current cutting rules allow.
                        unchanged++;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    next[key] = DateTime.UtcNow.AddDays(1).Ticks;
                    failed++;
                }
                pending--;
                if (pending != 0) Status(true);
            }
        }
        finally
        {
            Status(false);
            // Only unchanged or failed jobs need memory across runs. Prune obsolete keys.
            if (next.Count != previous.Count || next.Any(kv => !previous.Contains(kv)))
                AtomicJson(cache, next);
        }
    }

    private static bool Encode(string input, Movie movie, string key, string output, string scratch,
        Action check, Action<string[], string> run)
    {
        if (Fingerprint(input) != key) throw new IOException();
        using var media = File.OpenRead(input);
        using var index = File.OpenRead(Path.ChangeExtension(input, ".json"));
        if (Fingerprint(input) != key) throw new IOException();
        var chapters = movie.Rounds.Select(c => new Chapter(c.Round, c.Kills, c.StartFrame, c.Frames, c.KillFrames)).ToArray();
        string work = ChildDirectory(scratch, Guid.NewGuid().ToString("N"));
        try
        {
            string temp = Path.Combine(work, movie.Name);
            string side = Path.ChangeExtension(temp, ".json");
            Chapter[] rounds;
            bool started = false;
            void RunPart(string[] args)
            {
                check();
                started = true;
                run(args, work);
            }
            // QuickCut verifies the frame count, 60 fps timebase and every chapter IDR
            // before reporting an unchanged timeline, including chapters without markers.
            try { rounds = QuickCut.Encode(input, movie.TotalFrames, chapters, temp, RunPart); }
            catch (InvalidOperationException) when (!started)
            {
                if (chapters.Any(c => c.KillFrames.Length != 0)) return false;
                // Only verified legacy recordings can enter this branch. Check the
                // locked sidecar again and preserve both streams without transcoding.
                var locked = new Library(Path.GetDirectoryName(input)!, "").Find(movie.Name);
                if (locked == null || !SameRounds(movie, locked) || !SameTimeline(movie, locked))
                    throw new InvalidDataException("Legacy recording changed.");
                CopyRecording(media, temp, movie, check);
                rounds = chapters;
            }

            check();
            CheckDirectory(work);
            int totalFrames = rounds.Sum(c => c.Frames);
            var data = new { version = 1, movie.Map, movie.Fps, totalFrames, rounds };
            using (var stream = File.Open(side, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, data, Json);
            var edit = new Library(work, "").Find(movie.Name);
            if (edit == null || !SameRounds(movie, edit) || edit.TotalFrames != totalFrames)
                throw new InvalidDataException("Invalid edited index.");

            check();
            CheckDirectory(output);
            if (Fingerprint(input) != key) throw new IOException();
            string final = Path.Combine(output, movie.Name);
            string targetIndex = Path.ChangeExtension(final, ".json");
            // The player discovers movies by MP4. Publish its index first and the video last.
            File.Move(side, targetIndex);
            try { File.Move(temp, final); }
            catch { File.Delete(targetIndex); throw; }
            return true;
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static bool SameRounds(Movie source, Movie edit) => source.Map == edit.Map &&
        source.Rounds.Select(c => (c.Round, c.Kills, c.KillFrames.Length))
            .SequenceEqual(edit.Rounds.Select(c => (c.Round, c.Kills, c.KillFrames.Length)));

    private static bool SameTimeline(Movie source, Movie copy) => source.Size == copy.Size &&
        source.TotalFrames == copy.TotalFrames && source.Rounds.Select(c => (c.StartFrame, c.Frames))
            .SequenceEqual(copy.Rounds.Select(c => (c.StartFrame, c.Frames)));

    private static void CopyRecording(FileStream source, string temp, Movie movie, Action check)
    {
        using (var target = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            byte[] buffer = new byte[256 * 1024];
            int count;
            while ((count = source.Read(buffer)) > 0)
            {
                check();
                target.Write(buffer.AsSpan(0, count));
            }
            if (target.Length != movie.Size) throw new InvalidDataException("Incomplete recording.");
        }
        check();
        var video = Mp4.Video(temp);
        if (video.Frames != movie.TotalFrames || Math.Abs(video.Duration * movie.Fps - movie.TotalFrames) > .01 ||
            movie.Rounds.Any(c => !video.Keys.Any(t => Math.Abs(t * movie.Fps - c.StartFrame) < .01)))
            throw new InvalidDataException("Invalid copied timeline.");
    }

    internal static string Fingerprint(string input)
    {
        var video = new FileInfo(input);
        var index = new FileInfo(Path.ChangeExtension(input, ".json"));
        if ((video.Attributes | index.Attributes).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        string stamp = $"{video.Name}|{video.Length}|{video.LastWriteTimeUtc.Ticks}|{index.Length}|{index.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
    }

    internal static void CheckDirectory(string path)
    {
        for (DirectoryInfo? dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
    }

    internal static string ChildDirectory(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        CheckDirectory(path);
        return path;
    }

    private static Dictionary<string, long> ReadCache(string path)
    {
        if (!File.Exists(path)) return [];
        var file = new FileInfo(path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        if (file.Length > 4 * 1024 * 1024) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllBytes(path)) ?? []; }
        catch (JsonException) { return []; }
    }

    internal static void AtomicJson(string path, object value)
    {
        CheckDirectory(Path.GetDirectoryName(path)!);
        if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, value, Json);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
