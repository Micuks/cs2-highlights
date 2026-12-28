namespace CsHighlights.History;

// Timings are in stereo sample pairs. Each loop ends on the same phase
// as it starts. Round the beat to a multiple of four for exact subdivisions.
internal sealed record Soundtrack(string Name, int Seconds, int Beat, int First, int Start, int Beats, double Lufs)
{
    public int Loop => Beat * Beats;
    public long Bytes => 44 + Seconds * 48000L * 4;
    public bool Aligned(PulseMix.Anchor a) => (a.Music - First) % (Beat / 4) == 0;

    public static readonly Soundtrack Pulse = new("Pulse", 32, 24000, 214944, 198000, 48, -11);
    public static readonly Soundtrack[] Catalog =
    [
        Pulse,
        new("Switchblade", 48, 28800, 27552, 23616, 64, -21),
        new("Orbit", 48, 22500, 21300, 17700, 96, -18.8),
        new("Nightshift", 48, 20572, 19372, 15772, 96, -15.8),
        new("Rift", 48, 19200, 18624, 15024, 112, -18.8),
        new("Breakline", 48, 16552, 15304, 11704, 120, -15.4)
    ];

    public static Soundtrack For(string path) =>
        Catalog.FirstOrDefault(t => Path.GetFileNameWithoutExtension(path) == t.Name) ?? Pulse;
}
