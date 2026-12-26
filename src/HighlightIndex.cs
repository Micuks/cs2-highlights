using System.Text.Json;

namespace CsHighlights;

public sealed record HighlightRound(int Round, int Kills, int StartFrame, int Frames, int[] KillFrames);

public sealed class HighlightIndex(string map)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly List<HighlightRound> rounds = [];

    public int Version => 1;
    public string Map => map;
    public int Fps => Replay.Fps;
    public int TotalFrames { get; private set; }
    public IReadOnlyList<HighlightRound> Rounds => rounds;

    // Kills counts the confirmed round total. A missing recording has no marker.
    public void AddRound(int round, int kills, int frames, int[] localKillFrames)
    {
        int start = TotalFrames;
        int[] markers = Array.ConvertAll(localKillFrames, frame => start + frame);
        rounds.Add(new(round, kills, start, frames, markers));
        TotalFrames += frames;
    }

    public void Write(string movie)
    {
        if (!File.Exists(movie)) throw new FileNotFoundException("Missing exported video", movie);
        string path = Path.ChangeExtension(movie, ".json");
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
