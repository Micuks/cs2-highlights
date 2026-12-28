using CsHighlights.Player;

namespace CsHighlights.History;

// An offline PC may come back on another day. Freeze the requested calendar
// range until the first uninterrupted pass; subsequent passes are rolling.
internal sealed record PerfectBatch(DateTimeOffset Through)
{
    public static PerfectBatch? Pending(string folder, DateTimeOffset now)
    {
        var file = new FileInfo(Path.Combine(folder, "perfect-request.json"));
        if (!file.Exists || file.Length > 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        try
        {
            var job = Store.Read<PerfectBatch>(file.FullName);
            string path = Path.Combine(folder, "perfect-result.json");
            if (job == null || job.Through > now || job.Through.Year < 2012) return null;
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) >= file.LastWriteTimeUtc) return null;
            return job;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public void Complete(string folder, string output, PerfectBackfill history, int errors, Action check)
    {
        check();
        var cut = new Library(Path.Combine(output, "集锦"), "");
        var music = new Library(Path.Combine(output, "集锦", "节奏版"), "");
        var rows = history.Items.Select(r =>
        {
            check();
            var original = r.File == null ? null : new Library(output, "").Find(r.File);
            var film = r.File == null ? null : cut.Find(r.File);
            var mix = r.File == null ? null : music.Find(r.File);
            bool Valid(Movie? m) => m != null && r.Available > 0 && m.Map == r.Map &&
                m.Rounds.Length == r.Available && m.Rounds.All(c => c.Kills >= 3);
            return new
            {
                r.Start,
                r.Map,
                r.Expected,
                r.Available,
                r.Proof,
                r.Legacy,
                r.HasReport,
                r.HasDemo,
                original = Valid(original),
                cut = Valid(film),
                rhythm = Valid(mix)
            };
        }).ToArray();
        EditQueue.AtomicJson(Path.Combine(folder, "perfect-result.json"), new
        {
            summary = history.Counts,
            completedAt = DateTimeOffset.Now,
            errors,
            originals = rows.Count(r => r.original),
            cuts = rows.Count(r => r.cut),
            rhythm = rows.Count(r => r.rhythm),
            matches = rows
        });
    }
}
