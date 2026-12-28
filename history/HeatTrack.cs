using CsHighlights.Heat;

namespace CsHighlights.History;

// The same representation also accepts CSDM event-only history (empty Samples).
internal sealed record SpatialReplay(string Id, string Map, string Source, int Rate, int End, bool Found,
    Kill[] Kills, int[][] Rounds, int[][] Events, int[][] Samples, DateTimeOffset? Date = null)
{
    public Game CatalogGame(string file, DateTimeOffset start) =>
        new Game(Id, file, start, Map, Source, Rate, End, Kills).Validate();

    public HeatPoint[] Points(Action check)
    {
        if (!Found || !HeatData.SafeMap(Map) || Rate is < 1 or > 256 || Rounds is not { Length: > 0 and <= 1000 }
            || Samples is not { Length: <= 200000 } || Events is not { Length: <= 6000 })
            throw new InvalidDataException();
        var windows = new Dictionary<int, (int Start, int Stop)>();
        foreach (var r in Rounds)
        {
            if (r is not { Length: 3 } || r[0] is < 1 or > 1000 || !windows.TryAdd(r[0], (r[1], r[2])))
                throw new InvalidDataException();
        }
        var result = new List<HeatPoint>();
        var deaths = new Dictionary<int, int>();
        int Phase(int elapsed) => elapsed < 0 ? 3 : elapsed < 30 * Rate ? 0 : elapsed < 60 * Rate ? 1 : 2;
        foreach (var e in Events)
        {
            if (e is not { Length: 7 } || !windows.TryGetValue(e[0], out var w) ||
                e[2] is not (2 or 3) || e[3] is not (0 or 1 or 3) || e[1] is < 0 or > 10000000) continue;
            if (e[3] == (int)HeatKind.Death && e[1] >= w.Start)
                deaths[e[0]] = Math.Min(deaths.GetValueOrDefault(e[0], int.MaxValue), e[1]);
            if (!HeatData.Position(e[4], e[5], e[6])) continue;
            var phase = w.Start > 0 ? Phase(e[1] - w.Start) : 3;
            result.Add(new((HeatKind)e[3], (byte)e[2], (byte)phase, e[4], e[5], e[6], 1));
        }
        // Integrate elapsed ticks, not the number of samples. End at the first
        // death or round end. Never interpolate through a disconnect or timeout.
        var dwell = new Dictionary<(int X, int Y, int Z, byte Team, byte Phase), int>();
        int step = Math.Max(1, (Rate + 7) / 8);
        for (int i = 0; i < Samples.Length; i++)
        {
            if (i % 1024 == 0) check();
            int[] s = Samples[i];
            if (s is not { Length: 6 } || !windows.TryGetValue(s[0], out var w) ||
                s[2] is not (2 or 3) || !HeatData.Position(s[3], s[4], s[5]) ||
                w.Start <= 0 || w.Stop <= w.Start || s[1] < w.Start || s[1] > 10000000) continue;
            int tick = s[1], next = tick + step;
            if (i + 1 < Samples.Length && Samples[i + 1] is { Length: 6 } after && after[0] == s[0])
            {
                if (after[1] <= tick) continue;
                if (after[1] - tick <= 2 * step) next = after[1];
            }
            int end = Math.Min(next, Math.Min(w.Stop, deaths.GetValueOrDefault(s[0], int.MaxValue)));
            while (tick < end)
            {
                int phase = Phase(tick - w.Start);
                int limit = phase == 2 ? end : Math.Min(end, w.Start + (phase + 1) * 30 * Rate);
                // 8 world units are about 1–2 pixels at standard radar resolution.
                var key = ((int)Math.Round(s[3] / 8.0) * 8, (int)Math.Round(s[4] / 8.0) * 8,
                    s[5], (byte)s[2], (byte)phase);
                if (HeatData.Position(key.Item1, key.Item2, key.Item3))
                    dwell[key] = dwell.GetValueOrDefault(key) + limit - tick;
                tick = limit;
            }
        }
        foreach (var (p, ticks) in dwell)
            result.Add(new(HeatKind.Time, p.Team, p.Phase, p.X, p.Y, p.Z, ticks));
        return result.ToArray();
    }
}
