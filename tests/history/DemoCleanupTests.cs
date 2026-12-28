using System.Security.Cryptography;
using CsHighlights.Shared;
using CsHighlights.Player;

namespace CsHighlights.History;

internal static class DemoCleanupTests
{
    private static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception("Retention: " + why);
    }

    public static void Run(string output, Movie film)
    {
        var root = Directory.CreateTempSubdirectory("retention-").FullName;
        try
        {
            string files = Store.DirectoryAt(Path.Combine(root, "perfect-import"));
            string metadata = Store.DirectoryAt(Path.Combine(root, "pw-reports"));
            string receipts = Store.DirectoryAt(Path.Combine(root, "pw-downloads"));
            string status = Path.Combine(root, "pw-retention.json");
            const string player = "00000000000000000";
            var now = new DateTimeOffset(new DateTime(2026, 5, 31, 14, 0, 0, DateTimeKind.Local));
            var cutoff = new DateTimeOffset(now.LocalDateTime.Date.AddMonths(-3));
            var history = new PerfectReports();
            var verified = new List<Game>();
            byte[] bytes = new byte[2048];
            "PBDEMS2\0"u8.CopyTo(bytes);
            var sum = Convert.ToHexString(SHA256.HashData(bytes));
            string Add(string id, DateTimeOffset start, bool clip = false, string ext = ".dem", bool partial = false)
            {
                string key = PerfectReport.KeyFor(id), hash = Store.Hash(player + key);
                string file = Path.Combine(files, key + ext);
                File.WriteAllBytes(file, bytes);
                long ticks = File.GetLastWriteTimeUtc(file).Ticks - DateTime.UnixEpoch.Ticks;
                int Count(int n) => film.Rounds.Count(c => c.Kills == n);
                var report = new PerfectReport(key, start, film.Map, Count(3) + (partial ? 1 : 0), Count(4), Count(5));
                history.Add(report, key);
                Store.Save(Path.Combine(metadata, hash + ".json"), report);
                Store.Save(Path.Combine(receipts, hash + ".json"), new DownloadReceipt(1, key, ext, sum, bytes.Length, ticks, start));
                if (clip) verified.Add(new Game(id, Path.GetFileName(file), start, film.Map, "perfectworld", 64, 50000,
                    film.Rounds.SelectMany(r => Enumerable.Range(0, r.Kills).Select(i => new Kill(r.Round, 2000*r.Round+i*40,true))).ToArray()));
                return file;
            }
            void Run(DateTimeOffset time) => DemoCleanup.Run(root, player, output, time, () => { });
            void Policy(int months, bool keep) => DemoRetention.Write(root, new(months, keep));
            Check(DemoRetention.Read(root) == new RetentionPolicy(3, true), "defaults");
            var old = cutoff.AddMilliseconds(-1);
            string done = Add("done", old, true, ".zip");
            string partial = Add("partial", old, true, partial:true);
            string edge = Add("edge", cutoff);
            string unfinished = Add("unfinished", old);
            string edited = Add("edit", old);
            var timestamp = File.GetLastWriteTimeUtc(edited);
            File.WriteAllBytes(edited, new byte[bytes.Length]);
            File.SetLastWriteTimeUtc(edited, timestamp);
            string manual = Path.Combine(files, Store.Hash("manual") + ".dem");
            File.WriteAllBytes(manual, bytes);
            string busy = Add("busy", old);
            string noReport = Add("missing", old);
            File.Delete(Path.Combine(metadata, Store.Hash(player + PerfectReport.KeyFor("missing")) + ".json"));

            var fresh = new Catalog();
            fresh.Discover([], Path.Combine(root, "replays"), Path.Combine(root, "other"), root, () => { },
                files, file => DemoCleanup.Published(root, player, file));
            Check(fresh.Pending.Any(p => p.File.FullName == done) && fresh.Pending.All(p => p.File.FullName != manual),
                "only committed downloads can skip the stability delay");
            Check(!DemoCleanup.Published(root, "another", new FileInfo(edge)), "different account");
            File.SetLastWriteTimeUtc(edge, File.GetLastWriteTimeUtc(edge).AddSeconds(-1));
            Check(!DemoCleanup.Published(root, player, new FileInfo(edge)), "modified download");
            File.SetLastWriteTimeUtc(edge, File.GetLastWriteTimeUtc(edge).AddSeconds(1));
            // Save a verified original while the match is still in the history view.
            var window = new PerfectBackfill(history, now.AddMonths(-1));
            foreach (var game in verified)
            {
                window.Identify(game, false);
                window.Rendered(game, new Receipt(film.Name, film.Rounds.Select(c => c.Round).ToArray(), true));
            }
            DemoCleanup.Remember(root, player, window, () => { });
            Run(now);
            Check(!File.Exists(done) && File.Exists(partial) && File.Exists(unfinished), "only complete video");
            Check(File.Exists(Path.Combine(output, film.Name)), "original preserved");
            var first = Store.Read<CleanupStatus>(status);
            Check(first.Removed == 1 && first.RemovedBytes == bytes.Length && first.Complete, "accounting");
            Run(now.AddHours(1));
            Check(first == Store.Read<CleanupStatus>(status), "once per day");
            Policy(6, false);
            Run(now);
            Check(File.Exists(unfinished), "retention changed");
            Policy(0, false);
            Run(now.AddYears(1));
            Check(File.Exists(unfinished), "disabled");
            Policy(3, false);
            int checks = 0;
            try
            {
                DemoCleanup.Run(root, player, output, now, () =>
                {
                    if (++checks >= 2) throw new OperationCanceledException();
                });
                throw new Exception("ignored cancellation");
            }
            catch (OperationCanceledException) { }
            Check(File.Exists(unfinished), "cancelled");
            using (var stream = File.OpenRead(busy)) Run(now);
            Check(File.Exists(busy) && !File.Exists(unfinished) && !File.Exists(partial), "skip busy");
            Check(File.Exists(edge) && File.Exists(manual) && File.Exists(noReport) && File.Exists(edited),
                "boundary, manual, missing, changed");
            Run(now.AddDays(1));
            Check(!File.Exists(edge) && !File.Exists(busy) && File.Exists(edited), "next day");
            File.WriteAllText(Path.Combine(root, "pw-retention-settings.json"), "{\"months\":3}");
            try { Run(now.AddDays(2)); throw new Exception("unsafe settings"); }
            catch (System.Text.Json.JsonException) { }
            Console.WriteLine("OK: retention receipt, age boundary, verified movie, partial, manual, modified, busy and cancelled");
        }
        finally { Directory.Delete(root, true); }
    }
}
