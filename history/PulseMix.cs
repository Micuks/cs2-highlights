using System.Runtime.InteropServices;

namespace CsHighlights.History;

// Output time is always the original 60 fps clock. Only the score stretches.
internal static class PulseMix
{
    private const int Rate = 48000, PerFrame = 800;
    internal readonly record struct Anchor(int Output, int Music);

    // Lock the last hit, then walk back to the opening. Prefer full kicks, then
    // eighths or sixteenths. Do not mangle a burst to fit each individual kill.
    internal static Anchor[] Grid(int frames, int[] hits, int[] cuts, Soundtrack? score = null)
    {
        score ??= Soundtrack.Pulse;
        int beat = score.Beat, firstBeat = score.First;
        var points = new List<Anchor>();
        int next = -1, music = 0;
        int variation = (frames % (score.Beats / 4)) * 4 * beat;
        foreach (int frame in hits.Concat(cuts).Distinct().OrderDescending())
        {
            int at = checked(frame * PerFrame);
            if (at < 0 || frame >= frames) throw new InvalidDataException("Invalid rhythm marker.");
            if (next < 0)
            {
                music = firstBeat + variation + beat * (1 + at / beat);
            }
            else
            {
                int gap = next - at;
                if (gap < Rate / 4) continue;
                int seek = 0;
                foreach (int unit in new[] { beat, beat / 2, beat / 4 })
                {
                    int target = music - gap;
                    int candidate = firstBeat + (int)Math.Round((target - firstBeat) / (double)unit) * unit;
                    if (Math.Abs(candidate - target) > gap * .082) continue;
                    seek = music - candidate;
                    break;
                }
                if (seek == 0) continue;
                music -= seek;
            }
            points.Add(new(at, music));
            next = at;
        }
        points.Reverse();
        if (points.Count == 0) points.Add(new(0, firstBeat + variation));
        var first = points[0];
        if (first.Output > 0) points.Insert(0, new(0, first.Music - first.Output));
        int end = checked(frames * PerFrame);
        points.Add(new(end, points[^1].Music + end - points[^1].Output));
        return points.ToArray();
    }

    private sealed class Track
    {
        private readonly short[] wave;
        private readonly int loop, start;
        public Track(string path)
        {
            using var file = File.OpenRead(path);
            var score = Soundtrack.For(path);
            loop = score.Loop;
            start = score.Start;
            wave = new short[(loop + 4096) * 2];
            if (file.Length != score.Bytes) throw new InvalidDataException("Unexpected soundtrack.");
            file.Position = 44 + start * 4;
            file.ReadExactly(MemoryMarshal.AsBytes(wave.AsSpan()));
            // Equal-time crossfade between matching phrases, away from the kick.
            file.Position = 44 + (start - 1920) * 4;
            var pre = new short[1920 * 2];
            file.ReadExactly(MemoryMarshal.AsBytes(pre.AsSpan()));
            for (int i = 0; i < pre.Length; i++)
            {
                int idx = loop * 2 - pre.Length + i;
                double w = (1 - Math.Cos(Math.PI * i / pre.Length)) * .5;
                wave[idx] = (short)(wave[idx] * (1-w) + pre[i] * w);
            }
            Array.Copy(wave, 0, wave, loop*2, 4096*2);
        }

        private int Offset(int position) => 2 * (((position - start) % loop + loop) % loop);

        // Shift the grain to a similar waveform around the requested position.
        // Nearby left and right samples share the offset so stereo stays coherent.
        public int Align(int old, int target)
        {
            if (old == target) return target;
            int a = Offset(old), b = Offset(target - 192);
            double cost = double.PositiveInfinity;
            int best = target;
            for (int i = 0; i <= 384; i += 2)
            {
                int candidate = b + i*2;
                double error = 0;
                for (int j = 0; j < Overlap*2; j += 16)
                {
                    int diff = wave[a+j] - wave[candidate+j];
                    error += (double)diff * diff;
                    if (error >= cost) break;
                }
                if (error < cost) { cost = error; best = target - 192 + i; }
            }
            return best;
        }

        public ReadOnlySpan<short> Samples(int position, int count) => wave.AsSpan(Offset(position), 2*count);
    }

    // Lossy AAC encoding can overshoot the PCM peak on transients such as shots.
    private const double Master = .7943282347242815; // -2 dB after soft limiting
    private const int Hop = 1920, Overlap = 960;
    private static double Gain(FileStream game, Soundtrack score)
    {
        // Sample the game level without normalizing a quiet channel to full scale.
        Span<float> window = stackalloc float[2048];
        double energy = 0;
        long count = 0;
        while (game.Read(MemoryMarshal.AsBytes(window)) is int n && n >= 4)
        {
            for (int i = 0; i < n / 4; i += 8) { energy += window[i]*window[i]; count++; }
        }
        game.Position = 0;
        double gameDb = 10 * Math.Log10(Math.Max(1e-9,energy/Math.Max(1,count)));
        // Match each track to the original mix by measured integrated loudness.
        return Math.Pow(10, (Math.Clamp(gameDb - 3.0, -28, -21.5) + .17 - score.Lufs) / 20);
    }

    public static void Write(string trackFile, string gameFile, string output, int frames, int[] hits, int[] cuts,
        Action? check = null, bool allowShortTail = false)
    {
        var track = new Track(trackFile);
        var score = Soundtrack.For(trackFile);
        var anchors = Grid(frames, hits, cuts, score);
        int length = anchors[^1].Output;
        using var game = File.OpenRead(gameFile);
        // MP4 edit lists can round the last AAC packet down to milliseconds.
        // Some platform clips end AAC slightly before the last video frame.
        // Keep the normal 1 ms limit for local recordings. Only pad complete pairs at EOF.
        const int pair = 2 * sizeof(float);
        long missing = (long)length * pair - game.Length;
        int maxPairs = allowShortTail ? PerFrame - 1 : Rate / 1000;
        if (missing < 0 || missing > maxPairs * pair || missing % pair != 0)
            throw new InvalidDataException("Unexpected decoded game length.");
        int decoded = length - (int)(missing / pair);
        double gain = Gain(game, score);
        using var writer = File.Open(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        int old = anchors[0].Music, mark = 0;
        int[] moments = hits.Distinct().Order().Select(t => t * PerFrame).ToArray();
        float[] samples = new float[Hop * 4];
        for (int segment = 1; segment < anchors.Length; segment++)
        {
            var left = anchors[segment - 1];
            var right = anchors[segment];
            int span = right.Output - left.Output;
            for (int start = left.Output; start < right.Output;)
            {
                if (check != null && start % Rate < Hop) check();
                int remaining = right.Output - start;
                bool last = remaining <= Hop*2;
                int count = last ? remaining : Hop;
                int want = last ? right.Music - count :
                    left.Music + (int)Math.Round((double)(start - left.Output) * (right.Music - left.Music) / span);
                int pos = last ? want : track.Align(old, want);
                var a = track.Samples(old, count);
                var b = track.Samples(pos, count);
                var bytes = MemoryMarshal.AsBytes(samples.AsSpan(0, count * 2));
                int available = Math.Clamp(decoded - start, 0, count) * pair;
                game.ReadExactly(bytes[..available]);
                bytes[available..].Clear();
                for (int i = 0; i < count; i++)
                {
                    int t = start + i;
                    while (mark + 1 < moments.Length && t > (moments[mark]+moments[mark+1])/2) mark++;
                    double weight = (pos == old || i >= Overlap) ? 1 : (1-Math.Cos(Math.PI*i/Overlap))*.5;
                    double duck = 1;
                    if (moments.Length > 0)
                    {
                        int d = t - moments[mark];
                        duck -= .36 * Math.Max(0, 1 - Math.Abs(d)/(d < 0 ? 4800d : 13440d));
                    }
                    double volume = gain * duck * Math.Min(1, Math.Min(t/2400d, (length-t)/21600d)) / 32768;
                    for (int j = i*2; j <= i*2+1; j++)
                    {
                        double value = samples[j] * .94 + (a[j]+(b[j]-a[j])*weight) * volume;
                        if (Math.Abs(value) > .80) value = Math.CopySign(.80 + .12 * Math.Tanh((Math.Abs(value)-.80)/.12), value);
                        samples[j] = (float)(value * Master);
                    }
                }
                writer.Write(bytes);
                old = pos + count;
                start += count;
            }
        }
    }
}
