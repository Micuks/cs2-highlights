namespace CsHighlights.History;

internal static class BeatTests
{
    private const int Rate = 48000, Samples = 800, Beat = 24000, Onset = 22944;

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException("Beat grid: " + message);
    }

    public static void Run()
    {
        // The Dust2 example has a cut at 298 between the second and third hits.
        // Its opening 46-frame burst fits three half-beats, not two full beats.
        var dust = PulseMix.Grid(591, [161, 207, 470], [298]);
        Check(dust.Select(p => p.Output).SequenceEqual(new[] { 0, 161, 207, 298, 470, 591 }.Select(f => f * Samples)),
            "missed hit or edit");
        Check(dust[4].Music % Beat == Onset && dust[4].Music - dust[3].Music == 6 * Beat &&
            dust[3].Music - dust[2].Music == 3 * Beat && dust[2].Music - dust[1].Music == 3 * Beat / 2,
            "incorrect beat placement");
        Check(dust[1].Music - dust[0].Music == dust[1].Output &&
            dust[^1].Music - dust[^2].Music == dust[^1].Output - dust[^2].Output, "stretched lead or tail");

        // Repeated marks and hits closer than a quarter second share one cue.
        var burst = PulseMix.Grid(180, [105, 116, 118, 120, 120], [106, 120]);
        Check(burst.Select(p => p.Output).SequenceEqual([0, 105 * Samples, 120 * Samples, 180 * Samples]),
            "forced or duplicate cue in a burst");
        Check(PulseMix.Grid(180, [103, 120], []).Length == 3, "17-frame gap requires excessive stretch");
        Check(PulseMix.Grid(180, [99, 120], []).Length == 4, "21-frame gap fits three quarter-beats");
        for (int gap = 1; gap <= 180; gap++)
        {
            var grid = PulseMix.Grid(240, [20, 20 + gap], []);
            for (int i = 1; i < grid.Length; i++)
            {
                int elapsed = grid[i].Output - grid[i - 1].Output;
                int music = grid[i].Music - grid[i - 1].Music;
                Check(elapsed > 0 && Math.Abs(music - elapsed) * 1000 <= elapsed * 82,
                    $"music rate outside ±8.2% for gap {gap}");
            }
        }
        CheckLibrary();
        CheckLoop();
        CheckHeadroom();
        CheckDecodedTail();
        Console.WriteLine("OK: beat placement, burst handling, tempo limits and soundtrack loop");
    }

    private static void CheckLibrary()
    {
        string root = Directory.CreateTempSubdirectory("score-test-").FullName;
        try
        {
            var bank = SoundtrackPlan.Available(Path.Combine(AppContext.BaseDirectory, "Audio","Pulse.wav"));
            Check(bank.Count == 6,"soundtrack pack");
            var movies = Enumerable.Range(0,60).Select(i => new Player.Movie(i+".mp4","","","",0,60,3600,[])
                { WrittenUtc=DateTime.UnixEpoch.AddHours(i*13%60) }).ToArray();
            var plan = SoundtrackPlan.Plan(movies,bank.Keys.ToArray(),root);
            foreach(var order in new[]{movies,movies.OrderByDescending(m=>m.WrittenUtc).ToArray()})
                Check(order.Zip(order.Skip(1)).All(p=>plan[p.First.Name]!=plan[p.Second.Name]),"adjacent repeat");
            Check(plan.Values.Distinct().Count()==6,"missing song");
            var next=SoundtrackPlan.Plan([movies[0] with { Name="added.mp4", WrittenUtc=DateTime.UtcNow },..movies],
                bank.Keys.ToArray(),root);
            Check(plan.All(p=>next[p.Key]==p.Value),"previous assignment changed");
            string pcm=Path.Combine(root,"silence");
            using(var f=File.Create(pcm)) f.SetLength(48*Rate*8);
            foreach(var song in Soundtrack.Catalog)
            {
                int[] hits = [42,100,173,310,890,1345,1883,2491];
                var grid=PulseMix.Grid(2880,hits,[],song);
                Check(grid.Skip(1).SkipLast(1).All(song.Aligned) && grid.Length>=9,"track beat lock");
                foreach(var (a,b) in grid.Zip(grid.Skip(1)))
                    Check(Math.Abs((b.Music-a.Music)-(b.Output-a.Output))*1000<=(b.Output-a.Output)*82,"tempo range");
                string dest=Path.Combine(root,song.Name+".f32");
                PulseMix.Write(bank[song.Name],pcm,dest,2880,hits,[]);
                var data=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(File.ReadAllBytes(dest));
                Check(data.Length==48*Rate*2,"output duration");
                for(int t=0;t<48;t++)
                {
                    double energy=0;
                    for(int j=t*Rate*2;j<(t+1)*Rate*2;j+=8) energy+=data[j]*data[j];
                    Check(energy>0.01 && energy<500,"blank or excessive mix: "+song.Name);
                }
                File.Delete(dest);
            }
            Console.WriteLine("OK: six scores, both sort orders, stable assignments, mix levels, loops and tempo limits");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckDecodedTail()
    {
        string root = Directory.CreateTempSubdirectory("beat-tail-").FullName;
        try
        {
            const int frames = 6, pair = 2 * sizeof(float), bytes = frames * Samples * pair;
            string track = Path.Combine(AppContext.BaseDirectory, "Audio", "Pulse.wav");
            string game = Path.Combine(root, "source.f32le"), mix = Path.Combine(root, "mix.f32le");
            // Keep earlier chunks loud so stale samples in a reused buffer are detectable.
            using (var file = new BinaryWriter(File.Create(game)))
                for (int i = 0; i < (bytes / pair - 48) * 2; i++) file.Write(.5f);
            void Resize(int missing)
            {
                using var file = File.OpenWrite(game);
                file.SetLength(bytes - missing);
            }
            byte[] Mix(int missing, bool allowShortTail = false)
            {
                Resize(missing);
                PulseMix.Write(track, game, mix, frames, [], [], allowShortTail: allowShortTail);
                Check(new FileInfo(game).Length == bytes - missing, "changed input PCM");
                byte[] result = File.ReadAllBytes(mix);
                File.Delete(mix);
                return result;
            }
            byte[] padded = Mix(0);
            foreach (int missing in new[] { 32, 48 })
                Check(Mix(missing * pair).SequenceEqual(padded), "incorrect AAC tail padding");
            foreach (int missing in new[] { 49 * pair, 1, -pair })
            {
                Resize(missing);
                try { PulseMix.Write(track, game, mix, frames, [], []); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("Invalid PCM length accepted");
            }
            foreach (int missing in new[] { 640, Samples - 1 })
            {
                var shortClip = Mix(missing * pair, true);
                Check(shortClip.SequenceEqual(Mix(0)), "platform tail differs from zero-filled source");
            }
            foreach (int missing in new[] { Samples * pair, 1, -pair })
            {
                Resize(missing);
                try { PulseMix.Write(track, game, mix, frames, [], [], allowShortTail: true); }
                catch (InvalidDataException) { continue; }
                throw new InvalidDataException("Invalid platform PCM length accepted");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckHeadroom()
    {
        string root = Directory.CreateTempSubdirectory("beat-peak-").FullName;
        try
        {
            string track = Path.Combine(AppContext.BaseDirectory, "Audio", "Pulse.wav");
            string game = Path.Combine(root, "source.f32le"), mix = Path.Combine(root, "mix.f32le");
            using (var file = new BinaryWriter(File.Create(game)))
                for (int i = 0; i < Rate; i++)
                {
                    file.Write(1f);
                    file.Write(-1f);
                }
            PulseMix.Write(track, game, mix, 60, [30], []);
            var pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(mix));
            float peak = 0;
            foreach (float value in pcm) peak = Math.Max(peak, Math.Abs(value));
            Check(peak is > .65f and <= .731f, "missing headroom for AAC transients");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckLoop()
    {
        string root = Directory.CreateTempSubdirectory("beat-loop-").FullName;
        try
        {
            const int frames = 26 * 60, stereoBytes = 2 * sizeof(float);
            string track = Path.Combine(AppContext.BaseDirectory, "Audio", "Pulse.wav");
            string game = Path.Combine(root, "silence.f32le"), mix = Path.Combine(root, "mix.f32le");
            using (var file = File.Create(game)) file.SetLength(frames * Samples * stereoBytes);
            // These hits have the same ducking envelope, exactly one 24 s loop
            // apart. Both are clear of the opening and closing fades.
            PulseMix.Write(track, game, mix, frames, [60, 1500], []);
            using var output = File.OpenRead(mix);
            Check(output.Length == frames * Samples * stereoBytes, "changed mix duration");
            byte[] At(int second)
            {
                var bytes = new byte[2048 * stereoBytes];
                output.Position = second * Rate * stereoBytes;
                output.ReadExactly(bytes);
                return bytes;
            }
            byte[] first = At(1);
            Check(first.Any(b => b != 0) && first.SequenceEqual(At(25)), "silent or displaced loop");
        }
        finally { Directory.Delete(root, true); }
    }
}
