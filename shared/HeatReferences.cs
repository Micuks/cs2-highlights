using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsHighlights.Heat;

internal sealed record ProProfile(string Name, HeatEntry[] Matches)
{
    public const string Ladder = "FACEIT 5v5";
    public ProProfile ForPool(bool faceit) =>
        this with { Matches = Matches.Where(m => (m.Source == Ladder) == faceit).ToArray() };
    public HeatEntry[] ForMap(string code) => Matches.Where(m => m.Map==code).ToArray();
}

internal sealed record ProEdition(int Year, string[] Top5, DateTimeOffset Published, long Sequence)
{
    public int Rank(string name) => Array.FindIndex(Top5, s =>
        string.Equals(s, name, StringComparison.OrdinalIgnoreCase)) + 1;
}

// The player only reads this on-disk snapshot. Optional edition metadata
// is backwards compatible with the original offline packs.
internal sealed record FaceitSummary(string Name, string Map, DateOnly First, DateOnly Last,
    int Games, int Wins, int Kills, int Deaths);

internal sealed record ProBook(int Version, ProProfile[] Players, ProEdition? Edition = null,
    FaceitSummary[]? Faceit = null)
{
    public const string DirectoryName = "pro-heat-v1";
    public const string FileName = "catalog.json";
    public const int MaxBytes = 4 << 20;
    public static readonly ProBook Empty = new(1, []);
    private static bool ValidName(string? name) => name is { Length: >=1 and <=20 } &&
        Regex.IsMatch(name,@"\A[A-Za-z0-9_.-]+\z");
    public int Rank(string name) => Edition?.Rank(name) ?? 0;
    public IEnumerable<ProProfile> Ordered()
    {
        if (Edition == null) return Players;
        var byName = Players.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        return Edition.Top5.Select(n => byName.GetValueOrDefault(n) ?? new ProProfile(n, []))
            .Concat(Players.Where(p => Rank(p.Name) == 0));
    }
    public static ProBook Load(string folder)
    {
        var path=Path.Combine(folder,FileName);
        if (!File.Exists(path)) return Empty;
        return Parse(HeatData.ReadSmall(path, MaxBytes));
    }

    public static ProBook Parse(byte[] data)
    {
        if (data.Length > MaxBytes) throw new InvalidDataException("Pro size");
        var book=JsonSerializer.Deserialize<ProBook>(data,HeatData.Json);
        if (book is not { Version: 1, Players.Length: >0 and <=128 })
            throw new InvalidDataException("Pro catalog");
        if (book.Edition is { } ed && (ed.Year is <2023 or >2100 || ed.Top5 is not { Length: 5 } ||
            ed.Top5.Any(n => !ValidName(n)) || ed.Top5.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=5 ||
            ed.Sequence < 1 || ed.Published.Year < ed.Year || ed.Published.Year > 2100))
            throw new InvalidDataException("Pro ranking");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (book.Faceit is { } rows && (rows.Length>2000 ||
            rows.Any(r => r is null || !ValidName(r.Name) || !HeatData.SafeMap(r.Map) ||
                r.First.Year<2023 || r.Last.Year>2100 || r.First>r.Last ||
                r.Games is <1 or >5000 || r.Wins<0 || r.Wins>r.Games ||
                r.Kills<0 || r.Kills>r.Games*200 || r.Deaths<0 || r.Deaths>r.Games*128) ||
            rows.DistinctBy(r => (r.Name,r.Map)).Count()!=rows.Length))
            throw new InvalidDataException("FACEIT summaries");
        var total=0;
        foreach (var p in book.Players)
        {
            if (p is not { Matches.Length: >=1 and <=1000 } || !ValidName(p.Name) || !names.Add(p.Name) ||
                (total+=p.Matches.Length)>8000)
                throw new InvalidDataException("Pro profile");
            var ids=new HashSet<string>();
            var blobs=new HashSet<string>();
            foreach (var m in p.Matches)
            {
                if (m is not { Rate: >= 1 and <= 256, Rounds: >= 1 and <= 128,
                        Ticks: > 0 and <= 10000000, Kills: >=0 and <=1000, Deaths: >=0 and <=1000,
                        Source.Length: >0 and <=64, Report: null } ||
                    !HeatData.SafeMap(m.Map) || !HeatData.Digest(m.Id) || !HeatData.Digest(m.Blob) ||
                    m.Date.Year is <2023 or >2100 || m.Source.Any(char.IsControl) ||
                    !ids.Add(m.Id) || !blobs.Add(m.Blob))
                    throw new InvalidDataException("Pro sample");
            }
        }
        return book;
    }
}
