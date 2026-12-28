using System.Globalization;
using System.Text.RegularExpressions;

namespace CsHighlights.History;

internal static class PerfectSequences
{
    private static readonly Regex Name = new(
        @"\Asequence-([0-9]{1,4})-tick-([0-9]{1,8})-to-([0-9]{1,8})\.mp4\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // CSDM can renumber an export starting at 1, or leave gaps when only a few
    // sequences survive. The numbers give their order, never their round number.
    private sealed record Part(int Number, int Start, int End, FileInfo File);

    private static Part[] ReadFolder(DirectoryInfo dir, Action check)
    {
        var parts = new SortedDictionary<int, Part>();
        foreach (var file in dir.EnumerateFiles())
        {
            var match = Name.Match(file.Name);
            if (!match.Success) continue;
            check();
            int Field(int i) => int.Parse(match.Groups[i].Value, CultureInfo.InvariantCulture);
            var part = new Part(Field(1), Field(2), Field(3), file);
            if (part.Number == 0 || part.Start == 0 || part.Start >= part.End ||
                !parts.TryAdd(part.Number, part) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
        }
        var ordered = parts.Values.ToArray();
        for (int i = 1; i < ordered.Length; i++)
            if (ordered[i - 1].End >= ordered[i].Start) return [];
        return ordered;
    }

    // LocalQueue.Publish moves the entire validated directory into place at once.
    // Match its exact destination and file set only after resolving tick ambiguity.
    private static bool LocalExport(DirectoryInfo dir, Game game, Part[] parts)
    {
        if (!PerfectBackfill.IsPerfect(game) || parts.Length > 50) return false;
        var match = PerfectPlayback.Match(game);
        return dir.Name == Guid.ParseExact(match.Key[..32], "N").ToString("D") &&
            match.Rounds.Length == game.Rounds().Length &&
            parts.Select(p => p.File.Name).SequenceEqual(
                match.Rounds.SelectMany(r => r.Sequences).Select(s => s.FileName), StringComparer.Ordinal) &&
            dir.EnumerateFileSystemInfos().Take(parts.Length + 1).Count() == parts.Length;
    }

    private static Reel[] Assemble(Game game, Part[] parts, Sequence[] sequences, bool local, Action check)
    {
        var files = new List<Footage>();
        foreach (var part in parts)
        {
            check();
            var file = part.File;
            long size = file.Length;
            DateTime modified = file.LastWriteTimeUtc;
            file.Refresh();
            if (size == 0 || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                file.Length != size || file.LastWriteTimeUtc != modified) return [];
            using var locked = file.OpenRead();
            var (duration, keys, frames) = Mp4.Video(file.FullName);
            if (keys.Length is 0 or > 500 || keys[0] != 0 ||
                Math.Abs(duration - (part.End - part.Start) / (double)game.Rate) > (local ? .12 : .125)) return [];
            if (local && (Math.Abs(frames - duration * 60) > .01 || !Mp4.HasAudio(file.FullName))) return [];
            files.Add(new(file.FullName, 0, duration, part.Start, part.End));
        }
        // Reuse the complete-round check against the full kill list. Never
        // piece together a round from unrelated export folders.
        return new Source(files.ToArray(), true).Plan(game, sequences, keepNativeParts:local);
    }

    public static IEnumerable<Plan> Find(string folder, IEnumerable<Game> all, Func<Game, bool> eligible, Action check)
    {
        check();
        var root = new DirectoryInfo(folder);
        for (var ancestor = root; ancestor != null; ancestor = ancestor.Parent)
            if (!ancestor.Exists || ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];

        var games = all.Select(game => (Game: game, ByTick: Sequence.Build(game)
            .ToDictionary(s => (s.Start, s.End)))).ToArray();
        var results = new List<Plan>();
        foreach (var dir in root.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            check();
            try
            {
                if (!Guid.TryParse(dir.Name, out _) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var parts = ReadFolder(dir, check);
                if (parts.Length == 0) continue;
                // Even an old or non-PW game with the same tick ranges makes
                // this folder ambiguous. Only filter after resolving identity.
                var matches = games.Where(g => parts.All(p => g.ByTick.ContainsKey((p.Start, p.End))))
                    .Take(2).ToArray();
                if (matches.Length != 1 || !eligible(matches[0].Game)) continue;
                var (game, byTick) = matches[0];
                bool local = LocalExport(dir, game, parts);
                if (!local && parts.Any(p => DateTime.UtcNow - p.File.LastWriteTimeUtc < TimeSpan.FromMinutes(3)))
                    continue;
                var sequences = parts.Select(p => byTick[(p.Start, p.End)]).ToArray();
                var reels = Assemble(game, parts, sequences, local, check);
                if (reels.Length != 0 && (!local || reels.Length == game.Rounds().Length))
                    results.Add(new(game, reels, true) { LocalNative = local });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A damaged or actively changing export must not block other matches.
            }
        }
        return results.GroupBy(p => p.Game.Id)
            .Select(group => group.Count() == 1 ? group.First() :
                new Plan(group.First().Game, group.SelectMany(p => p.Reels)
                    .DistinctBy(r => r.Round).OrderBy(r => r.Round).ToArray(), true))
            .OrderByDescending(p => p.Game.Date);
    }
}
