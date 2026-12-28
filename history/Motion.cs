namespace CsHighlights.History;

internal static class Motion
{
    private const int Width = 96, Area = Width * 54, MaxBurst = 8;
    private static readonly int[] Centers =
        [15 * Width + 23, 15 * Width + 73, 27 * Width + 48, 38 * Width + 23, 38 * Width + 73];
    // Check small shifts first. Repeated textures can have equally good
    // matches many pixels away, especially along the edge of a wall.
    private static readonly (int X, int Y, int Offset)[] Search =
        (from y in Enumerable.Range(-8, 17)
         from x in Enumerable.Range(-10, 21)
         where (x != 0 || y != 0) && (Math.Abs(x) <= 2 || Math.Abs(y) <= 2)
         orderby x * x + y * y
         select (x, y, y * Width + x)).ToArray();
    private readonly record struct Match(int X, int Y, int Strength);
    private readonly record struct Burst(int First, int Last, bool Vertical, int Strength);

    public static (int First, int Last, bool Vertical)[] Swipes(string file, int frames, int[] hits, int[] cuts,
        Action? check = null)
    {
        check?.Invoke();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.SequentialScan);
        if (frames is < 1 or > 2_000_000 || stream.Length != (long)frames * Area)
            throw new InvalidDataException("Unexpected luma frame count.");

        var blocked = new bool[frames];
        void Guard(int[] events, int radius)
        {
            foreach (int frame in events)
            {
                if ((uint)frame >= frames) continue;
                int start = Math.Max(0, frame - radius);
                Array.Fill(blocked, true, start, Math.Min(frames, frame + radius + 1) - start);
            }
        }
        Guard(hits, 14);
        Guard(cuts, 12);

        var output = new List<(int First, int Last, bool Vertical)>();
        var candidates = new List<Burst>();
        var scores = new int[MaxBurst];
        int length = 0, sum = 0, direction = 0, elapsed = 0;
        bool held = false;
        Burst best = default;

        // Keep only the strongest eight frames of a sustained pan. Do not
        // restart it at four-second boundaries or pulse on every frame.
        void Finish()
        {
            if (best.Strength > 0)
            {
                if (candidates.Count > 0 && candidates[0].First / 240 != best.First / 240) Select();
                candidates.Add(best);
            }
            length = sum = elapsed = 0;
            held = false;
            best = default;
        }

        void Select()
        {
            int earliest = output.Count == 0 ? 0 : output[^1].Last + 16;
            var chosen = new List<Burst>(2);
            foreach (var pan in candidates.OrderByDescending(c => c.Strength))
            {
                if (pan.First < earliest || chosen.Any(c => c.Last + 16 > pan.First && pan.Last + 16 > c.First))
                    continue;
                chosen.Add(pan);
                if (chosen.Count == 2) break;
            }
            foreach (var pan in chosen.OrderBy(c => c.First))
                output.Add((pan.First, pan.Last, pan.Vertical));
            candidates.Clear();
        }

        var previous = new byte[Area];
        var current = new byte[Area];
        stream.ReadExactly(previous);
        for (int frame = 1; frame < frames; frame++)
        {
            if ((frame & 31) == 0) check?.Invoke();
            stream.ReadExactly(current);
            var (axis, strength) = blocked[frame] ? default : Pan(previous, current);
            // Old 30 fps captures often contain alternating repeated frames
            // after conversion to 60 fps. Bridge one near-duplicate without
            // counting it as a motion match or crossing a protected interval.
            if (axis == 0 && direction != 0 && !held && !blocked[frame] && Duplicate(previous, current))
            {
                held = true;
                elapsed++;
                (previous, current) = (current, previous);
                continue;
            }
            if (direction != axis) Finish();
            held = false;
            direction = axis;
            if (axis != 0)
            {
                int slot = length % MaxBurst;
                if (length >= MaxBurst) sum -= scores[slot];
                scores[slot] = strength;
                sum += strength;
                length++;
                elapsed++;
                if (length >= 3 && sum > best.Strength)
                    best = new(frame + 1 - Math.Min(elapsed, MaxBurst), frame, Math.Abs(axis) == 2, sum);
            }
            (previous, current) = (current, previous);
        }
        Finish();
        Select();
        check?.Invoke();
        return output.ToArray();
    }

    private static bool Duplicate(byte[] previous, byte[] current)
    {
        int error = 0;
        for (int i = 0; i < Area; i += 7)
        {
            error += Math.Abs(previous[i] - current[i]);
            if (error > Area / 7) return false;
        }
        return true;
    }

    // A pan moves most of the view together. A gun model or a moving player
    // usually occupies only one or two tiles. Keep the sign until grouping.
    private static (int Axis, int Strength) Pan(byte[] previous, byte[] current)
    {
        Span<Match> matches = stackalloc Match[5];
        int n = 0;
        foreach (int center in Centers)
        {
            var match = Track(previous, current, center);
            if (match.Strength > 0) matches[n++] = match;
        }
        if (n < 3) return default;
        int best = 0, axis = 0;
        foreach (var a in matches[..n])
        {
            int count = 0, strength = 0;
            foreach (var b in matches[..n])
            {
                if (Math.Abs(a.X - b.X) > 2 || Math.Abs(a.Y - b.Y) > 2) continue;
                count++;
                strength += b.Strength;
            }
            if (count < 3 || strength <= best) continue;
            best = strength;
            axis = Math.Abs(a.X) > Math.Abs(a.Y) ? Math.Sign(a.X) : 2 * Math.Sign(a.Y);
        }
        return (axis, best);
    }

    private static Match Track(byte[] previous, byte[] current, int center)
    {
        // Thirty luma samples on a two-pixel grid, shifted by whole pixels.
        const int Samples = 30;
        int origin = center - 4 * Width - 6;
        int min = 255, max = 0, baseline = 0;
        for (int row = origin; row <= origin + 8 * Width; row += 2 * Width)
            for (int p = row; p < row + 12; p += 2)
            {
                int value = previous[p];
                min = Math.Min(min, value);
                max = Math.Max(max, value);
                baseline += Math.Abs(value - current[p]);
            }
        if (max - min < 22 || baseline < 8 * Samples) return default;

        // Cross-shaped search includes slow motion so it cannot impersonate
        // a swipe. Reject poor matches, including camera cuts and noise.
        int best = Math.Min(18 * Samples, baseline * 3 / 5);
        int x = 0, y = 0, slow = baseline;
        foreach (var (dx, dy, offset) in Search)
        {
            int error = 0;
            for (int row = origin; row <= origin + 8 * Width && error < best; row += 2 * Width)
                for (int p = row; p < row + 12; p += 2)
                    error += Math.Abs(previous[p] - current[p + offset]);
            if (error >= best) continue;
            best = error;
            x = dx;
            y = dy;
            if (Math.Abs(x) < 3 && Math.Abs(y) < 3) slow = best;
            if (best == 0) break;
        }
        int speed = Math.Max(Math.Abs(x), Math.Abs(y));
        return speed < 3 || best * 10 >= slow * 9 ? default : new Match(x, y, (baseline - best) * speed);
    }
}
