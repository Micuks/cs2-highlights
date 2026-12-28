using System.Text.RegularExpressions;

namespace CsHighlights.History;

internal sealed record ReplayMatch(string Key, string Demo, string Map, int Rate, ReplayRound[] Rounds);
internal sealed record ReplayRound(int Round, int[] KillTicks, ReplaySegment[] Sequences);
internal sealed record ReplaySegment(int Number, int StartTick, int EndTick)
{
    internal string FileName => $"sequence-{Number}-tick-{StartTick}-to-{EndTick}.mp4";
}

internal static class PerfectPlayback
{
    internal static ReplayMatch Match(Game game) =>
        new(Store.Hash("demo/" + game.Id), game.File, game.Map, game.Rate, Targets(game));

    private static ReplayRound[] Targets(Game game)
    {
        // Keep the original sequence numbers and tick ranges so returned MP4s
        // can pass PerfectSequences.Find even when unrelated rounds are omitted.
        var sequences = Sequence.Build(game)
            .Select((s, i) => (Number: i + 1, Span: s))
            .Where(p => p.Span.Kills.All(k => k.Round == p.Span.Kills[0].Round) &&
                p.Span.Start <= p.Span.Kills[0].Tick && p.Span.Kills[^1].Tick < p.Span.End &&
                p.Span.End - p.Span.Start >= game.Rate)
            .ToLookup(p => p.Span.Kills[0].Round);
        return game.Rounds()
            .Where(r => sequences[r.Key].Sum(p => p.Span.Kills.Length) == r.Count())
            .Select(r => new ReplayRound(r.Key, r.Select(k => k.Tick).ToArray(),
                sequences[r.Key].Select(p => new ReplaySegment(p.Number, p.Span.Start, p.Span.End)).ToArray()))
            .ToArray();
    }

    // The caller supplies only demos still present in the catalog scan.
    public static ReplayMatch[] Save(string root, IEnumerable<Game> games, PerfectBackfill perfect,
        IDictionary<string, Receipt> saved)
    {
        var matches = games.Where(g => PerfectBackfill.IsPerfect(g) && perfect.Eligible(g) &&
                !saved.ContainsKey(g.Id) && !string.IsNullOrEmpty(g.File) &&
                Regex.IsMatch(g.File, @"\A[^\\/<>:""|?*\x00-\x1f]{1,251}\.(dem|zip)\z",
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
            .DistinctBy(g => g.Id).OrderByDescending(g => g.Date).ThenBy(g => g.Id, StringComparer.Ordinal)
            .Select(Match)
            .Where(m => m.Rounds.Length > 0).ToArray();
        EditQueue.AtomicJson(Path.Combine(root, "pw-playback.json"), new
        {
            version = 1, pending = matches.Length, rounds = matches.Sum(m => m.Rounds.Length), matches
        });
        return matches;
    }
}
