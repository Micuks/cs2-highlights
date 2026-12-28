using System.Security.Cryptography;
using System.Text.Json;
using CsHighlights.Heat;

namespace CsHighlights.History;

// Immutable per-match contributions plus a small, atomically replaced manifest.
// Replays can be cleaned up or moved without erasing history or doubling a match.
internal sealed class HeatLedger
{
    public string Folder { get; }
    private readonly string owner;
    private readonly Dictionary<string, HeatEntry> entries;
    private sealed record Stamp(long Size, long Modified);
    private readonly Dictionary<string, Stamp> verified;
    private string Checks => Path.Combine(Folder,"checks.json");
    private bool checkedNewFiles;
    private bool changed;
    public int Count => entries.Count;

    internal HeatLedger(string root, string owner)
    {
        this.owner = owner;
        Folder = HeatData.Folder(root, owner);
        EditQueue.CheckDirectory(root);
        EditQueue.ChildDirectory(EditQueue.ChildDirectory(root, "heat-v1"), owner);
        entries = HeatData.Load(Folder).Matches.ToDictionary(m => m.Id);
        // Optional speed-up only. A missing cache forces fresh digest checks.
        try
        {
            verified = File.Exists(Checks) ?
                JsonSerializer.Deserialize<Dictionary<string,Stamp>>(HeatData.ReadSmall(Checks,8<<20),Store.Json) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        { verified = []; }
    }

    internal string Key(string checksum) => Store.Hash($"heat/1/{owner}/{checksum}");
    public bool Known(string checksum, bool needTrack)
    {
        if (!entries.TryGetValue(Key(checksum), out var match) || needTrack && !match.Tracked) return false;
        return Healthy(match);
    }

    private bool Healthy(HeatEntry match)
    {
        var file = new FileInfo(Path.Combine(Folder, match.Blob + ".br"));
        if (!file.Exists || file.Length is < 1 or > HeatData.MaxBlob || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        var stamp = new Stamp(file.Length,file.LastWriteTimeUtc.Ticks);
        if (verified.GetValueOrDefault(match.Blob)==stamp) return true;
        var bytes=HeatData.ReadSmall(file.FullName,HeatData.MaxBlob);
        if (Convert.ToHexString(SHA256.HashData(bytes))!=match.Blob) return false;
        verified[match.Blob]=stamp;
        checkedNewFiles=true;
        return true;
    }

    public HeatEntry? Record(SpatialReplay replay, DateTimeOffset date, string? report, Action check)
    {
        check();
        var game = replay.CatalogGame("", date);
        if (!replay.Found || !HeatData.SafeMap(game.Map) || game.Source is not { Length: > 0 and <= 64 }) return null;
        string id = Key(game.Id);
        if (report != null && !HeatData.Digest(report)) throw new InvalidDataException();
        entries.TryGetValue(id,out var old);
        if (old != null && (old.Map != game.Map || old.Rate != game.Rate ||
            old.Report != null && report != null && old.Report != report) ||
            report != null && entries.Values.Any(e => e.Report == report && e.Id != id))
            throw new InvalidDataException("Conflicting replay identity");
        if (Known(game.Id, replay.Samples.Length > 0))
        {
            var previous = entries[id];
            if (report != null && previous.Report == null && previous.Map == game.Map)
            {
                entries[id] = previous = previous with { Report = report, Date = date };
                changed = true;
            }
            return previous;
        }
        var points = replay.Points(check);
        if (points.Length == 0) return null;
        int ticks = points.Where(p => p.Kind == HeatKind.Time).Sum(p => p.Weight);
        if (old is { Tracked:true } && ticks == 0) return old;
        var packed = HeatData.Encode(points);
        string digest = Convert.ToHexString(SHA256.HashData(packed));
        string dest = Path.Combine(Folder, digest + ".br");
        check();
        bool exists = Path.Exists(dest);
        if (exists && File.GetAttributes(dest).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        if (!exists || new FileInfo(dest).Length != packed.Length ||
            !HeatData.ReadSmall(dest, HeatData.MaxBlob).AsSpan().SequenceEqual(packed))
        {
            // Only repair files already owned by the ledger. Never replace a
            // foreign file or follow a link. Keep the damaged copy for recovery.
            if (exists && !entries.Values.Any(e=>e.Blob==digest)) throw new InvalidDataException();
            string temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(packed);
                check();
                if (exists) File.Replace(temp,dest,temp+".damaged");
                else File.Move(temp, dest);
            }
            finally { File.Delete(temp); }
        }
        verified[digest]=new Stamp(packed.Length,File.GetLastWriteTimeUtc(dest).Ticks);
        checkedNewFiles=true;
        var row = new HeatEntry(id,digest,game.Map,game.Source,report==null && old?.Report!=null ? old.Date : date,
            game.Rate,replay.Rounds.Length,points.Count(p => p.Kind == HeatKind.Kill),
            points.Count(p => p.Kind == HeatKind.Death),ticks,report ?? old?.Report);
        entries[id] = row;
        changed = true;
        return row;
    }

    public void Publish()
    {
        if (changed)
        {
            var all = entries.Values.OrderByDescending(e => e.Date).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
            EditQueue.AtomicJson(Path.Combine(Folder, "index.json"), new HeatIndex(1, DateTimeOffset.UtcNow, all));
            changed = false;
        }
        if (!checkedNewFiles) return;
        try { EditQueue.AtomicJson(Checks,verified); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        checkedNewFiles=false;
    }

    internal sealed record Archive(string Owner, SpatialReplay[] Matches);
    public void AddArchive(Action check)
    {
        string file = Path.Combine(Folder, "csdm-history.json");
        if (!File.Exists(file)) return;
        var f = new FileInfo(file);
        string marker = Path.Combine(Folder, "archive.json");
        string stamp = $"{f.Length}-{f.LastWriteTimeUtc.Ticks}";
        if (Count > 0 && File.Exists(marker) && File.ReadAllText(marker) == JsonSerializer.Serialize(stamp) &&
            entries.Values.Where(e=>!e.Tracked).All(e=>{ check(); return Healthy(e); })) return;
        var archive = JsonSerializer.Deserialize<Archive>(HeatData.ReadSmall(file, 32 << 20), Store.Json);
        if (archive == null || archive.Owner != owner || archive.Matches is not { Length: <= 10000 })
            throw new InvalidDataException();
        foreach (var match in archive.Matches)
        {
            check();
            if (match?.Date is not DateTimeOffset date || match.Samples is not { Length: 0 } || Known(match.Id, false)) continue;
            Record(match, date, null, check);
        }
        Publish();
        EditQueue.AtomicJson(marker, stamp);
    }
}
