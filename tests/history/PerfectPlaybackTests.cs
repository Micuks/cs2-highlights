using System.Text.Json;

namespace CsHighlights.History;

internal static class PerfectPlaybackTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Perfect playback: " + reason);
    }

    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("pw-playback-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var reports = new PerfectReports();
            reports.Add(new(PerfectReport.KeyFor("report_only"), now.AddDays(-7), "de_test", 1, 0, 0));
            var perfect = new PerfectBackfill(reports, now);
            var saved = new Dictionary<string, Receipt>();
            var current = new Game("private_checksum", "recent.ZIP", now, "de_test", "perfectworld", 64, 6000,
                [new(1, 400, true), new(1, 440, true), new(2, 2000, true), new(2, 2064, true),
                 new(2, 2100, false), new(2, 2128, true), new(4, 4000, true), new(4, 4050, true),
                 new(4, 4800, true), new(4, 5900, true)]);
            Game Other(string id) => current with { Id = id, File = id + ".dem", Date = now.AddDays(-1) };
            var older = Other("second") with { Kills = [new(1, 12, true), new(1, 72, true), new(1, 90, true)] };
            var games = new[]
            {
                older, current, Other("expired") with { Date = now.AddMonths(-4) },
                Other("different") with { Source = "5eplay" }, Other("empty") with { File = "" },
                Other("unsafe") with { File = @"C:\private\unsafe.dem" }, Other("path") with { File = "../other.dem" },
                Other("url") with { File = "link.zip?token=private" }, Other("bad") with { File = "x.txt" },
                Other("mixed") with { Kills = [new(1, 100, true), new(2, 200, true), new(2, 300, true), new(2, 400, true)] },
                Other("short") with { Kills = [new(2, 100, true), new(2, 150, true), new(2, 200, false)] },
                Other("truncated") with { End = 120 }
            }.Select(g => perfect.Identify(g, true)).Append(current).ToArray();

            string path = Path.Combine(root, "pw-playback.json");
            JsonElement Read()
            {
                PerfectPlayback.Save(root, games, perfect, saved);
                return Store.Read<JsonElement>(path);
            }
            var first = Read();
            Check(first.GetProperty("version").GetInt32() == 1 && first.GetProperty("pending").GetInt32() == 2 &&
                first.GetProperty("rounds").GetInt32() == 3, "selection, duplicates or counts");
            string raw = first.GetRawText();
            Check(!raw.Contains("private") && !raw.Contains("report_only") && Read().GetRawText() == raw,
                "identifier leaked or unstable plan");
            var matches = first.GetProperty("matches");
            Check(matches[0].GetProperty("demo").GetString() == current.File &&
                matches[0].GetProperty("key").GetString() == Store.Hash("demo/" + current.Id) &&
                matches[0].GetProperty("map").GetString() == current.Map &&
                matches[0].GetProperty("rate").GetInt32() == 64, "identity or order");
            var rounds = matches[0].GetProperty("rounds");
            Check(rounds[0].GetProperty("round").GetInt32() == 2 &&
                rounds[0].GetProperty("killTicks").Deserialize<int[]>()!.SequenceEqual([2000, 2064, 2128]),
                "invalid kills included");
            var spans = rounds.EnumerateArray().SelectMany(r => r.GetProperty("sequences").EnumerateArray())
                .Select(s => (s.GetProperty("number").GetInt32(), s.GetProperty("startTick").GetInt32(),
                    s.GetProperty("endTick").GetInt32()));
            Check(spans.SequenceEqual([(2, 1680, 2256), (3, 3680, 4178), (4, 4480, 4928), (5, 5580, 6000)]) &&
                matches[1].GetProperty("rounds")[0].GetProperty("sequences")[0].GetProperty("startTick").GetInt32() == 1,
                "incorrect ranges, bounds or renumbering");

            perfect.Rendered(older, new("already.mp4", [1], true));
            saved[current.Id] = new("partial.mp4", [2], true);
            var empty = Read();
            Check(empty.GetProperty("pending").GetInt32() == 0 && empty.GetProperty("rounds").GetInt32() == 0 &&
                empty.GetProperty("matches").GetArrayLength() == 0 && Directory.GetFiles(root).Single() == path,
                "existing recording, stale queue or unexpected output");
            Console.WriteLine("OK: private, deduplicated Perfect World playback plan and complete tick intervals");
        }
        finally { Directory.Delete(root, true); }
    }
}
