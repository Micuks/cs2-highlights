using CsHighlights.Heat;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CsHighlights.History;

// Runs under the history lease. Heat-only downloads never enter the clip or playback queues.
internal sealed class HeatWorker(string root, string player, Idle idle, PerfectReports reports, Action check)
{
    private readonly HeatLedger ledger = new(root, Store.Hash(player));
    private readonly string exe = Path.Combine(root, "analyzer", "spatial.exe");
    private int failed, pending;
    public bool Installed => File.Exists(exe);

    public SpatialReplay Parse(string demo, string work)
    {
        idle.Run(exe, [demo], work, TimeSpan.FromMinutes(3), Encoding.ASCII.GetBytes(player), parser: true);
        var raw = HeatData.ReadSmall(Path.Combine(work, "spatial.json"), 24 << 20);
        var replay = JsonSerializer.Deserialize<SpatialReplay>(raw, Store.Json) ?? throw new InvalidDataException();
        if (replay.Kills == null || replay.Events == null || replay.Rounds == null || replay.Samples == null)
            throw new InvalidDataException();
        return replay;
    }

    private PerfectReport? Report(Game game)
    {
        if (!PerfectBackfill.IsPerfect(game)) return null;
        var report = reports.ForDemo(game.File);
        return report?.Map == game.Map ? report : null;
    }

    public void Accept(Game game, SpatialReplay replay)
    {
        var report = Report(game);
        var row = ledger.Record(replay, report?.Start ?? game.Date, report?.Key, check);
        ledger.Publish();
        if (row == null || !row.Tracked) Skip(game);
    }

    private void Skip(Game game) =>
        EditQueue.AtomicJson(Path.Combine(ledger.Folder, ledger.Key(game.Id) + ".skip"), new { noTrack = true });

    private void Status(bool active) => EditQueue.AtomicJson(Path.Combine(ledger.Folder, "status.json"),
        new { ready = ledger.Count, pending, failed, active, updated = DateTimeOffset.UtcNow });

    private SpatialReplay ReadDemo(FileInfo file, string work)
    {
        long length = file.Length;
        var stamp = file.LastWriteTimeUtc;
        using var input = file.OpenRead();
        string demo = PerfectWorld.Prepare(file, input, work, check);
        var replay = Parse(demo, work);
        file.Refresh();
        if (file.Length != length || file.LastWriteTimeUtc != stamp) throw new IOException();
        return replay;
    }

    // Only delete files from the dedicated short-lived inbox with a matching
    // download receipt, after their contribution has been committed to disk.
    private sealed record Receipt(int Version, string Key, string Extension, long Size, string Sha256);
    private void Consume(FileInfo receipt, string work)
    {
        var tag = JsonSerializer.Deserialize<Receipt>(HeatData.ReadSmall(receipt.FullName, 2048), Store.Json);
        if (tag is not { Version: 1, Extension: ".dem" or ".zip", Size: >= 16 and <= 1073741824 } ||
            !HeatData.Digest(tag.Key) || !HeatData.Digest(tag.Sha256) || receipt.Name != tag.Key + ".json")
            throw new InvalidDataException();
        var file = new FileInfo(Path.Combine(receipt.DirectoryName!, tag.Key + tag.Extension));
        if (file.Length != tag.Size || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var report = reports.ForDemo(file.Name);
        if (report == null || report.Key != tag.Key || report.Count != 0 || report.Incomplete) throw new InvalidDataException();
        using (var original = file.OpenRead())
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            int n;
            while ((n = original.Read(buffer)) > 0) { check(); hash.AppendData(buffer, 0, n); }
            if (Convert.ToHexString(hash.GetHashAndReset()) != tag.Sha256) throw new InvalidDataException();
            var parsed = ReadDemo(file, work);
            var game = parsed.CatalogGame(file.Name, report.Start);
            if (!parsed.Found || !PerfectBackfill.IsPerfect(game) || game.Map != report.Map ||
                game.Rounds().Length > 0 || parsed.Samples.Length == 0) throw new InvalidDataException();
            var row = ledger.Record(parsed, report.Start, tag.Key, check);
            if (row is not { Tracked: true } || row.Report != tag.Key) throw new InvalidDataException();
            ledger.Publish();
            check();
        }
        file.Delete();
        receipt.Delete();
    }

    public void Run(IEnumerable<(Game Game, FileInfo File)> parsed, string scratch)
    {
        try { ledger.AddArchive(check); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { failed++; }
        if (!Installed) { Status(false); return; }
        var tasks = new List<(string Id, DateTimeOffset Date, Action<string> Run)>();
        foreach (var (game, file) in parsed.DistinctBy(p => p.Game.Id))
        {
            check();
            if (ledger.Known(game.Id, true) || File.Exists(Path.Combine(ledger.Folder, ledger.Key(game.Id) + ".skip"))) continue;
            tasks.Add((ledger.Key(game.Id), Report(game)?.Start ?? game.Date, dir =>
            {
                var replay = ReadDemo(file, dir);
                if (replay.Id != game.Id || replay.Map != game.Map || replay.Rate != game.Rate ||
                    (game.Kills != null && !game.Kills.SequenceEqual(replay.Kills))) throw new InvalidDataException();
                Accept(game, replay);
            }));
        }
        string inbox = Path.Combine(ledger.Folder, "inbox");
        if (Directory.Exists(inbox))
        {
            HeatData.DirectoryCheck(inbox);
            foreach (var f in new DirectoryInfo(inbox).EnumerateFiles("*.json"))
                if (HeatData.Digest(Path.GetFileNameWithoutExtension(f.Name)))
                    tasks.Add((Store.Hash(f.Name), f.LastWriteTimeUtc, dir => Consume(f, dir)));
        }
        pending = tasks.Count;
        try
        {
            if (pending > 0) Status(true);
            foreach (var task in tasks.OrderByDescending(t => t.Date))
            {
                check();
                string retry = Path.Combine(ledger.Folder, task.Id + ".failed");
                if (File.GetLastWriteTimeUtc(retry) > DateTime.UtcNow.AddHours(-6)) { failed++; pending--; continue; }
                string dir = EditQueue.ChildDirectory(scratch, Guid.NewGuid().ToString("N"));
                try { task.Run(dir); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    failed++;
                    EditQueue.AtomicJson(retry, new { type = e.GetType().Name, code = e.HResult });
                }
                finally { Directory.Delete(dir, true); }
                pending--;
                if (pending > 0) Status(true);
            }
        }
        finally { ledger.Publish(); Status(false); }
    }
}
