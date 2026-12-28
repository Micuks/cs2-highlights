using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CsHighlights.History;

internal sealed record Plan(Game Game, Reel[] Reels, bool Exact)
{
    internal bool LocalNative { get; init; }
}
internal sealed record Pending(FileInfo File, Game? Seed, string Cache);
internal sealed record Snapshot(string Replays, string PlayerHash);
internal sealed record Receipt(string File, int[] Rounds, bool Exact);
internal static class Store
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static T Read<T>(string file) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(file), Json)
        ?? throw new InvalidDataException();
    public static void Save(string file, object obj)
    {
        string temp = file + ".writing";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(obj, Json));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    public static string DirectoryAt(string path)
    {
        var dir = Directory.CreateDirectory(path);
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        return dir.FullName;
    }
}

internal sealed class Catalog
{
    public readonly Dictionary<string, Game> Games = new();
    public readonly List<Pending> Pending = [];
    public readonly List<(Game Game, FileInfo File)> ParsedFiles = [];
    public readonly HashSet<string> Errors = [];
    public readonly HashSet<string> Demos = new(StringComparer.OrdinalIgnoreCase);
    public int TotalDemos { get; private set; }

    public void Discover(Game[] seed, string replays, string perfectWorld, string cache, Action check, string? imports = null,
        Func<FileInfo, bool>? published = null)
    {
        var known = new Dictionary<string, Game>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in seed)
        {
            game.Validate();
            if (game.Kills != null) Games[game.Id] = game;
            if (!string.IsNullOrEmpty(game.File)) known[game.File] = game;
        }
        foreach (var folder in new[] { perfectWorld, imports, replays }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (folder == null || !Directory.Exists(folder) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) continue;
            var candidates = folder != replays ? PerfectWorld.LocalFiles(folder)
                : new DirectoryInfo(folder).EnumerateFiles("*.dem");
            foreach (var f in candidates)
            {
                if (f.Length == 0 || f.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || (DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromMinutes(3)
                        && (folder != imports || published?.Invoke(f) != true))) continue;
                Demos.Add(f.Name);
                if (++TotalDemos % 20 == 0) check();
                var entry = folder == replays ? known.GetValueOrDefault(f.Name) : null;
                if (entry?.Kills != null) { ParsedFiles.Add((entry, f)); continue; }
                string key = Store.Hash($"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}");
                string path = Path.Combine(cache, key + ".json");
                if (File.Exists(path))
                {
                    var game = Store.Read<Game>(path).Validate();
                    Games.TryAdd(game.Id, game);
                    ParsedFiles.Add((game, f));
                }
                else if (File.Exists(path + ".failed") && File.GetLastWriteTimeUtc(path + ".failed") >
                    DateTime.UtcNow.AddDays(-1)) Errors.Add(key);
                else Pending.Add(new(f, entry, path));
            }
        }
        static DateTimeOffset Date(Pending p) => p.Seed?.Date ?? p.File.LastWriteTimeUtc;
        Pending.Sort((a, b) => Date(b).CompareTo(Date(a)));
    }

    public Plan[] Match(IEnumerable<Source> sources)
    {
        var games = Games.Values.Select(g => (Game: g, Seq: Sequence.Build(g))).ToArray();
        var plans = new List<Plan>();
        foreach (var source in sources)
        {
            var matches = games.Where(g => source.Matches(g.Game, g.Seq)).Take(2).ToArray();
            if (matches.Length != 1) continue;
            var (game, seq) = matches[0];
            var reels = source.Plan(game, seq);
            if (reels.Length > 0) plans.Add(new(game, reels, source.Exact));
        }
        return plans.GroupBy(p => p.Game.Id)
            .Select(g => g.OrderByDescending(p => p.Reels.Length).ThenByDescending(p => p.Exact).First())
            .OrderByDescending(p => p.Game.Date).ToArray();
    }
}
