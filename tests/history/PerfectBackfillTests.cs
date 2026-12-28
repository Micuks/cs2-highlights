using System.Diagnostics;
using System.Text.Json;

namespace CsHighlights.History;

internal static class PerfectBackfillTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("perfect-history-").FullName;
        try
        {
            string pw = Directory.CreateDirectory(Path.Combine(folder, "pw")).FullName;
            string cache = Directory.CreateDirectory(Path.Combine(pw, "cache")).FullName;
            string history = Directory.CreateDirectory(Path.Combine(folder, "history")).FullName;
            string game = Directory.CreateDirectory(Path.Combine(folder, "csgo")).FullName;
            string replays = Directory.CreateDirectory(Path.Combine(game, "replays")).FullName;
            string videos = Directory.CreateDirectory(Path.Combine(folder, "clips")).FullName;
            var through = new DateTimeOffset(new DateTime(2026, 12, 27, 1, 36, 58, DateTimeKind.Local));
            var played = through.AddDays(-1).Date.AddHours(21);
            DateTimeOffset start = played;
            const string player = "00000000000000001";
            object Score(string match, DateTimeOffset at, string id = player, int triples = 1) => new
            {
                match_id = match,
                report = new
                {
                    map = "de_test",
                    match_starttime = at.ToUnixTimeMilliseconds().ToString(),
                    players = new[] { new { user_id = id, three_kill = triples.ToString(), four_kill = "0", five_kill = "0" } },
                    chat = "private",
                    demo_url = "private"
                }
            };
            var data = Path.Combine(cache, "reportData");
            Store.Save(data, Score("PVP@game42", start));
            var noticed = PerfectReports.Remember(pw, history, player);
            Check(noticed != null && PerfectReports.Remember(pw, history, player) == noticed, "stable highlight signal");
            Store.Save(data, Score("PVP@game43", start.AddDays(-3), "00000000000000002"));
            Check(PerfectReports.Remember(pw, history, player) == null, "ignore other players for fast sync");
            var archive = Directory.GetFiles(Path.Combine(history, "pw-reports")).Single();
            var saved = File.ReadAllText(archive);
            Check(!saved.Contains(player) && !saved.Contains("private") && !saved.Contains("game42"), "raw data was archived");
            var imports = Directory.CreateDirectory(Path.Combine(history, "perfect-import")).FullName;
            Store.Save(Path.Combine(imports, "test.metadata.json"), new
            {
                match_id = "game42",
                platform = "pwa",
                map_name = "de_test",
                started_at = start.ToUnixTimeSeconds(),
                players = new[] { new { steam_id = player, multi_kills = new Dictionary<string, int> { { "3", 1 }, { "4", 0 }, { "5", 0 } } } }
            });
            var reports = PerfectReports.Load(pw, replays, history, player, () => { });
            Check(reports.Values.Count() == 1 && reports.ForDemo("game42_80.zip") == reports.Values.Single()
                && reports.ForDemo("test.dem") == reports.Values.Single(), "metadata association");
            var recent = new PerfectBackfill(reports, through);
            Check(recent.Includes(through) && recent.Includes(through.Date.AddMonths(-3)) &&
                !recent.Includes(through.Date.AddMonths(-3).AddSeconds(-1)) && !recent.Includes(through.AddSeconds(1)),
                "three calendar months");
            var sample = new Game("id", "test.dem", through, "de_test", "perfectworld", 64, 9999,
                [new(2, 2000, true), new(2, 2050, true), new(2, 2080, true)]);
            Check(recent.Identify(sample, false).Date == start && recent.Eligible(sample), "trusted date over file stamp");
            recent.Identify(sample with { Id = "old", File = "x", Date = through.AddMonths(-4) }, true);
            recent.Identify(sample with { Id = "unknown", File = "y" }, false);
            recent.Identify(sample with { Id = "other", Source = "5eplay" }, true);
            Check(recent.Counts is { Reports: 1, Demos: 1, Waiting: 1, Undated: 1, Ready: 0 }, "cross-platform or undated count");
            string media = Path.Combine(folder, "fixture.mp4");
            using (var ff = Process.Start(new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false,
                ArgumentList ={"-v","error","-f","lavfi","-i","testsrc2=s=128x72:r=60","-f","lavfi",
                    "-i","sine=frequency=300:sample_rate=48000","-t","2","-c:v","libx264","-threads","1","-bf","0",
                    "-g","60","-c:a","aac","-ac","2",media}
            })!)
            {
                ff.WaitForExit();
                Check(ff.ExitCode == 0, "test movie");
            }
            string local = Directory.CreateDirectory(Path.Combine(folder, "moments")).FullName;
            string raw = Directory.CreateDirectory(Path.Combine(local, "完美时刻")).FullName;
            var score = reports.Values.Single();
            string manifest = Path.Combine(raw, Store.Hash(player + score.Key) + ".json");
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(media)));
            void Receipt(string digest, params int[] rounds)
            {
                var clips = rounds.Select(n =>
                {
                    var file = $"{score.Start.LocalDateTime:yyyy-MM-dd HH-mm-ss-fff}_de_test_R{n:00}_3K.mp4";
                    File.Copy(media, Path.Combine(raw, file), true);
                    return new { file, round = n, kills = 3, size = new FileInfo(media).Length, sha256 = digest, duration = 2 };
                }).ToArray();
                Store.Save(manifest, new { version = 1, score.Key, clips });
            }
            void Encode(string[] args, string work)
            {
                var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, WorkingDirectory = work };
                foreach (string arg in args) info.ArgumentList.Add(arg);
                using var process = Process.Start(info)!;
                process.WaitForExit();
                Check(process.ExitCode == 0, "moment encode");
            }
            var moments = new PerfectBackfill(reports, through);
            Receipt(new string('0', 64), 8);
            moments.MatchMoments(local, player, () => { }, Encode);
            Check(moments.Counts.Ready == 0, "reject altered moment");
            Receipt(hash, 8);
            moments.MatchMoments(local, "00000000000000002", () => { }, Encode);
            Check(moments.Counts.Ready == 0, "wrong player");
            moments.MatchMoments(local, player, () => { }, Encode);
            Check(moments.Counts is { Ready: 1, Demos: 0, Waiting: 0 } &&
                  moments.Movies.Single().Proof == "moment" && !Directory.EnumerateFiles(local,"*.mp4").Any(),
                  "moment gallery only");
            var recovered = new PerfectBackfill(reports, through);
            recovered.MatchMoments(local, player, () => { });
            Check(recovered.Counts.Ready == 1, "moment survives scan");
            var archived = new PerfectBackfill(reports, through.AddMonths(4));
            archived.MatchMoments(local, player, () => { });
            Check(archived.Counts is { Reports: 0, Ready: 0, Waiting: 0 } && !archived.Items.Any() &&
                  archived.Movies.Single().Proof == "moment" && archived.MomentNames.SetEquals(recovered.MomentNames),
                  "archived moments keep provenance outside recent counts");
            Check(PerfectMoments.FindOrImport(local, player, score with { Map = "../de_test" }, () => { }, Encode) == null,
                  "invalid map in moment report");
            var withDemo = new PerfectBackfill(reports, through);
            withDemo.Identify(sample, false);
            withDemo.MatchMoments(local, player, () => { });
            Check(withDemo.Eligible(sample), "origin clip cannot suppress demo");
            Receipt(hash, 8, 9);
            Check(PerfectMoments.FindOrImport(local, player, score, () => { }, Encode) == null, "excess rounds");
            var pair = PerfectMoments.FindOrImport(local, player, score with { Three = 3 }, () => { }, Encode);
            Check(pair is { TotalFrames: 240, Rounds.Length: 2 } && pair.Rounds[1].StartFrame == 120
                && pair.Rounds.All(c => c.KillFrames.Length == 0 && c.Kills == 3), "two real rounds without guessed kills");
            string Add(DateTime at, int kills = 3)
            {
                string name = $"{at:yyyy-MM-dd HH-mm-ss-fff}_de_test_{kills}K_1R.mp4";
                var path = Path.Combine(videos, name);
                File.Copy(media, path);
                Store.Save(Path.ChangeExtension(path, ".json"), new
                {
                    version = 1,
                    map = "de_test",
                    fps = 60,
                    totalFrames = 120,
                    rounds = new Chapter[] { new(2, kills, 0, 120, []) }
                });
                File.AppendAllText(Path.Combine(folder, "events.log"), $"{at.AddMinutes(20):yyyy-MM-dd HH:mm:ss.fff} Ready: {name}\n");
                return name;
            }
            string first = Add(played.AddMilliseconds(50));
            string second = Add(played.AddHours(1));
            Add(played.AddHours(2));
            Add(played.AddMonths(-4));
            File.WriteAllText(Path.Combine(game, $"pwa_{player}_{played:yyyyMMdd}.log"),
                "12/26 22:00:01 [Client] activity\n12/26 22:19:58 [VProf] -- Performance report --\n12/26 23:00:01 [Client] activity\n");
            recent.MatchRecordings(folder, videos, game, player, new HashSet<string>(), () => { });
            Check(recent.Counts is { Ready: 2, Waiting: 0, Legacy: 2 } && recent.NativeNames.SetEquals([first, second]) &&
                recent.Movies.Single(m => m.Proof == "log").File == second && !recent.Eligible(sample), "report or log identity");
            Store.Save(Path.Combine(history, "perfect-request.json"), new PerfectBatch(through));
            var run = PerfectBatch.Pending(history, through.AddDays(2));
            Check(run?.Through == through, "lost requested date while offline");
            run!.Complete(history, videos, recent, 0, () => { });
            var result = File.ReadAllText(Path.Combine(history, "perfect-result.json"));
            using var doc = JsonDocument.Parse(result);
            Check(doc.RootElement.GetProperty("originals").GetInt32() == 2 &&
                doc.RootElement.GetProperty("rhythm").GetInt32() == 0 &&
                !result.Contains(player) && PerfectBatch.Pending(history, through.AddDays(2)) == null,
                "incorrect batch or repeated execution");
            var none = new PerfectBackfill(new PerfectReports(), through);
            none.MatchRecordings(folder, videos, game, player, new HashSet<string> { second }, () => { });
            Check(none.Counts.Ready == 0, "recycled other platform");
            Console.WriteLine("OK: Perfect World report privacy, account, dedup, three calendar months, missing video and local recording");
        }
        finally { Directory.Delete(folder, true); }
    }
}
