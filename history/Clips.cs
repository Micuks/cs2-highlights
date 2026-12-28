using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.History;

internal sealed record Kill(int Round, int Tick, bool Valid);
internal sealed record Cut(string Path, double Start, double Duration, double[] Marks);
internal sealed record Reel(int Round, Cut[] Cuts);
internal sealed record Chapter(int Round, int Kills, int StartFrame, int Frames, int[] KillFrames);
internal sealed record Game(string Id, string File, DateTimeOffset Date, string Map, string Source,
    int Rate, int End, Kill[]? Kills)
{
    public IGrouping<int, Kill>[] Rounds() => (Kills ?? []).Where(k => k.Valid && k.Round is > 0 and <= 1000)
        .OrderBy(k => k.Tick).GroupBy(k => k.Round).Where(g => g.Count() is >= 3 and <= 32)
        .OrderBy(g => g.Key).ToArray();

    public Game Validate()
    {
        if (string.IsNullOrEmpty(Id) || !Regex.IsMatch(Id, @"\A[a-zA-Z0-9_-]{1,80}\z") ||
            string.IsNullOrEmpty(Map) || !Regex.IsMatch(Map, @"\A[a-zA-Z0-9_-]{1,56}\z") ||
            Date.Year is < 2012 or > 2100 || Rate is < 1 or > 256 || End < 0 ||
            Kills is { Length: > 1000 } || (Kills?.Any(k => k.Tick is < 0 or > 10000000) ?? false))
            throw new InvalidDataException();
        return this;
    }

    // Read only the local player's events. Never keep csda's chat, names, addresses or IDs.
    public static Game FromDemo(string json, string account, string file, DateTimeOffset date)
    {
        if (new FileInfo(json).Length > 128 * 1024 * 1024) throw new InvalidDataException();
        using var data = JsonDocument.Parse(System.IO.File.ReadAllBytes(json));
        var d = data.RootElement;
        static string Value(JsonElement node, string key) => node.GetProperty(key).ToString();
        static int Number(JsonElement node, string key) => node.GetProperty(key).GetInt32();
        if (Value(d, "game") != "CS2") throw new InvalidDataException();
        var own = new List<Kill>();
        if (d.GetProperty("players").TryGetProperty(account, out _))
        {
            foreach (var k in d.GetProperty("kills").EnumerateArray())
            {
                if (Value(k, "killerSteamId") != account) continue;
                int a = Number(k, "killerSide"), b = Number(k, "victimSide");
                bool valid = (a, b) is (2, 3) or (3, 2) && Value(k, "victimSteamId") != account &&
                    !k.GetProperty("isKillerControllingBot").GetBoolean();
                own.Add(new(Number(k, "roundNumber"), Number(k, "tick"), valid));
            }
        }
        return new Game(Value(d, "checksum"), file, date, Value(d, "mapName"), Value(d, "source"),
            (int)Math.Round(d.GetProperty("tickrate").GetDouble()), Number(d, "tickCount"),
            own.OrderBy(k => k.Tick).ToArray()).Validate();
    }
}

internal sealed record Sequence(int Start, int End, Kill[] Kills)
{
    // CSDM 3.17, player's kills, 5 seconds lead-in / 2 seconds tail. Adjacent hits
    // at most 10 seconds apart share a sequence, even if the two clips don't overlap.
    public static Sequence[] Build(Game game)
    {
        var output = new List<Sequence>();
        var group = new List<Kill>();
        void Flush()
        {
            if (group.Count == 0) return;
            int end = group[^1].Tick + 2 * game.Rate;
            output.Add(new(Math.Max(1, group[0].Tick - 5 * game.Rate),
                game.End > 0 ? Math.Min(end, game.End) : end, group.ToArray()));
            group.Clear();
        }
        foreach (var k in (game.Kills ?? []).Where(k => k.Valid).OrderBy(k => k.Tick))
        {
            if (group.Count > 0 && k.Tick - group[^1].Tick > 10 * game.Rate) Flush();
            group.Add(k);
        }
        Flush();
        return output.ToArray();
    }
}

internal sealed record Footage(string Path, double Start, double Duration, int? First, int? Last);
internal sealed record Source(Footage[] Parts, bool Exact)
{
    private static readonly Regex Name = new(@"\Asequence-(\d{1,4})-tick-(\d{1,8})-to-(\d{1,8})\.mp4\z");
    public static IEnumerable<Source> Find(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var dir in new DirectoryInfo(folder).EnumerateDirectories())
        {
            if (!Guid.TryParse(dir.Name, out _) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var parts = new SortedDictionary<int, Footage>();
            Source? combined = null;
            foreach (var file in dir.EnumerateFiles("*.mp4"))
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length == 0 ||
                    DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromMinutes(3)) continue;
                try
                {
                    var hit = Name.Match(file.Name);
                    if (!hit.Success && file.Name != "output.mp4") continue;
                    var (seconds, keys, frames) = Mp4.Video(file.FullName);
                    if (keys.Length == 0 || keys.Length > 500 || keys[0] != 0 || seconds > 2400) continue;
                    if (hit.Success)
                    {
                        int Field(int n) => int.Parse(hit.Groups[n].Value, CultureInfo.InvariantCulture);
                        parts[Field(1)] = new(file.FullName, 0, seconds, Field(2), Field(3));
                    }
                    else if (Math.Abs(frames / seconds - 30) < 0.5)
                    {
                        // The old NVENC profile restarts its 250-frame GOP at every
                        // concat boundary. Trust only complete, distinctive timelines.
                        var splits = keys.Where((key, i) => i == 0 ||
                            Math.Abs(key - keys[i - 1] - 250d / 30) > 0.001).Append(seconds).ToArray();
                        var clips = splits.Zip(splits.Skip(1), (s, e) =>
                            new Footage(file.FullName, s, e - s, null, null)).ToArray();
                        if (clips.All(c => c.Duration > 0)) combined = new(clips, false);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
            }
            if (parts.Count >= 2 && parts.Keys.SequenceEqual(Enumerable.Range(1, parts.Count)))
                yield return new(parts.Values.ToArray(), true);
            if (combined != null) yield return combined;
        }
    }

    public bool Matches(Game game, Sequence[] sequences)
    {
        if (sequences.Length < Parts.Length || Parts.Length == 0) return false;
        // A named partial render can still contain complete individual rounds. An
        // anonymous file needs all segments and several independently varying gaps.
        if (!Exact && (Parts.Length != sequences.Length || Parts.Length < 6 ||
            Parts.Where(p => p.Duration > 7.25).Select(p => Math.Round(p.Duration, 1)).Distinct().Count() < 3))
            return false;
        for (int i = 0; i < Parts.Length; i++)
        {
            var s = sequences[i];
            var f = Parts[i];
            if (Exact && (s.Start != f.First || s.End != f.Last)) return false;
            if (!Exact && Math.Abs(f.Duration - (s.End - s.Start) / (double)game.Rate) > 0.125) return false;
        }
        return true;
    }

    public Reel[] Plan(Game game, Sequence[] sequences, bool keepNativeParts = false)
    {
        var reels = new List<Reel>();
        foreach (var round in game.Rounds())
        {
            var cuts = new List<Cut>();
            int seen = 0;
            foreach (var (seq, file) in sequences.Zip(Parts))
            {
                // A bad named file only invalidates its own round. Never fill its
                // missing kills with frames from the adjacent sequence.
                if (seq.Kills.Any(k => k.Round != round.Key) ||
                    Math.Abs(file.Duration - (seq.End - seq.Start) / (double)game.Rate) > 0.125) continue;

                // The isolated recorder has already cut these to the requested
                // round. Keep complete takes in the original film, including
                // sub-frame rounding at the tail. QuickCut trims the pauses
                // for the two edited versions without re-encoding the source.
                if (keepNativeParts && Exact && file.Start == 0 && file.First == seq.Start && file.Last == seq.End &&
                    file.Duration is >= 1 and <= 36 && seq.Kills.Length>0)
                {
                    var times=seq.Kills.Select(k=>(k.Tick-seq.Start)/(double)game.Rate).ToArray();
                    if (times[0] >= 0 && times[^1] < file.Duration)
                    {
                        cuts.Add(new(file.Path,0,file.Duration,times));
                        seen+=times.Length;
                        continue;
                    }
                }

                for (int i = 0; i < seq.Kills.Length; )
                {
                    int j = i + 1;
                    while (j < seq.Kills.Length && seq.Kills[j].Tick - seq.Kills[j-1].Tick <= 7 * game.Rate) j++;
                    int first = Math.Max(seq.Start, seq.Kills[i].Tick - 5 * game.Rate);
                    int last = Math.Min(seq.End, seq.Kills[j-1].Tick + 2 * game.Rate);
                    double offset = (first - seq.Start) / (double)game.Rate;
                    double duration = Math.Min(file.Duration - offset, (last - first) / (double)game.Rate);
                    var marks = seq.Kills[i..j].Select(k => (k.Tick - first) / (double)game.Rate).ToArray();
                    if (duration >= 1 && marks[^1] < duration)
                    {
                        cuts.Add(new(file.Path, file.Start + offset, duration, marks));
                        seen += marks.Length;
                    }
                    i = j;
                }
            }
            if (seen == round.Count() && cuts.Sum(c => c.Duration) < 179)
                reels.Add(new(round.Key, cuts.ToArray()));
        }
        return reels.ToArray();
    }
}
