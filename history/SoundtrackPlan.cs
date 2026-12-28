using System.Text.Json;
using CsHighlights.Player;
using static CsHighlights.History.EditQueue;

namespace CsHighlights.History;

internal static class SoundtrackPlan
{
    // Never use an arbitrary path from the saved selection. Missing or incomplete
    // packs degrade to the locally available tracks, including Pulse-only installs.
    public static Dictionary<string,string> Available(string pulse)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(pulse))!;
        CheckDirectory(dir);
        var files = new Dictionary<string,string>();
        foreach (var t in Soundtrack.Catalog)
        {
            var file = new FileInfo(t == Soundtrack.Pulse ? pulse : Path.Combine(dir, t.Name + ".wav"));
            if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length == t.Bytes)
                files.Add(t.Name, file.FullName);
        }
        return files;
    }

    public static Dictionary<string,string> Plan(Movie[] movies, string[] names, string scratch, bool partial = false)
    {
        string file = Path.Combine(scratch, "soundtracks-v1.json");
        Dictionary<string,string> saved = [];
        var info = new FileInfo(file);
        if (info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length is > 0 and < 8388608)
        {
            try { saved = Store.Read<Dictionary<string,string>>(file); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        }
        var result = new Dictionary<string,string>();
        var count = names.ToDictionary(n => n, _ => 0);
        foreach (var movie in movies)
            if (saved.TryGetValue(movie.Name, out var song) && song != null && count.ContainsKey(song))
            {
                result[movie.Name] = song;
                count[song]++;
            }
        if (result.Count == movies.Length) return result;

        // The two gallery orders differ when a replay was backfilled. Give direct
        // neighbours precedence over global balance, then break ties by game ID.
        var recent = movies.OrderByDescending(m => m.WrittenUtc).ToArray();
        var indices = movies.Select((m,i) => (m.Name,i)).ToDictionary(p => p.Name, p => p.i);
        for (int i = 0; i < recent.Length; i++)
        {
            var movie = recent[i];
            if (result.ContainsKey(movie.Name)) continue;
            var penalty = names.ToDictionary(n => n, _ => 0);
            void Neighbours(Movie[] order, int at)
            {
                for (int d = -3; d <= 3; d++)
                    if (d != 0 && at+d >= 0 && at+d < order.Length && result.TryGetValue(order[at+d].Name, out var id))
                        penalty[id] += Math.Abs(d) switch { 1 => 1000, 2 => 12, _ => 4 };
            }
            Neighbours(movies, indices[movie.Name]);
            Neighbours(recent, i);
            string pick = names.OrderBy(n => penalty[n] / 1000)
                .ThenBy(n => penalty[n] % 1000 + count[n] * 6 + (i < 3 && n == Soundtrack.Pulse.Name ? 8 : 0))
                .ThenBy(n => Store.Hash(movie.Name + "|" + n), StringComparer.Ordinal).First();
            result.Add(movie.Name, pick);
            count[pick]++;
        }
        // A resolution upgrade stages a single movie outside the main library.
        if (partial)
        {
            foreach (var (name, id) in result) saved[name] = id;
            AtomicJson(file, saved);
        }
        else AtomicJson(file, result);
        return result;
    }
}
