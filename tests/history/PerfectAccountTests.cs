using CsHighlights.Shared;

namespace CsHighlights.History;

internal static class PerfectAccountTests
{
    public static void Run()
    {
        const string prefix = "https://partner.wmpvp.com/#/login?state=appAdmin&token=";
        if (PerfectAccount.Parse(prefix + "abc+def%2Fghi%3D") != "abc+def/ghi=")
            throw new Exception("Damaged redirect value");
        foreach (string invalid in new[]
        {
            prefix, prefix + "bad#tail", prefix + "bad%0a", prefix + "x&token=y",
            prefix.Replace("https:", "http:") + "x", prefix.Replace(".com/", ".com.evil.test/") + "x",
            prefix.Replace(".com/", ".com@evil.test/") + "x", "raw", prefix + new string('A', 2301),
            prefix.Replace("state=appAdmin&","") + "t", prefix + "t&state=bad"
        })
        {
            try { PerfectAccount.Parse(invalid); throw new Exception("Unsafe redirect accepted"); }
            catch (FormatException) { }
        }
        var now = DateTimeOffset.Now;
        var last = now.AddMinutes(-4);
        if (!PerfectOnline.Due("complete", last, now, now.AddMinutes(-1)) ||
            PerfectOnline.Due("empty", last, now, last) || PerfectOnline.Due("complete", last, now, now.AddMinutes(1)) ||
            PerfectOnline.Due("auth", last, now, now) || PerfectOnline.Due("partial", last, now, now))
            throw new Exception("Local highlight sync trigger");
        if (PerfectOnline.Due("auth", now.AddDays(-1), now) || PerfectOnline.Due("complete", now, now) ||
            !PerfectOnline.Due("complete", now.AddHours(-6), now) || !PerfectOnline.Due("paused", now, now)
            || PerfectOnline.Due("error", now, now) || PerfectOnline.Due("partial", now, now)
            || !PerfectOnline.Due("partial", now.AddMinutes(-30), now)) throw new Exception("Sync retry");
        var root = Directory.CreateTempSubdirectory("sync-").FullName;
        try
        {
            string import = Directory.CreateDirectory(Path.Combine(root, "pw-reports")).FullName;
            const string player = "00000000000000000";
            var key = PerfectReport.KeyFor("PVP@abc");
            Store.Save(Path.Combine(import, Store.Hash(player + key) + ".json"), new
            {
                key, start = now.AddHours(-1).ToUniversalTime(), map = "de_test", three = 1, four = 0, five = 0,
                online = 1, available = true, expired = false, incomplete = true
            });
            var index = PerfectReports.Load(root, root, root, player, () => { });
            var file = key + ".zip";
            if (index.ForDemo(file) is not { Three: 1, Incomplete: true } ||
                PerfectReports.Load(root, root, root, "00000000000000001", () => { }).Values.Any())
                throw new Exception("Invalid imported report identity");
            var match = new Game("control", file, now, "de_test", "perfectworld", 64, 20000,
                [new(1, 100, true), new(1, 200, true), new(1, 300, true), new(5, 5010, true),
                    new(5, 5050, true), new(5, 5060, true), new(5, 5090, true)]);
            var history = new PerfectBackfill(index, now);
            var analyzed = history.Identify(match, false);
            if (!history.Eligible(analyzed) || history.Items.Single().Expected != 2)
                throw new Exception("Partial scoreboard obscured a valid round");
            PerfectPlayback.Save(root, [analyzed], history, new Dictionary<string, Receipt>());
            using var content = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "pw-playback.json")));
            if (content.RootElement.GetProperty("rounds").GetInt32() != 2)
                throw new Exception("Missing replay plan");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("PW redirect, account scope, retries, report to playback OK");
    }
}
