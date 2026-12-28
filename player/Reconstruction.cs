using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CsHighlights.Player;

internal sealed partial class PlayerWindow
{
    // A reconstructed movie is an additional edition. Never consume the
    // recording request or release its protected Demo on that basis.
    private sealed record CapturePlan(int Version, int Pending, PlannedGame[] Matches);
    private sealed record PlannedGame(string Key, string Map, PlannedRound[] Rounds);
    private sealed record PlannedRound(int Round, int[] KillTicks);
    private sealed record CatalogEntry(string Source, string Id, DateTimeOffset Date, string Map);

    private static T? LocalIndex<T>(string name, int limit)
    {
        var file = new FileInfo(Path.Combine(Program.Home, "history", name));
        if (!file.Exists || file.Length > limit ||
            ((file.Attributes | file.Directory!.Attributes) & FileAttributes.ReparsePoint) != 0) return default;
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream, HistoryJson);
    }

    private int RebuiltCount()
    {
        try
        {
            if (LocalIndex<CapturePlan>("pw-playback.json", 4<<20) is not
                    { Version: 1, Pending: > 0 and <= 1200, Matches: { } games } plan ||
                games.Length != plan.Pending || LocalIndex<CatalogEntry[]>("queue.json", 16<<20) is not { } all)
                return 0;
            var dates = new Dictionary<string, CatalogEntry>();
            foreach (var g in all)
                if (g is { Source: "perfectworld", Id.Length: > 0 })
                    dates.TryAdd(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("demo/" + g.Id))),g);
            int count = 0;
            foreach (var game in games)
            {
                if (game is not { Key.Length: 64, Map.Length: > 0 and <= 53, Rounds.Length: > 0 } ||
                    !dates.TryGetValue(game.Key,out var g) || g.Map != game.Map ||
                    game.Rounds.Any(r => r is not { KillTicks.Length: >= 3 and <= 32 })) continue;
                var date = g.Date.LocalDateTime.ToString("yyyy-MM-dd HH-mm-ss-fff", CultureInfo.InvariantCulture);
                var best = game.Rounds.Max(r => r.KillTicks.Length);
                var movie = cuts.Find($"{date}_{game.Map}_3D_{best}K_{game.Rounds.Length}R.mp4");
                if (movie != null && movie.Rounds.Length == game.Rounds.Length &&
                    game.Rounds.Zip(movie.Rounds).All(p => p.First.Round == p.Second.Round &&
                        p.First.KillTicks.Length == p.Second.Kills && p.Second.KillFrames.Length == p.Second.Kills))
                    count++;
            }
            return count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return 0;
        }
    }
}
