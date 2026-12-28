using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CsHighlights.History;

// This side only serves data via two local directories. It never invokes Steam,
// CSDM or an arbitrary path supplied by the rendering PC.
internal sealed class ReplayHost(string root, string player, Func<string>? device = null)
{
    private readonly string outbox = Path.Combine(root, "replay-out"), inbox = Path.Combine(root, "replay-in");
    private readonly Func<string> machine = device ?? ReplayExchange.Device;
    private string State = "unpaired";
    private string Ownership => Path.Combine(root, "replay-transfer.json");
    private string PeerFile => Path.Combine(root, "replay-peer.txt");
    private string? Peer()
    {
        if (!File.Exists(PeerFile)) return null;
        using var source = ReplayExchange.Open(PeerFile, 256);
        var id = new StreamReader(source).ReadToEnd().Trim();
        return ReplayExchange.Digest(id) && id != machine() ? id : null;
    }

    internal ReplayStatus Progress(ReplayMatch[] matches) =>
        new(matches.Length, matches.Sum(m => m.Rounds.Length), matches.Length == 0 ? "empty" : State);

    private ReplayPulse? Pulse(string peer)
    {
        string file = Path.Combine(inbox, "pulse.json");
        if (!File.Exists(file)) return null;
        var pulse = ReplayExchange.Read<ReplayPulse>(file);
        return pulse.Peer == peer && (DateTimeOffset.UtcNow - pulse.Time).TotalSeconds is >= -5 and < 25
            ? pulse : null;
    }

    private ReplayJob? CreateJob(string host, string peer, ReplayMatch match)
    {
        string folder = Path.Combine(root, "perfect-import");
        if (!Directory.Exists(folder)) return null;
        EditQueue.CheckDirectory(folder);
        var file = new FileInfo(Path.Combine(folder, match.Demo));
        if (!DemoCleanup.Published(root, player, file)) return null;
        string key = Path.GetFileNameWithoutExtension(match.Demo);
        var record = ReplayExchange.Read<DownloadReceipt>(
            Path.Combine(root, "pw-downloads", Store.Hash(player + key) + ".json"));
        if (record.Key != key || !ReplayExchange.Digest(record.Sha256)) return null;
        return new ReplayJob(host, peer, Store.Hash(player), record.Sha256, match);
    }

    internal void Run(ReplayMatch[] matches, IReadOnlyDictionary<string, Game> games, IReadOnlySet<string> errors, string work,
        Action check, Action refresh, Func<Plan, bool> consume)
    {
        try
        {
            check();
            EditQueue.ChildDirectory(root, "replay-out");
            EditQueue.ChildDirectory(root, "replay-in");
            // Only one host worker can own an offer. Revoke interrupted work
            // before publishing a fresh lease, even after the last import.
            File.Delete(Path.Combine(outbox, "offer.json"));
            if (File.Exists(Ownership))
            {
                string owned = ReplayExchange.Read<string>(Ownership);
                if (!Regex.IsMatch(owned, @"\A[A-F0-9]{64}\.(zip|dem)\z")) throw new IOException();
                File.Delete(Path.Combine(outbox, owned));
                File.Delete(Ownership);
            }
            string host = machine();
            EditQueue.AtomicJson(Path.Combine(outbox, "host.json"), new { version = 1, host });
            string? peer = Peer();
            if (peer == null || matches.Length == 0) return;
            var indexed = games.Values.ToDictionary(g => Store.Hash("demo/" + g.Id));
            foreach (var match in matches)
            {
                check();
                var job = CreateJob(host, peer, match);
                if (job == null || !indexed.TryGetValue(match.Key, out var game) ||
                    errors.Contains(game.Id) || match.Rounds.Length != game.Rounds().Length) continue;
                var result = Path.Combine(inbox, job.Id);
                string retry = Path.Combine(root, "replay-" + job.Id + ".retry");
                if (File.Exists(retry) && DateTime.UtcNow - File.GetLastWriteTimeUtc(retry) < TimeSpan.FromHours(1))
                { State = "error"; continue; }
                if (!Directory.Exists(result))
                {
                    if (Pulse(peer) is not { State: "ready" }) return;
                    State = "ready";
                    refresh();
                    if (!Offer(job, result, check, refresh))
                    {
                        if (State == "error") EditQueue.AtomicJson(retry, new { failed = DateTimeOffset.UtcNow });
                        return;
                    }
                }
                check();
                if (Peer() != peer) return;
                var plan = ReplayExchange.Receive(job, game, result, work, check);
                State = "ready";
                if (consume(plan)) ReplayExchange.Clear(result, match);
                return; // At most one new replay per scheduler pass.
            }
        }
        catch (OperationCanceledException) { State = "ready"; throw; }
        catch (Exception) { State = "error"; } // This optional path cannot block local clips.
    }

    private bool Offer(ReplayJob job, string result, Action check, Action refresh)
    {
        string attempt = Guid.NewGuid().ToString("N");
        string lease = Path.Combine(outbox, "offer.json");
        string transfer = Path.Combine(outbox, job.Source);
        if (Path.Exists(transfer)) throw new IOException();
        EditQueue.AtomicJson(Ownership, job.Source);
        var time = Stopwatch.StartNew();
        try
        {
            File.Delete(lease);
            ReplayExchange.Copy(Path.Combine(root, "perfect-import", job.Match.Demo),
                transfer, check, job.ArchiveHash, 1L << 30);
            while (time.Elapsed < TimeSpan.FromMinutes(30))
            {
                check();
                if (Peer() != job.Peer) { State = "unpaired"; return false; }
                if (Directory.Exists(result)) return true;
                var pulse = Pulse(job.Peer);
                if (pulse == null) { State = "unpaired"; return false; }
                if (pulse.Attempt == attempt && pulse.State == "error") { State = "error"; return false; }
                if (pulse.Attempt == attempt && pulse.State == "recording" && State != "recording")
                {
                    State = "recording";
                    refresh();
                }
                if (State != "recording" && time.Elapsed > TimeSpan.FromSeconds(45)) break;
                EditQueue.AtomicJson(lease, new ReplayOffer(job, attempt, DateTimeOffset.UtcNow.AddSeconds(10)));
                for (int i = 0; i < 8; ++i) { Thread.Sleep(250); check(); }
            }
            State = "error";
            return false;
        }
        finally
        {
            try { File.Delete(lease); }
            finally { File.Delete(transfer); File.Delete(Ownership); }
        }
    }
}
