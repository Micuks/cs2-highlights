namespace CsHighlights.History;

internal static class MotionTests
{
    private const int Frames = 200, Width = 96, Height = 54;
    private enum Scene { Texture, Stripes, Noise, Flash, Cut }

    // Wrap a deterministic texture so each moving frame has an exact known translation.
    private static void Render(string path, Func<int, (int X, int Y)> move, Scene scene = Scene.Texture)
    {
        using var stream = File.Create(path);
        var random = new Random(99);
        byte[] source = new byte[Width * Height], frame = new byte[source.Length];
        random.NextBytes(source);
        if (scene == Scene.Stripes)
            for (int p = Width; p < source.Length; p++) source[p] = source[p % Width];
        int x = 0, y = 0;
        for (int i = 0; i < Frames; i++)
        {
            var (dx, dy) = move(i);
            x = (x + dx + Width) % Width;
            y = (y + dy + Height) % Height;
            if (scene == Scene.Noise || scene == Scene.Cut && i == 50) random.NextBytes(source);
            if (scene == Scene.Flash) Array.Fill(source, (byte)(i % 2 * 180));
            for (int row = 0; row < Height; row++)
                for (int col = 0; col < Width; col++)
                    frame[row * Width + col] = source[(row + y) % Height * Width + (col + x) % Width];
            stream.Write(frame);
        }
    }

    public static void Run()
    {
        string path = Path.GetTempFileName();
        void Expect(int[] hits, int[] cuts, params (int First, int Last, bool Vertical)[] expected)
        {
            var actual = Motion.Swipes(path, Frames, hits, cuts);
            if (!actual.SequenceEqual(expected))
                throw new InvalidDataException($"Motion expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
        }
        try
        {
            Render(path, i => i switch { >= 10 and <= 16 => (4, -1), >= 66 and <= 73 => (1, -5), _ => (0, 0) });
            Expect([], [], (10, 16, false), (66, 73, true));
            Expect([10], [70]);
            Expect([28], [58], (10, 13, false), (71, 73, true)); // Inclusive ±14 and ±12 guards.

            Render(path, i => i is 10 or 12 or 14 ? (4, 0) : (0, 0));
            Expect([], [], (10, 14, false)); // 30 fps capture inside a 60 fps file.
            Expect([27], []); // The held frame at 13 is inside the kill guard.
            Render(path, i => i is 10 or 13 or 16 ? (4, 0) : (0, 0));
            Expect([], []); // Do not bridge a freeze.
            Render(path, i => i is 10 or 12 ? (4, 0) : (0, 0));
            Expect([], []); // Two moving frames still do not make a swipe.

            foreach (int frames in new[] { -1, 0, Frames - 1, Frames + 1, int.MaxValue })
            {
                try { Motion.Swipes(path, frames, [], []); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException($"Accepted invalid frame count {frames}");
            }
            int checks = 0;
            try
            {
                Motion.Swipes(path, Frames, [], [], () => { if (++checks == 3) throw new OperationCanceledException(); });
                throw new InvalidDataException("Motion scan ignored cancellation");
            }
            catch (OperationCanceledException) { }

            foreach (var scene in new[] { Scene.Texture, Scene.Noise, Scene.Flash, Scene.Cut })
            {
                Render(path, _ => (0, 0), scene);
                Expect([], []);
            }
            Render(path, _ => (2, 0), Scene.Stripes); // A slow shift can match many vertical offsets.
            Expect([], []);
            Render(path, i => i % 2 == 0 ? (5, 0) : (-5, 0));
            Expect([], []);
            Render(path, i => i is 10 or 11 ? (4, 0) : (0, 0));
            Expect([], []);
            Render(path, i => i switch
            {
                >= 10 and <= 16 => (3, 0), >= 50 and <= 56 => (5, 0), >= 130 and <= 137 => (0, 8), _ => (0, 0)
            });
            Expect([], [], (50, 56, false), (130, 137, true));
            Render(path, _ => (4, 0));
            var pans = Motion.Swipes(path, Frames, [], []);
            if (pans.Length != 1 || pans[0].Vertical || pans[0].Last - pans[0].First != 7)
                throw new InvalidDataException("Sustained motion should produce one eight-frame burst");
            Console.WriteLine("OK: motion direction, guards, false positives, burst limits, frame count and cancellation");
        }
        finally { File.Delete(path); }
    }
}
