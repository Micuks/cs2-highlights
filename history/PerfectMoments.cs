using System.Globalization;
using System.Security.Cryptography;
using CsHighlights.Player;

namespace CsHighlights.History;

// A platform video covers a specific round, never the whole Demo. Keep it in
// the gallery, away from the recording and replay input directories.
internal static class PerfectMoments
{
    private sealed record Clip(string File, int Round, int Kills, long Size, string Sha256, double Duration);
    private sealed record Receipt(int Version, string Key, Clip[] Clips);
    private sealed record Publication(string File, string Fingerprint);

    private static bool Small(string path) => new FileInfo(path) is { Exists: true, Length: > 0 and <= 8192 } f
        && !f.Attributes.HasFlag(FileAttributes.ReparsePoint);

    internal static Movie? FindOrImport(string root, string player, PerfectReport report, Action check,
        Action<string[], string>? run)
    {
        string raw = Path.Combine(root, "完美时刻");
        if (!Directory.Exists(raw) || report.Incomplete || report.Count == 0 ||
            !System.Text.RegularExpressions.Regex.IsMatch(report.Map, @"\A[a-z0-9_-]{1,56}\z")) return null;
        string index = Path.Combine(raw, Store.Hash(player + report.Key) + ".json");
        if (!Small(index)) return null;
        EditQueue.CheckDirectory(raw);
        var receipt = Store.Read<Receipt>(index);
        if (receipt is not { Version: 1, Clips.Length: >= 1 and <= 10 } || receipt.Key != report.Key) return null;
        var clips = receipt.Clips;
        string start = report.Start.LocalDateTime.ToString("yyyy-MM-dd HH-mm-ss-fff", CultureInfo.InvariantCulture);
        string prefix = start + "_" + report.Map;
        int previous = 0;
        foreach (var clip in clips)
        {
            if (clip is not { Kills: >= 3 and <= 5, Round: >= 1 and <= 1000, Size: >= 4096 and <= 268435456,
                              Sha256.Length: 64, Duration: >= 1 and <= 179 } || clip.Round <= previous ||
                clip.File != $"{prefix}_R{clip.Round:00}_{clip.Kills}K.mp4") return null;
            previous = clip.Round;
        }
        if (!report.Matches(clips.Select(c => c.Kills))) return null;
        string name = $"{prefix}_{clips.Max(c => c.Kills)}K_{clips.Length}R.mp4";
        string gallery = Path.Combine(root, "集锦"), path = Path.Combine(gallery, name);
        string published = Path.ChangeExtension(index, ".published");
        if (Directory.Exists(gallery)) EditQueue.CheckDirectory(gallery);
        var library = new Library(gallery, "");
        if (File.Exists(path))
        {
            if (!Small(published) || Store.Read<Publication>(published) is not { } stamp ||
                stamp.File != name || stamp.Fingerprint != EditQueue.Fingerprint(path)) return null;
            var movie = library.Find(name);
            return movie != null && movie.Rounds.Length == clips.Length &&
                movie.Rounds.Zip(clips).All(p => p.First.Round == p.Second.Round &&
                    p.First.Kills == p.Second.Kills && p.First.KillFrames.Length == 0) ? movie : null;
        }
        if (run == null || Path.Exists(Path.ChangeExtension(path, ".json"))) return null;
        EditQueue.ChildDirectory(root, "集锦");
        string scratch = EditQueue.ChildDirectory(EditQueue.ChildDirectory(root, ".work"), "history");
        string work = EditQueue.ChildDirectory(scratch, Guid.NewGuid().ToString("N"));
        var locks = new List<FileStream>();
        try
        {
            string temp = Path.Combine(work, name);
            var inputs = new List<(int Round, int Kills, string Path, double Duration)>();
            Chapter[]? chapters = null;
            foreach (var clip in clips)
            {
                check();
                var file = new FileInfo(Path.Combine(raw, clip.File));
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length != clip.Size)
                    throw new InvalidDataException();
                var handle = file.OpenRead();
                locks.Add(handle);
                if (Convert.ToHexString(SHA256.HashData(handle)) != clip.Sha256) throw new InvalidDataException();
                var v = Mp4.Video(file.FullName);
                if (!Mp4.HasAudio(file.FullName) || Math.Abs(v.Duration - clip.Duration) > .35 ||
                    v.Duration is < 1 or > 180 || v.Keys.Length == 0 || v.Keys[0] != 0)
                    throw new InvalidDataException();
                if (clips.Length == 1 && Math.Abs(v.Duration * 60 - v.Frames) < .01)
                {
                    File.Copy(file.FullName, temp);
                    File.SetLastWriteTimeUtc(temp, DateTime.UtcNow);
                    chapters = [new(clip.Round, clip.Kills, 0, v.Frames, [])];
                }
                inputs.Add((clip.Round, clip.Kills, file.FullName, v.Duration));
            }
            chapters ??= Render.JoinMoments(inputs.ToArray(), temp, args => run(args, work));
            int frames = chapters.Sum(c => c.Frames);
            string side = Path.ChangeExtension(temp, ".json");
            Store.Save(side, new { version = 1, report.Map, fps = 60, totalFrames = frames, rounds = chapters });
            var built = new Library(work, "").Find(name);
            if (built == null || built.Rounds.Length != clips.Length || built.TotalFrames != frames)
                throw new InvalidDataException();
            check();
            EditQueue.CheckDirectory(gallery);
            string dest = Path.ChangeExtension(path, ".json");
            if (Path.Exists(dest) || Path.Exists(path)) return null;
            EditQueue.AtomicJson(published, new Publication(name, EditQueue.Fingerprint(temp)));
            File.Move(side, dest);
            try { File.Move(temp, path); }
            catch { File.Delete(dest); throw; }
            return library.Find(name);
        }
        finally
        {
            foreach (var handle in locks) handle.Dispose();
            Directory.Delete(work, recursive: true);
        }
    }
}
