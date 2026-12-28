using System.Globalization;
using CsHighlights.Player;

namespace CsHighlights.History;

internal sealed record PerfectCounts(DateTimeOffset From, DateTimeOffset Through, int Reports,
    int Demos, int Ready, int Waiting, int Partial, int NoHighlights, int Legacy, int Undated);

internal sealed record PerfectRow(DateTimeOffset Start, string Map, int Expected, int Available,
    string? File, string? Proof, bool Legacy, bool HasReport, bool HasDemo);

internal sealed class PerfectBackfill
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly Dictionary<string, PerfectRow> rows = [];
    private readonly Dictionary<string, string> byGame = [];
    private readonly Dictionary<string, string> byMovie = [];
    private readonly Dictionary<string, PerfectRow> archivedMoments = new(StringComparer.OrdinalIgnoreCase);
    private readonly PerfectReports reports;
    private readonly HashSet<string> undated = [];
    private readonly DateTimeOffset from, through;

    public PerfectBackfill(PerfectReports reports, DateTimeOffset through)
    {
        this.reports = reports;
        this.through = through;
        from = new DateTimeOffset(through.Date.AddMonths(-3), through.Offset);
        foreach (var r in reports.Values.Where(r => Includes(r.Start)))
            rows.Add(r.Key, new(r.Start, r.Map, r.Count, 0, null, null, false, true, false));
    }

    public static bool IsPerfect(Game g) => string.Equals(g.Source, "perfectworld", StringComparison.OrdinalIgnoreCase);
    internal bool Includes(DateTimeOffset time) => time >= from && time <= through;
    public bool Eligible(Game g) => byGame.TryGetValue(g.Id, out string? key) &&
        rows[key].File == null && rows[key].Expected > 0;
    public bool Imported(Game g) => byGame.ContainsKey(g.Id);

    public Game Identify(Game game, bool knownDate)
    {
        if (!IsPerfect(game)) return game;
        var r = reports.ForDemo(game.File);
        if (r != null && !string.Equals(r.Map, game.Map, StringComparison.OrdinalIgnoreCase)) r = null;
        if (r == null && !knownDate)
        {
            undated.Add(game.Id);
            return game;
        }
        if (r != null) game = game with { Date = r.Start };
        if (!Includes(game.Date)) return game;
        if (r == null)
        {
            var same = reports.Values.Where(x => x.Map == game.Map &&
                Math.Abs((x.Start - game.Date).TotalSeconds) < 2).Take(2).ToArray();
            if (same.Length == 1) r = same[0];
        }
        string key = r?.Key ?? Store.Hash("demo/" + game.Id);
        var counts = game.Rounds().Select(g => g.Count()).ToArray();
        if (r is { Incomplete: true } && counts.Length > 0)
        {
            // The API may omit a kill column. Only a parsed demo can complete that scoreboard.
            if (!rows.TryGetValue(key, out var partial) || partial.HasDemo ||
                counts.Count(k => k == 3) < r.Three || counts.Count(k => k == 4) < r.Four ||
                counts.Count(k => k == 5) < r.Five) return game;
            rows[key] = partial with { Expected = counts.Length, HasDemo = true };
        }
        else if (rows.TryGetValue(key, out var existing))
        {
            if (existing.HasDemo || (counts.Length != 0 && r != null && !r.Matches(counts))) return game;
            rows[key] = existing with { HasDemo = true };
        }
        else rows.Add(key, new(game.Date, game.Map, counts.Length, 0, null, null, false, false, true));
        byGame[game.Id] = key;
        return game;
    }

    public void Rendered(Game game, Receipt receipt)
    {
        if (!byGame.TryGetValue(game.Id, out var key)) return;
        rows[key] = rows[key] with { File = receipt.File, Available = receipt.Rounds.Length };
    }

    public IReadOnlySet<string> NativeNames => byMovie.Keys.Concat(archivedMoments.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> MomentNames => Movies.Where(r => r.Proof == "moment")
        .Select(r => r.File!).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<KeyValuePair<string, PerfectRow>> CompleteRecordings => rows.Where(pair =>
        pair.Value is { HasReport: true, File: not null, Expected: > 0 } row && row.Expected == row.Available);

    public IEnumerable<PerfectRow> Movies => byMovie.Values.Select(k => rows[k]).Concat(archivedMoments.Values);
    public IEnumerable<PerfectRow> Items => rows.Values.OrderByDescending(r => r.Start);

    public void MatchMoments(string output, string player, Action check, Action<string[], string>? run = null)
    {
        if (!Directory.Exists(Path.Combine(output, "完美时刻"))) return;
        foreach (var report in reports.Values.OrderByDescending(r => r.Start))
        {
            // Existing clips keep their attribution after the reporting window moves.
            // Never generate older movies or count them in current totals.
            bool archive = !rows.TryGetValue(report.Key, out var row);
            if (archive && (run != null || report.Start >= from || report.Count == 0)) continue;
            if (!archive && row is not { HasDemo: false, File: null, Expected: > 0 }) continue;
            check();
            try
            {
                var film = PerfectMoments.FindOrImport(output, player, report, check, run);
                if (film == null) continue;
                if (archive)
                    archivedMoments[film.Name] = new(report.Start, report.Map, report.Count, film.Rounds.Length,
                        film.Name, "moment", false, true, false);
                else if (byMovie.TryAdd(film.Name, report.Key))
                    rows[report.Key] = row! with { File = film.Name, Available = film.Rounds.Length, Proof = "moment" };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException or TimeoutException) { /* Leave this receipt for a later scan. */ }
        }
    }

    public PerfectCounts Counts => new(from, through, rows.Values.Count(r => r.HasReport),
        rows.Values.Count(r => r.HasDemo), rows.Values.Count(r => r.File != null),
        rows.Values.Count(r => r.Expected > 0 && r.File == null),
        rows.Values.Count(r => r.Available > 0 && r.Available < r.Expected),
        rows.Values.Count(r => r.Expected == 0), rows.Values.Count(r => r.Legacy), undated.Count);

    private static bool Plain(FileInfo file, int limit)
    {
        if (!file.Exists || file.Length < 1 || file.Length > limit ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        EditQueue.CheckDirectory(file.DirectoryName!);
        return true;
    }

    // The recorder names its file at Live match and writes Ready after mux.
    // The date in an edited MP4's mtime is never the match date.
    private static Dictionary<string, DateTime> Completed(string home, string filename, Action check)
    {
        var names = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var file = new FileInfo(Path.Combine(home, filename));
        if (!Plain(file, 64 * 1024 * 1024)) return names;
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        int n = 0;
        while (reader.ReadLine() is string line)
        {
            if (++n % 512 == 0) check();
            const string marker = " Ready: ";
            if (line.Length is < 35 or > 180 || !line.AsSpan(23).StartsWith(marker) ||
                !DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", Culture, DateTimeStyles.None, out DateTime time)) continue;
            names[line[(23 + marker.Length)..]] = time;
        }
        return names;
    }

    // A dated Arena game log alone is insufficient. Require activity during this
    // recording and its performance report at the recorder's actual game end.
    private static bool Corroborated(string gameDir, string player, DateTime start, DateTime end, Action check)
    {
        if ((end - start).TotalMinutes is < 2 or > 180) return false;
        var log = new FileInfo(Path.Combine(gameDir, $"pwa_{player}_{start:yyyyMMdd}.log"));
        if (!Plain(log, 64 * 1024 * 1024)) return false;
        bool nearStart = false, nearEnd = false;
        int n = 0;
        foreach (string line in File.ReadLines(log.FullName))
        {
            if (++n % 512 == 0) check();
            if (line.Length is < 20 or > 2048) continue;
            bool activity = line.AsSpan(15).StartsWith("[Client]") || line.AsSpan(15).StartsWith("[Networking]");
            bool finish = line.AsSpan(15).StartsWith("[VProf]") && line.Contains("Performance report", StringComparison.Ordinal);
            if (!activity && !finish) continue;
            if (!DateTime.TryParseExact(start.Year + " " + line[..14], "yyyy MM/dd HH:mm:ss", Culture,
                    DateTimeStyles.None, out var time)) continue;
            if (time < start.AddDays(-300)) time = time.AddYears(1);
            if (activity && time >= start && time <= start.AddMinutes(3)) nearStart = true;
            if (finish && Math.Abs((time - end).TotalSeconds) <= 12) nearEnd = true;
            if (nearStart && nearEnd) return true;
        }
        return false;
    }

    public void MatchRecordings(string home, string videoRoot, string gameDir, string player,
        IReadOnlySet<string> otherExports, Action check)
    {
        var complete = Completed(home, "events.log.old", check);
        foreach (var item in Completed(home, "events.log", check)) complete[item.Key] = item.Value;
        foreach (var film in new Library(videoRoot, "").List())
        {
            check();
            try
            {
                if (film.Rounds.Length == 0 || otherExports.Contains(film.Name) || !complete.TryGetValue(film.Name, out var end) ||
                    !DateTime.TryParseExact(film.Name[..23], "yyyy-MM-dd HH-mm-ss-fff", Culture,
                        DateTimeStyles.AssumeLocal, out DateTime begin)) continue;
                DateTimeOffset start = begin;
                if (!Includes(start)) continue;
                var matches = rows.Where(pair => pair.Value.Map == film.Map &&
                    Math.Abs((pair.Value.Start - start).TotalSeconds) <= 20).Take(2).ToArray();
                if (matches.Length > 1) continue;
                string key, proof;
                if (matches.Length == 1)
                {
                    (key, var row) = matches[0];
                    if (row.File != null || row.Expected < film.Rounds.Length || !row.HasReport) continue;
                    var report = reports.Values.Single(r => r.Key == key);
                    if (!report.Matches(film.Rounds.Select(r => r.Kills))) continue;
                    proof = "report";
                }
                else
                {
                    if (!Corroborated(gameDir, player, begin, end, check)) continue;
                    key = Store.Hash("local/" + film.Name);
                    proof = "log";
                }
                var video = Mp4.Video(Path.Combine(videoRoot, film.Name));
                if (video.Frames != film.TotalFrames || Math.Abs(video.Duration * film.Fps - film.TotalFrames) > .01) continue;
                var item = rows.GetValueOrDefault(key) ?? new PerfectRow(start, film.Map, film.Rounds.Length, 0, null, null, false, false, false);
                rows[key] = item with
                {
                    Available = film.Rounds.Length,
                    File = film.Name,
                    Proof = proof,
                    Legacy = film.Rounds.All(c => c.KillFrames.Length == 0)
                };
                byMovie[film.Name] = key;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            { /* Skip unavailable files without hiding other matches. */ }
        }
    }
}
