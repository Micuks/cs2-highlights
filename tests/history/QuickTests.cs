using System.Diagnostics;
using CsHighlights.History;
using Library = CsHighlights.Player.Library;

internal static class QuickTests
{
    private sealed record Status(int Pending, int Ready, int Failed, int Unchanged, bool Active);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException("Quick cut: " + message);
    }

    private static void Windows(Chapter round, int[] keys, params (int Start, int End)[] expected)
    {
        var actual = QuickCut.Windows(round, keys);
        Check(actual.SequenceEqual(expected),
            $"round {round.Round}, expected {string.Join(", ", expected)}, got {string.Join(", ", actual)}");
    }

    private static void Ffmpeg(string[] args, string work)
    {
        var info = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, WorkingDirectory = work };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Check(process.ExitCode == 0, $"FFmpeg exited with {process.ExitCode}");
    }

    // Compare every decoded frame in order. A correct duration alone would miss
    // a duplicated frame at a join or a seek to the wrong side of an IDR.
    private static string[] Decode(string file, string work, string label, int frames)
    {
        string hashes = Path.Combine(work, label + ".md5");
        string pcm = Path.Combine(work, label + ".pcm");
        Ffmpeg(["-nostdin", "-v", "error", "-xerror", "-threads", "1", "-i", file,
            "-map", "0:v:0", "-vsync", "0", "-f", "framemd5", hashes,
            "-map", "0:a:0", "-c:a", "pcm_s16le", "-f", "s16le", pcm], work);
        // Some decoders return the final AAC packet including its padding.
        long bytes = new FileInfo(pcm).Length;
        Check(bytes >= frames * 800L * 4 && bytes < (frames * 800L + 1024) * 4, label + " audio length");
        var decoded = File.ReadLines(hashes).Where(line => !line.StartsWith('#'))
            .Select(line => line[(line.LastIndexOf(',') + 1)..].Trim()).ToArray();
        Check(decoded.Length == frames, label + " frame count");
        return decoded;
    }

    public static async Task Run()
    {
        // docs/auto-edit.md, zero-based and half-open. The second cut starts
        // on a non-periodic keyframe left by the original recorder.
        var ninth = new Chapter(9, 3, 0, 1101, [341, 387, 920]);
        Windows(ninth, [0, 180, 240, 720, 748, 808], (180, 478), (748, 1041));
        Windows(ninth with { KillFrames = [] }, [0, 180, 748], (0, 1101));
        Windows(ninth with { KillFrames = [341, 920] }, [0, 180, 748], (0, 1101));
        Windows(new(10, 3, 600, 900, [600, 600, 1499]), [540, 600, 1320], (600, 691), (1320, 1500));
        Windows(new(11, 3, 600, 900, [600, 660, 1499]), [540, 720, 1320], (600, 1500));
        // Preserve a gap of 59 frames, remove a full second.
        Windows(new(12, 3, 0, 800, [300, 300, 600]), [0, 150, 450], (150, 721));
        Windows(new(13, 3, 0, 800, [300, 300, 601]), [0, 150, 451], (150, 391), (451, 722));

        string root = Directory.CreateTempSubdirectory("quick-cut-").FullName;
        try
        {
            const string name = "2024-01-03 00-00-00-000_de_test_4K_2R.mp4";
            string source = Path.Combine(root, name);
            string output = Path.Combine(root, "集锦");
            string movie = Path.Combine(output, name);
            string index = Path.ChangeExtension(movie, ".json");
            Ffmpeg(["-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=60",
                "-f", "lavfi", "-i", "sine=frequency=600:sample_rate=48000", "-t", "24",
                "-c:v", "libx264", "-threads", "1", "-preset", "ultrafast", "-bf", "0", "-g", "60",
                "-sc_threshold", "0", "-forced-idr", "1", "-force_key_frames", "expr:eq(n,748)+eq(n,1101)",
                "-c:a", "aac", "-ac", "2", "-ar", "48000", source], root);
            static void Index(string path, params Chapter[] rounds) =>
                Store.Save(Path.ChangeExtension(path, ".json"), new { version = 1, map = "de_test", fps = 60, totalFrames = 1440, rounds });
            Index(source, ninth, new(15, 4, 1101, 339, [1140, 1140, 1260]));
            var original = File.ReadAllBytes(source);
            var sidecar = File.ReadAllBytes(Path.ChangeExtension(source, ".json"));

            // A marker at the exclusive end belongs to no frame in this round.
            try
            {
                QuickCut.Encode(source, 1440, [ninth, new(15, 3, 1101, 339, [1140, 1260, 1440])],
                    Path.Combine(root, "invalid.mp4"), _ => throw new Exception("Encoded an invalid index"));
                throw new Exception("Accepted an out-of-range marker");
            }
            catch (InvalidDataException) { }

            bool cancelled = false;
            try { EditQueue.Run(root, () => { }, (_, _) => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && !File.Exists(movie) && !File.Exists(index), "cancelled edit published files");

            EditQueue.Run(root, () => { }, Ffmpeg);
            var library = new Library(output, "ffmpeg");
            var film = library.List().Single();
            Check(film.Name == name && film.TotalFrames == 930 && film.Rounds.Length == 2, "strict player index");
            var first = film.Rounds[0];
            var last = film.Rounds[1];
            Check(first is { Round: 9, Kills: 3, StartFrame: 0, Frames: 591 } &&
                first.KillFrames.SequenceEqual([161, 207, 470]), "round 9 marker mapping");
            Check(last is { Round: 15, Kills: 4, StartFrame: 591, Frames: 339 } &&
                last.KillFrames.SequenceEqual([630, 630, 750]), "partial markers or same-frame kills lost");
            var input = Decode(source, root, "source", 1440);
            var edited = Decode(movie, root, "edited", 930);
            Check(edited.SequenceEqual(input[180..478].Concat(input[748..1041]).Concat(input[1101..])), "wrong frames");
            var opener = await library.ExportAsync(name, 9);
            Check(Decode(opener, root, "opener", 591).SequenceEqual(edited[..591]), "round 9 export");
            var exported = await library.ExportAsync(name, 15);
            Check(Decode(exported, root, "round", 339).SequenceEqual(input[1101..]), "player chapter export");

            string legacy = Path.Combine(root, "2024-01-04 00-00-00-000_de_test_3K_1R.mp4");
            File.Copy(source, legacy);
            Index(legacy, new Chapter(1, 3, 0, 1440, []));
            string unchanged = Path.Combine(root, "2024-01-05 00-00-00-000_de_test_3K_2R.mp4");
            File.Copy(source, unchanged);
            Index(unchanged, new(2, 3, 0, 720, [80, 350, 620]), new(3, 3, 720, 720, [800, 1070, 1340]));
            int runs = 0;
            var written = File.GetLastWriteTimeUtc(movie);
            for (int i = 0; i < 2; i++)
                EditQueue.Run(root, () => { }, (_, _) => { runs++; throw new Exception("Unexpected FFmpeg run"); });
            Check(runs == 0 && library.List().Single().Name == name && File.GetLastWriteTimeUtc(movie) == written,
                "repeated, unmarked or unchanged edit");
            string status = Path.Combine(output, "status.json");
            Check(Store.Read<Status>(status) == new Status(0, 1, 0, 1, false), "unchanged edit reported as failure");

            // An encoding failure must leave no public artifacts or immediate retry loop.
            string retry = "2024-01-06 00-00-00-000_de_test_4K_2R.mp4";
            File.Copy(source, Path.Combine(root, retry));
            File.WriteAllBytes(Path.ChangeExtension(Path.Combine(root, retry), ".json"), sidecar);
            for (int i = 0; i < 2; i++)
                EditQueue.Run(root, () => { }, (_, _) => { runs++; throw new IOException("Simulated encoder failure"); });
            Check(runs == 1 && !File.Exists(Path.Combine(output, retry)) &&
                !File.Exists(Path.ChangeExtension(Path.Combine(output, retry), ".json")) &&
                Store.Read<Status>(status) == new Status(0, 1, 1, 1, false), "failed edit backoff or publication");
            Check(original.SequenceEqual(File.ReadAllBytes(source)) &&
                sidecar.SequenceEqual(File.ReadAllBytes(Path.ChangeExtension(source, ".json"))), "modified original");
            Console.WriteLine("OK: quick-cut windows, cancellation, frame identity, markers, player export and reruns");
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
