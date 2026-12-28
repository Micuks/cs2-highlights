using System.Diagnostics;
using CsHighlights.History;

internal static class ReplayExchangeTests
{
    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("exchange-").FullName;
        try
        {
            string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            static void Check(bool ok) { if (!ok) throw new Exception("Replay data did not match"); }
            static void Reject(Action body)
            {
                try { body(); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { return; }
                throw new Exception("Accepted invalid replay");
            }
            static void Encode(string[] args)
            {
                var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false };
                foreach (var arg in args) info.ArgumentList.Add(arg);
                using var p = Process.Start(info)!;
                p.WaitForExit();
                Check(p.ExitCode == 0);
            }
            string inbox = Folder("return"), media = Folder("media");
            var now = DateTimeOffset.UtcNow;
            var game = new Game("synthetic", Store.Hash("archive") + ".zip", now, "de_test", "perfectworld", 64, 18000,
                [new(1, 1500, true), new(2, 3000, true), new(2, 3032, true), new(2, 3064, true),
                    new(3, 4000, true), new(3, 4032, true), new(3, 4064, true)]);
            var match = PerfectPlayback.Match(game);
            var job = new ReplayJob(Store.Hash("host"), Store.Hash("guest"), Store.Hash("account"), Store.Hash("demo"), match);
            var offer = new ReplayOffer(job, Guid.NewGuid().ToString("N"), now.AddSeconds(10));
            bool Ok(ReplayOffer o) => ReplayExchange.Allowed(o, job.Peer, job.PlayerHash, now);
            Check(Ok(offer) && !Ok(offer with { Until = now }) && !Ok(offer with { Until = now.AddMinutes(1) }) &&
                !Ok(offer with { Job = job with { Host = job.Peer } }) &&
                !Ok(offer with { Job = job with { PlayerHash = Store.Hash("other") } }) &&
                !Ok(offer with { Job = job with { Match = match with { Demo = "../bad.zip" } } }));
            var parts = ReplayExchange.Segments(match);
            string first = Path.Combine(media, parts[0].FileName), second = Path.Combine(media, parts[1].FileName);
            string result = Path.Combine(inbox, job.Id);
            Encode(["-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=30", "-f", "lavfi",
                "-i", "anullsrc=sample_rate=48000:channel_layout=stereo", "-t", "8", "-c:v", "libx264", "-bf", "0",
                "-threads", "1", "-c:a", "aac", first]);
            Reject(() => ReplayExchange.Publish(job, media, inbox, () => {})); // Missing a round.
            Encode(["-nostdin", "-v", "error", "-i", first, "-c:v", "copy", "-an", second]);
            Reject(() => ReplayExchange.Publish(job, media, inbox, () => {}));
            File.Delete(second);
            File.Copy(first, second);
            Reject(() => ReplayExchange.Publish(job, media, inbox, () => throw new OperationCanceledException()));
            Check(!Directory.EnumerateFileSystemEntries(inbox).Any());
            ReplayExchange.Publish(job, media, inbox, () => {});
            Reject(() => ReplayExchange.Receive(job, game with { Id = "other" }, result, Folder("other"), () => {}));
            var plan = ReplayExchange.Receive(job, game, result, Folder("private"), () => {});
            Check(plan.Exact && plan.Reels.Length == 2);
            var chapters = Render.Encode(plan.Reels, Path.Combine(root, "film.mp4"), Encode);
            Check(chapters.Length == 2 && chapters.All(c => c.KillFrames.Length == 3) &&
                Mp4.HasAudio(Path.Combine(root, "film.mp4")));
            File.AppendAllText(Path.Combine(result, parts[0].FileName), "corrupt");
            Reject(() => ReplayExchange.Receive(job, game, result, Folder("changed"), () => {}));
            ReplayExchange.Clear(result, match);
            Check(!Directory.Exists(result));
            // A mock isolated device reads only the issued offer, then returns
            // complete synthetic footage through the actual host worker.
            string home = Folder("host");
            string src = Path.Combine(Folder("host/perfect-import"), game.File);
            File.WriteAllText(src, "demo payload for the test");
            var info = new FileInfo(src);
            const string player = "00000000000000042";
            string fileKey = Path.GetFileNameWithoutExtension(game.File);
            Store.Save(Path.Combine(Folder("host/pw-downloads"), Store.Hash(player + fileKey) + ".json"),
                new DownloadReceipt(1, fileKey, ".zip", Store.Hash(File.ReadAllText(src)), info.Length,
                    info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks, now));
            var host = new ReplayHost(home, player, () => job.Host);
            var games = new Dictionary<string, Game> { [game.Id] = game };
            int delivered = 0;
            string outbox = Folder("host/replay-out"), back = Folder("host/replay-in");
            string lease = Path.Combine(outbox, "offer.json");
            void Pass(Action check) => host.Run([match], games, new HashSet<string>(), Folder("host-receive"),
                check, () => {}, p => { delivered += p.Reels.Length; return true; });
            Pass(() => {});
            Check(host.Progress([match]).State == "unpaired" && !File.Exists(lease) && delivered == 0);
            File.WriteAllText(Path.Combine(home, "replay-peer.txt"), job.Peer);
            EditQueue.AtomicJson(Path.Combine(back, "pulse.json"), new ReplayPulse(job.Peer, "ready", DateTimeOffset.UtcNow));
            Reject(() => Pass(() => { if (File.Exists(lease)) throw new OperationCanceledException(); }));
            Check(!File.Exists(lease) && Directory.GetFiles(outbox).Length == 1);
            bool sent = false;
            Pass(() =>
            {
                if (!File.Exists(lease) || sent) return;
                var issued = ReplayExchange.Read<ReplayOffer>(lease);
                Check(ReplayExchange.Allowed(issued, job.Peer, Store.Hash(player), DateTimeOffset.UtcNow));
                Check(File.ReadAllText(Path.Combine(outbox, issued.Job.Source)) == File.ReadAllText(src));
                ReplayExchange.Publish(issued.Job, media, back, () => {});
                sent = true;
            });
            Check(sent && delivered == 2 && !File.Exists(lease) && Directory.GetFiles(outbox).Length == 1 &&
                Directory.GetDirectories(back).Length == 0);
            Console.WriteLine("OK: isolated host, lease, account, bad media, cancellation, two complete round exports");
        }
        finally { Directory.Delete(root, true); }
    }
}
