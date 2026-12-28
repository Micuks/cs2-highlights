using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.History;

// Only these two data directories may be mapped to the dedicated renderer.
// Never share the history tree, the install directory or credentials.
internal sealed record ReplayJob(string Host, string Peer, string PlayerHash, string ArchiveHash, ReplayMatch Match)
{
    internal string Id => Store.Hash(JsonSerializer.Serialize(this, Store.Json));
    internal string Source => Id + Path.GetExtension(Match.Demo);
}
internal sealed record ReplayOffer(ReplayJob Job, string Attempt, DateTimeOffset Until);
internal sealed record ReplayPulse(string Peer, string State, DateTimeOffset Time, string? Attempt = null);
internal sealed record ReplayResult(string Id, string[] Digests);
internal sealed record ReplayStatus(int Pending, int Rounds, string State);

internal static class ReplayExchange
{
    internal static bool Digest(string? s) => s != null && Regex.IsMatch(s, @"\A[A-F0-9]{64}\z");

    internal static string Device()
    {
        if (!OperatingSystem.IsWindows() || Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) is not string raw ||
            !Guid.TryParse(raw, out var guid) || guid == Guid.Empty) throw new InvalidOperationException();
        return Store.Hash("CS2Highlights/replay/" + guid.ToString("N"));
    }

    internal static bool Allowed(ReplayOffer offer, string device, string playerHash, DateTimeOffset now)
    {
        var job = offer.Job;
        return Digest(device) && Digest(job.Host) && job.Host != device && job.Peer == device &&
            Digest(playerHash) && job.PlayerHash == playerHash && Digest(job.ArchiveHash) &&
            Guid.TryParseExact(offer.Attempt, "N", out _) && (offer.Until - now).TotalSeconds is > 0 and <= 20 &&
            job.Match is { Demo: not null, Rate: >= 1 and <= 256, Rounds.Length: >= 1 and <= 10 } &&
            Digest(job.Match.Key) && Regex.IsMatch(job.Match.Demo, @"\A[A-F0-9]{64}\.(dem|zip)\z");
    }

    internal static FileStream Open(string path, long limit)
    {
        EditQueue.CheckDirectory(Path.GetDirectoryName(path)!);
        var f = new FileInfo(path);
        if (!f.Exists || f.Length < 1 || f.Length > limit ||
            f.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        var stream = f.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length == f.Length) return stream;
        stream.Dispose();
        throw new InvalidDataException();
    }

    internal static T Read<T>(string path) where T : class
    {
        using var input = Open(path, 65536);
        return JsonSerializer.Deserialize<T>(input, Store.Json) ?? throw new InvalidDataException();
    }

    // Bounded copy into a private, fresh directory. Keep checking cancellation
    // even while transferring the larger replays.
    internal static string Copy(string path, string dest, Action check, string? expected, long max = 256L << 20)
    {
        check();
        using var source = Open(path, max);
        EditQueue.CheckDirectory(Path.GetDirectoryName(dest)!);
        using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[256 * 1024];
        int n;
        while ((n = source.Read(buf)) > 0)
        {
            if (output.Position + n > max) throw new InvalidDataException();
            output.Write(buf, 0, n);
            hash.AppendData(buf, 0, n);
            if (output.Position % (4 << 20) < n) check();
        }
        var actual = Convert.ToHexString(hash.GetHashAndReset());
        if (expected != null && expected != actual) throw new InvalidDataException();
        return actual;
    }

    internal static ReplaySegment[] Segments(ReplayMatch match) =>
        match.Rounds.SelectMany(r => r.Sequences).ToArray();

    private static void ValidateClip(string path, ReplaySegment part, int rate)
    {
        var (seconds, keys, frames) = Mp4.Video(path);
        if (frames <= 0 || keys.Length is 0 or > 500 || keys[0] != 0 ||
            Math.Abs(seconds - (part.EndTick - part.StartTick) / (double)rate) > .125 ||
            !Mp4.HasAudio(path)) throw new InvalidDataException();
    }

    // Release the complete set at once. Names from CSDM may have been
    // renumbered, but both ticks must identify exactly one file.
    internal static void Publish(ReplayJob job, string folder, string inbox, Action check)
    {
        EditQueue.CheckDirectory(folder);
        EditQueue.CheckDirectory(inbox);
        var files = new DirectoryInfo(folder).EnumerateFiles("*.mp4", new EnumerationOptions
        {
            RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = FileAttributes.ReparsePoint
        }).Take(51).ToArray();
        var parts = Segments(job.Match);
        if (parts.Length is 0 or > 50 || parts.Length != files.Length) throw new InvalidDataException();
        string staging = EditQueue.ChildDirectory(inbox, ".pending-" + Guid.NewGuid().ToString("N"));
        try
        {
            var hashes = new List<string>();
            foreach (var part in parts)
            {
                check();
                var hits = files.Where(f => Regex.IsMatch(f.Name,
                    $@"\Asequence-[0-9]{{1,4}}-tick-{part.StartTick}-to-{part.EndTick}\.mp4\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
                if (hits.Length != 1) throw new InvalidDataException();
                string source = hits[0].FullName;
                ValidateClip(source, part, job.Match.Rate);
                hashes.Add(Copy(source, Path.Combine(staging, part.FileName), check, null));
            }
            EditQueue.AtomicJson(Path.Combine(staging, "result.json"), new ReplayResult(job.Id, hashes.ToArray()));
            check();
            Directory.Move(staging, Path.Combine(inbox, job.Id));
        }
        finally
        {
            if (Directory.Exists(staging)) Clear(staging, job.Match);
        }
    }

    // Never recurse into a writable exchange, even for cleanup.
    internal static void Clear(string folder, ReplayMatch match)
    {
        EditQueue.CheckDirectory(folder);
        foreach (string name in Segments(match).Select(s => s.FileName).Append("result.json"))
            File.Delete(Path.Combine(folder, name));
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    internal static Plan Receive(ReplayJob job, Game game, string folder, string work, Action check)
    {
        if (JsonSerializer.Serialize(PerfectPlayback.Match(game)) != JsonSerializer.Serialize(job.Match))
            throw new InvalidDataException();
        var result = Read<ReplayResult>(Path.Combine(folder, "result.json"));
        var parts = Segments(job.Match);
        if (result.Id != job.Id || result.Digests == null || parts.Length != result.Digests.Length ||
            !result.Digests.All(Digest)) throw new InvalidDataException();
        var files = new List<Footage>();
        var sequences = Sequence.Build(game);
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            string dest = Path.Combine(work, part.FileName);
            Copy(Path.Combine(folder, part.FileName), dest, check, result.Digests[i]);
            ValidateClip(dest, part, game.Rate);
            files.Add(new(dest, 0, Mp4.Video(dest).Duration, part.StartTick, part.EndTick));
        }
        var reels = new Source(files.ToArray(), true).Plan(game, parts.Select(p => sequences[p.Number - 1]).ToArray());
        if (reels.Length != game.Rounds().Length || reels.Length != job.Match.Rounds.Length ||
            !reels.Zip(job.Match.Rounds).All(p => p.First.Round == p.Second.Round &&
                p.First.Cuts.Sum(c => c.Marks.Length) == p.Second.KillTicks.Length)) throw new InvalidDataException();
        return new Plan(game, reels, true);
    }
}
