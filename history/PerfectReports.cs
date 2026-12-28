using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.History;

// Only keep enough of a scoreboard to identify this player's own rounds.
// Neither a scoreboard nor a file timestamp supplies a kill frame.
internal sealed record PerfectReport(string Key, DateTimeOffset Start, string Map, int Three, int Four, int Five)
{
    public bool Incomplete { get; init; }
    public int Count => Three + Four + Five;

    public bool Matches(IEnumerable<int> counts)
    {
        var values = counts.ToArray();
        return values.Length > 0 && values.All(v => v is 3 or 4 or 5) &&
            values.Count(v => v == 3) <= Three && values.Count(v => v == 4) <= Four &&
            values.Count(v => v == 5) <= Five;
    }

    internal static string KeyFor(string id)
    {
        if (id.StartsWith("PVP@", StringComparison.OrdinalIgnoreCase)) id = id[4..];
        if (!Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]{1,128}\z")) throw new InvalidDataException();
        return Store.Hash("pw/" + id);
    }

    public static PerfectReport? Parse(JsonElement item, string player)
    {
        static bool Field(JsonElement v, string property, out JsonElement node)
        {
            node = default;
            return v.ValueKind == JsonValueKind.Object && v.TryGetProperty(property, out node);
        }
        static string Value(JsonElement node, string key) =>
            Field(node, key, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : "";
        static int Number(JsonElement node, string key) =>
            int.TryParse(Value(node, key), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= 1000 ? n : -1;
        bool native = Field(item, "report", out var match);
        if (!native)
        {
            if (Value(item, "platform") != "pwa") return null;
            match = item;
        }
        string id = Value(match, "match_id");
        if (id.Length == 0) id = Value(item, "match_id");
        string map = Value(match, native ? "map" : "map_name").ToLowerInvariant();
        if (!Regex.IsMatch(map, @"\A[a-z0-9_-]{1,56}\z") ||
            !long.TryParse(Value(match, native ? "match_starttime" : "started_at"), NumberStyles.None,
                CultureInfo.InvariantCulture, out long start) || !Field(match, "players", out var players) ||
            players.ValueKind != JsonValueKind.Array || players.GetArrayLength() is < 1 or > 128) return null;
        if (start is >= 1300000000 and <= 4102444800) start *= 1000;
        if (start is < 1300000000000 or > 4102444800000) return null;
        var rows = players.EnumerateArray().Where(p => Value(p, native ? "user_id" : "steam_id") == player).ToArray();
        if (rows.Length != 1) return null;
        var row = rows[0];
        if (!native && !Field(row, "multi_kills", out row)) return null;
        int a = Number(row, native ? "three_kill" : "3"), b = Number(row, native ? "four_kill" : "4");
        int c = Number(row, native ? "five_kill" : "5");
        if (Math.Min(a, Math.Min(b, c)) < 0 || a + b + c > 1000) return null;
        try { return new(KeyFor(id), DateTimeOffset.FromUnixTimeMilliseconds(start), map, a, b, c); }
        catch (InvalidDataException) { return null; }
    }
}

internal sealed class PerfectReports
{
    private readonly Dictionary<string, PerfectReport> reports = new(StringComparer.Ordinal);
    private readonly HashSet<string> ambiguous = new();
    private readonly Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
    public IEnumerable<PerfectReport> Values => reports.Values.Where(r => !ambiguous.Contains(r.Key));
    public int BadInputs { get; private set; }

    internal void Add(PerfectReport r, string? stem = null)
    {
        if (reports.TryGetValue(r.Key, out var old) && old != r)
        {
            if (old.Incomplete != r.Incomplete && old.Map == r.Map &&
                old.Start.ToUnixTimeSeconds() == r.Start.ToUnixTimeSeconds())
                old = r = old.Incomplete ? r : old;
            // The normalized export has second precision, native reports have milliseconds.
            if ((old with { Start = r.Start }) != r || old.Start.ToUnixTimeSeconds() != r.Start.ToUnixTimeSeconds())
                ambiguous.Add(r.Key);
            else if (old.Start.Millisecond != 0) r = old;
        }
        reports[r.Key] = r;
        if (stem != null)
            files[stem] = files.TryGetValue(stem, out var key) && key != r.Key ? "" : r.Key;
    }

    public PerfectReport? ForDemo(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        if (files.TryGetValue(stem, out string? key))
            return key != "" && !ambiguous.Contains(key) ? reports.GetValueOrDefault(key) : null;
        var found = new HashSet<string>();
        // The Arena client appends a cup id to the match id before writing ZIP files.
        foreach (string s in new[] { stem, Regex.Replace(stem, @"_[0-9]+$", "") })
        {
            try
            {
                var candidate = PerfectReport.KeyFor(s);
                if (reports.ContainsKey(candidate) && !ambiguous.Contains(candidate)) found.Add(candidate);
            }
            catch (InvalidDataException) { }
        }
        return found.Count == 1 ? reports[found.Single()] : null;
    }

    public void ReadFile(string path, string player, Action check)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is < 2 or > 16 * 1024 * 1024 ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            EditQueue.CheckDirectory(file.DirectoryName!);
            check();
            using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 48 });
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                    if (PerfectReport.Parse(item, player) is { } r) Add(r);
            }
            else if (PerfectReport.Parse(root, player) is { } report)
            {
                const string suffix = ".metadata.json";
                string? stem = file.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ?
                    file.Name[..^suffix.Length] : null;
                if (stem != null && stem.EndsWith(".dem", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
                Add(report, stem);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        { BadInputs++; }
    }

    // reportData is a single, replaceable file. Retain only the allowlisted fields,
    // scoped to the pinned player. This step never opens a video or launches CS2.
    public static DateTimeOffset? Remember(string pw, string folder, string player)
    {
        string path = Path.Combine(pw, "cache", "reportData");
        if (!File.Exists(path)) return null;
        var current = new PerfectReports();
        current.ReadFile(path, player, () => { });
        if (current.Values.Take(2).ToArray() is not [var report]) return null;
        string archive = EditQueue.ChildDirectory(folder, "pw-reports");
        string target = Path.Combine(archive, Store.Hash(player + report.Key) + ".json");
        if (!File.Exists(target)) EditQueue.AtomicJson(target, report);
        // The archived timestamp survives a game veto in this scan. Merely
        // re-reading the same local scoreboard must not cause repeated syncs.
        return File.GetLastWriteTimeUtc(target);
    }

    public static PerfectReports Load(string pw, string replays, string folder, string player, Action check)
    {
        var index = new PerfectReports();
        string archive = Path.Combine(folder, "pw-reports");
        if (Directory.Exists(archive))
        {
            EditQueue.CheckDirectory(archive);
            foreach (var file in new DirectoryInfo(archive).EnumerateFiles("*.json"))
            {
                check();
                if (file.Length > 4096 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try
                {
                    var r = Store.Read<PerfectReport>(file.FullName);
                    if (r is
                        {
                            Key.Length: 64, Map.Length: > 0 and <= 56, Three: >= 0 and <= 1000,
                            Four: >= 0 and <= 1000, Five: >= 0 and <= 1000
                        } && file.Name == Store.Hash(player + r.Key) + ".json") index.Add(r, r.Key);
                }
                catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { index.BadInputs++; }
            }
        }
        index.ReadFile(Path.Combine(pw, "cache", "reportData"), player, check);
        foreach (string dir in new[] { Path.Combine(pw, "demo"), replays, Path.Combine(folder, "perfect-import") })
        {
            if (!Directory.Exists(dir)) continue;
            EditQueue.CheckDirectory(dir);
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MaxRecursionDepth = 2,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*.json", options))
            {
                if (file.Name.EndsWith(".metadata.json", StringComparison.OrdinalIgnoreCase) ||
                    file.Name.Equals("reportData.json", StringComparison.OrdinalIgnoreCase) ||
                    file.Name.StartsWith("pwa-", StringComparison.OrdinalIgnoreCase))
                    index.ReadFile(file.FullName, player, check);
            }
        }
        return index;
    }
}
